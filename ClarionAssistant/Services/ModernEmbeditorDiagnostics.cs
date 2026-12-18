using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ClarionAssistant.Services
{
    /// <summary>
    /// Path B — Modern Embeditor diagnostics (squiggles). Produces a unified marker list for Monaco
    /// from a HYBRID of three sources, because the Clarion LSP alone is near-blind to embed-slot errors:
    ///
    ///   1. The Clarion LSP's STRUCTURAL diagnostics (unterminated IF/LOOP/CASE, missing RETURN, FILE
    ///      without DRIVER/RECORD, …), CLAMPED to editable embed slots. The server validates the whole
    ///      generated buffer, where a user's unterminated IF in a slot is balanced/masked by the
    ///      surrounding generated ENDs (so it reports 0, or flags the wrong line near EOF), and any
    ///      marker landing on a read-only generated line is noise. We keep only entries inside a slot.
    ///      (Confirmed from source — DiagnosticProvider.validateDocument; see docs/ModernEmbeditor-PathA.md.)
    ///
    ///   2. PER-SLOT structure balance — an opener (IF/LOOP/CASE/GROUP/QUEUE/…) without a matching END
    ///      or '.' WITHIN the same slot, or a stray END/'.'. This is the high-value check the
    ///      whole-buffer LSP cannot do, and is exactly the case the developer cares about.
    ///
    ///   3. UNDEFINED ROUTINE — a 'DO &lt;name&gt;' whose &lt;name&gt; is not a ROUTINE declared in this
    ///      procedure (routine set parsed from the assembled buffer via ClarionAppDataReader).
    ///
    /// Since 1c685f2e item 7 these are two separate requests: <see cref="ComputeAsync"/> is source 1 (the LSP),
    /// and <see cref="ComputeSlotChecks"/> is sources 2 and 3, answered at once with no LSP. The page paints
    /// them under separate marker owners.
    ///
    /// Markers are 1-based {line,column,endLine,endColumn,message,severity} carrying Monaco's
    /// MarkerSeverity (Error=8, Warning=4, Info=2, Hint=1) so the HTML renders them with no translation.
    /// </summary>
    public static class ModernEmbeditorDiagnostics
    {
        // Monaco MarkerSeverity values (rendered directly by setModelMarkers).
        private const int SevError = 8;
        private const int SevWarning = 4;
        private const int SevInfo = 2;
        private const int SevHint = 1;

        // Structures that open a block needing END or '.' — mirrors the folding STRUCT set in
        // monaco-embeditor.html so balance detection matches what the editor folds.
        // Matched ONLY in DECLARATION/STATEMENT position — line start, an optional label, then the
        // keyword as a whole token (followed by whitespace / ',' / '(' / end-of-line). Without this
        // anchor the keyword matched ANYWHERE on the line, so a reference like BIND(AUT:RECORD) or a
        // prefixed name like Loop:Counter was treated as an opener — pushing bogus entries that then
        // swallowed real ENDs and made every genuine IF read as "not terminated" (GitHub #40 follow-up).
        // The lookahead (not [,(]|$ like BandOpen) deliberately allows code structures that take an
        // expression: LOOP I = 1 TO 10, CASE SomeVar, EXECUTE n.
        private static readonly Regex StructOpen = new Regex(
            @"^\s*(?:[A-Za-z_][A-Za-z0-9_:]*\s+)?(QUEUE|FILE|VIEW|REPORT|WINDOW|APPLICATION|CLASS|INTERFACE|LOOP|CASE|BEGIN|EXECUTE|ACCEPT)(?=\s|,|\(|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // MAP, MODULE and JOIN never take a label, and ITEMIZE may but needn't. None of the four is a
        // reserved word, so each is also a legal data label: a QUEUE/GROUP/CLASS field declared as
        // "Module LONG", "Map &MapType" or "Itemize LONG". In StructOpen the optional label group
        // backtracked to empty on such a line, the label was read as the keyword, and the phantom
        // opener took the structure's real END, so the enclosing QUEUE was reported "not terminated".
        // The cure is GroupOpen / NestedBandOpen's tight lookahead, which also admits ';' here: the
        // keyword must be followed by '(', ',', '!', ';' or end-of-line. MODULE and JOIN always take
        // '(', and ITEMIZE takes '(', ',' or nothing. A real MAP ends its line, is followed by ';'
        // (SoftVelocity's own "MAP; MODULE('x.clw')" ... "END; END"), or is an empty "MAP." - so
        // MAP alone also admits a terminating '.', one that ends the statement, never "Map.Init()".
        // Both admit '|' too: a header continued on the next line ("MAP |", "Clr ITEMIZE |") still opens
        // (PR #316 review). GroupOpen/NestedBandOpen/TOOLBAR do not yet (3f73e51c).
        private static readonly Regex UnlabeledBlockOpen = new Regex(
            @"^\s*(MAP|MODULE|JOIN)\b(?=\s*(?:[(,!;|]|$)|(?<=MAP)\s*\.\s*(?:;|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ItemizeOpen = new Regex(
            @"^\s*(?:[A-Za-z_][A-Za-z0-9_:]*\s+)?(ITEMIZE)(?=\s*(?:[(,!;|]|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // TOOLBAR is nested inside WINDOW/APPLICATION bodies and legitimately written bare
        // ("TOOLBAR,USE(?Toolbar1)"), so StructOpen's generic lookahead (which accepts any
        // whitespace after the keyword) also matches "Toolbar              ToolbarClass" —
        // the ABC toolbar template's own instance-variable declaration (label "Toolbar",
        // type "ToolbarClass"). Give TOOLBAR its own tight lookahead requiring '(', ',',
        // '!' or end-of-line — mirrors msarson/Clarion-Extension's TokenPatterns.ts
        // TOOLBAR pattern (PR #378's companion fix in the real LSP).
        private static readonly Regex ToolbarOpen = new Regex(
            @"^\s*TOOLBAR\b(?=\s*(?:[(,!]|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // MENU/MENUBAR/SHEET/TAB/OPTION share TOOLBAR's exact ambiguity: all are nested inside
        // WINDOW/APPLICATION/REPORT bodies and legitimately written bare (e.g. "OPTION,USE(?opt)",
        // "TAB,USE(?tab1)"), so StructOpen's old generic lookahead also matched a bare LABEL
        // declaration of the same name — e.g. "option     LONG(0)" (a plain local variable) or
        // "Tab &TabClass". Deferred alongside TOOLBAR's fix (PR #136) at the time; now given the
        // same tight lookahead ('(', ',', '!' or end-of-line right after the keyword).
        private static readonly Regex NestedBandOpen = new Regex(
            @"^\s*(MENUBAR|MENU|SHEET|TAB|OPTION)\b(?=\s*(?:[(,!]|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // GROUP shares TOOLBAR/OPTION's ambiguity — legitimately bare as a nested WINDOW/
        // APPLICATION/REPORT screen control ("GROUP('Title'),AT(...),USE(?G1),BOXED") and as a
        // fully anonymous DATA group ("GROUP,PRE(x)") — but UNLIKE Toolbar/Option it is ALSO
        // legitimately LABELED ("MyGroup GROUP,PRE(x)"). A plain identifier named "Group"
        // declared bare ("Group &STRING", confirmed live next to the analogous "Window &STRING")
        // must not match. Keep StructOpen's optional-label prefix, but require '(', ',', '!' or
        // end-of-line after optional whitespace — real code puts a space before the paren too
        // (e.g. "SysInfo GROUP (SysDescrGroupType), NAME(...)"), so the lookahead allows that gap.
        private static readonly Regex GroupOpen = new Regex(
            @"^\s*(?:[A-Za-z_][A-Za-z0-9_:]*\s+)?(GROUP)(?=\s*(?:[(,!]|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // RECORD shares GROUP's exact ambiguity — legitimately bare inside a FILE
        // ("RECORD, PRE()", an anonymous record) and legitimately labeled ("Rec RECORD"). A plain
        // identifier named "Record" declared bare ("Record &STRING") must not match. Confirmed
        // live: an anonymous RECORD inside a FILE, unfixed, desyncs the balance stack the same
        // way a bare screen GROUP did (same root cause, different keyword).
        private static readonly Regex RecordOpen = new Regex(
            @"^\s*(?:[A-Za-z_][A-Za-z0-9_:]*\s+)?(RECORD)(?=\s*(?:[(,!]|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex StructWordRx = new Regex(
            @"\b(IF|GROUP|QUEUE|RECORD|FILE|VIEW|REPORT|WINDOW|APPLICATION|MENUBAR|MENU|TOOLBAR|SHEET|TAB|OPTION|CLASS|INTERFACE|MAP|MODULE|ITEMIZE|JOIN|LOOP|CASE|BEGIN|EXECUTE|ACCEPT)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // REPORT band structures (HEADER/FOOTER/FORM/DETAIL) — each takes an END, so the balance check
        // must count them or their ENDs read as stray ("END has no matching structure"). Matched ONLY in
        // declaration position — line start, an optional label, then the keyword immediately followed by
        // ',' / '(' / end-of-line — so it never trips on a control's USE(?Header) or a 'Header ROUTINE'
        // label. BREAK is deliberately excluded (a bare BREAK is a loop statement in code slots).
        private static readonly Regex BandOpen = new Regex(
            @"^\s*(?:[A-Za-z_][A-Za-z0-9_:]*\s+)?(HEADER|FOOTER|FORM|DETAIL)\s*(?:[,(]|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Declaration structures that declare a NAMED INSTANCE always require a preceding label
        // ("Label STRUCTURETYPE,attrs") — these keywords are NOT reserved words in Clarion, so a
        // variable/label legally named e.g. "Report" or "Window" (declared as "Report &STRING") must
        // not be mistaken for the keyword itself. Deliberately narrow: only keywords confirmed to
        // ALWAYS take a label are gated here. Excluded on purpose — these are legitimately written
        // BARE, with no preceding label, and gating them caused a real regression (confirmed live:
        // "MAP" / "MODULE('')" in a plain MAP...END prototype block):
        //   MAP, MODULE, JOIN — never labeled; ITEMIZE — label optional. All four get their own
        //                       tight-lookahead regex (UnlabeledBlockOpen / ItemizeOpen), so a
        //                       data label of the same name never reaches this set.
        //   HEADER, FOOTER, FORM, DETAIL
        //                     — nested inside WINDOW/REPORT bodies; identified by an optional
        //                       ?field-equate via USE(), not a plain leading label.
        //   TOOLBAR, MENUBAR, MENU, SHEET, TAB, OPTION
        //                     — same as above, but ALSO given their own tight-lookahead regex
        //                       (ToolbarOpen / NestedBandOpen) so a bare label of the same name
        //                       is never even offered to this set in the first place.
        //   GROUP, RECORD     — legitimately bare AND legitimately labeled (unlike Toolbar/Option,
        //                       which are never labeled): each gets its own tight-lookahead regex
        //                       (GroupOpen / RecordOpen) instead of this label gate, so both are
        //                       matched correctly either way without ever landing here.
        // Execution structures (LOOP/CASE/BEGIN/EXECUTE/ACCEPT) legitimately have no preceding label
        // either and were never in this set.
        private static readonly HashSet<string> DeclarationStructKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "QUEUE", "FILE", "VIEW", "REPORT", "WINDOW", "APPLICATION",
            "CLASS", "INTERFACE"
        };
        private static readonly Regex EndRx = new Regex(@"^END\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IfRx = new Regex(@"^IF\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // THEN as a whole keyword, wherever it sits: the compiler needs no space before it, so
        // "IF a = ''THEN b END" and "IF (a)THEN b END" are one-liners too. Same name rules as
        // InlineKeyword, so Then:Count, Rec.Then and ?Then are never the keyword. Runs on the
        // Sanitize()d line, so a THEN inside a string or comment is already blank.
        private static readonly Regex ThenKw = new Regex(@"(?<![A-Za-z0-9_:.?])THEN(?![A-Za-z0-9_:])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // A post-condition LOOP's closing line ('UNTIL expr' / 'WHILE expr'). The lookahead, not \b,
        // so a prefixed name such as While:Count is never read as the keyword.
        private static readonly Regex PostCondClose = new Regex(@"^(UNTIL|WHILE)(?![A-Za-z0-9_:])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // 'DO RoutineName' — DO must start the statement (line start, whitespace, or after ';').
        private static readonly Regex DoStmt = new Regex(
            @"(?:^|\s|;)DO\s+([A-Za-z_][A-Za-z0-9_:]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TrailingDot = new Regex(@"\.\s*$", RegexOptions.Compiled);
        private static readonly Regex InlineEnd = new Regex(@"\bEND\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Openers and closers anywhere on a statement line, in order, for a line that does NOT open a
        // structure itself: "OF 5; CYCLE END" closes the enclosing CASE, while "OF 1; IF a THEN b END"
        // and "x; IF a THEN PEEK(p,p).; y" open and close their own IF and close nothing outer.
        // Group 1: an opener or END, whole keywords only, so a prefixed or qualified name (Loop:End,
        // SELF.End, ?End, PROP:End) is never one. Group 2: a run of terminator dots, the ones ending a
        // statement (followed by ';' or the end of the line), each closing one structure. Runs on the
        // Sanitize()d line, so strings and comments are already blank.
        private static readonly Regex InlineKeyword = new Regex(
            @"(?<![A-Za-z0-9_:.?])(IF|LOOP|CASE|EXECUTE|BEGIN|ACCEPT|END)(?![A-Za-z0-9_:])|(?<!\.)(\.+)(?=\s*(?:;|$))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Third element of an open-stack entry: an opener started mid-line (part 3 in CheckSlot), which
        // takes closes in nesting order but is never reported as unterminated.
        private const int Silent = 1;
        // An unconditional OMIT('term') (no second argument) starting a line. Matched on the raw line,
        // since Sanitize() blanks the terminator string. A doubled '' in the terminator is one quote.
        private static readonly Regex UnconditionalOmit = new Regex(
            @"^\s*OMIT\s*\(\s*'((?:[^']|'')+)'\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// When Monaco line <paramref name="ln"/> starts an unconditional OMIT block that ends in the slot
        /// (by line <paramref name="e"/>), the last line the compiler skips; otherwise -1. The compiler skips
        /// from the directive through the first line holding the terminator: a plain, case-sensitive
        /// substring anywhere on the line, or after the argument on the directive line itself, which then
        /// ends the block there. An OMIT whose terminator is not in the slot (one still being typed, say)
        /// stays code, so this skip only ever takes markers away. A conditional OMIT, or COMPILE, stays code.
        /// </summary>
        private static int OmitBlockEnd(string[] lines, int first, int ln, int e)
        {
            string raw = lines[ln - first];
            Match omit = UnconditionalOmit.Match(raw);
            if (!omit.Success) return -1;
            string term = omit.Groups[1].Value.Replace("''", "'");
            if (raw.IndexOf(term, omit.Index + omit.Length, StringComparison.Ordinal) >= 0) return ln;
            for (int i = ln + 1; i <= e; i++)
                if (lines[i - first].IndexOf(term, StringComparison.Ordinal) >= 0) return i;
            return -1;
        }

        /// <summary>
        /// Pass 1 ONLY: the Clarion LSP's diagnostics, clamped to the editable ranges. <paramref name="ranges"/>
        /// are 1-based inclusive [start,end] slot ranges (live, from Monaco's tracked decorations, so they
        /// reflect edits that grew a slot). Returns an empty list in mirror mode (no editable slots).
        ///
        /// 1c685f2e item 7: the slot checks (Passes 2 and 3) are no longer part of this. They are
        /// <see cref="ComputeSlotChecks"/>, answered by the page's slotDiagnostics request in its own lane,
        /// so a `DO NoSuchRoutine` squiggle no longer waits for this LSP pass (up to minutes on a 3.2 MB
        /// generated module). This reply carries LSP markers only.
        ///
        /// Returns NULL when the server has not answered for the CURRENT text within the wait (K2): the host
        /// replies {markers:null, pending:true} and the page keeps its markers and asks again. Never a cached
        /// answer for an older text.
        /// </summary>
        public static async Task<List<Dictionary<string, object>>> ComputeAsync(
            string lspFileName, string buffer, List<int[]> ranges,
            EmbedLspContext lspContext = null, Timing timing = null)
        {
            var markers = new List<Dictionary<string, object>>();
            // Why the LSP pass did not run, named for the [diag-timing] line (1c685f2e item 8). It used to
            // log a bare lspRunning=False for all four cases, which read as "the server is down".
            if (string.IsNullOrEmpty(buffer)) { if (timing != null) timing.Skip = "emptyBuffer"; return markers; }
            if (ranges == null || ranges.Count == 0) { if (timing != null) timing.Skip = "emptyRanges"; return markers; }
            var phase = System.Diagnostics.Stopwatch.StartNew();

            // ---- Pass 1: LSP structural diagnostics, clamped to editable slots ----
            try
            {
                // Route through SharedLspBridge: shared ClarionLsp when active, else the bundled LspClient.
                if (string.IsNullOrEmpty(lspFileName)) { if (timing != null) timing.Skip = "noFile"; }
                else if (!SharedLspBridge.IsRunning) { if (timing != null) timing.Skip = "lspDown"; }
                else
                {
                    // #56: with a real-module context the LSP sees the MEMBER-wrapped buffer, so its line
                    // numbers run AHEAD of Monaco's by what WrapBuffer prepended to THIS buffer (0 when it
                    // passed it through) — subtract that before clamping to slots.
                    int off = (lspContext != null) ? lspContext.LineOffsetFor(buffer) : 0;
                    if (timing != null) timing.LspRan = true;
                    phase.Restart();
                    SharedLspBridge.EnsureBufferSynced(lspFileName,
                        (lspContext != null) ? lspContext.WrapBuffer(buffer) : buffer);
                    if (timing != null) timing.SyncMs = phase.ElapsedMilliseconds;
                    phase.Restart();
                    List<LspClient.DiagnosticEntry> entries =
                        await WaitForSettledDiagnosticsAsync(lspFileName, timing).ConfigureAwait(false);
                    if (timing != null) { timing.WaitMs = phase.ElapsedMilliseconds; timing.LspEntries = entries != null ? entries.Count : -1; }
                    if (entries == null) return null;   // K2: pending - no answer for the current text yet

                    foreach (var d in entries)
                    {
                        // DiagnosticEntry is 0-based; ranges are 1-based inclusive.
                        int line1 = d.Line + 1 - off;
                        if (line1 < 1) continue; // marker on the injected MEMBER header — not user code
                        if (!InAnyRange(line1, ranges)) continue; // drop generated-line noise / mislocations
                        markers.Add(Marker(line1, d.Character + 1, Math.Max(line1, d.EndLine + 1 - off), d.EndCharacter + 1,
                            string.IsNullOrEmpty(d.Message) ? "Clarion diagnostic" : d.Message,
                            LspSevToMonaco(d.Severity)));
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[ModernEmbeditorDiagnostics] LSP pass: " + ex.Message);
            }
            return markers;
        }

        /// <summary>
        /// Passes 2 and 3, the slot checks: per-slot structure balance (an opener with no END or '.' in the
        /// same slot, or a stray END) and undefined routines (`DO name` with no `name ROUTINE` in the
        /// procedure). A pure function of its arguments: it never touches the LSP, SharedLspBridge or any
        /// database, so it answers while the server is starting, busy or down. (1c685f2e item 7)
        ///
        /// Callers run it only where slot checks apply: embed mode, and the CA Editor overlay, which asks
        /// for them over the whole file. The CA Embeditor's plain-source FILE MODE tab does not (ticket
        /// 564aa142): the heuristic is designed for small embed fragments and mis-reads a full class or
        /// .inc, taking FILE/GROUP/QUEUE parameter types (<c>Procedure(*File pTable)</c>) or labels for
        /// openers and reporting bogus "FILE is not terminated with END" errors.
        /// </summary>
        public static List<Dictionary<string, object>> ComputeSlotChecks(
            string buffer, List<int[]> ranges, string procedureName)
        {
            var markers = new List<Dictionary<string, object>>();
            if (string.IsNullOrEmpty(buffer) || ranges == null || ranges.Count == 0) return markers;

            string[] lines = SplitLines(buffer);

            // Routine set for the undefined-routine check (only flag when we actually parsed routines,
            // so a parse failure never produces false positives).
            HashSet<string> routines;
            try
            {
                routines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var parsed = ClarionAppDataReader.ParseRoutines(buffer, procedureName);
                if (parsed != null) foreach (var r in parsed) routines.Add(r.Name);
            }
            catch { routines = new HashSet<string>(StringComparer.OrdinalIgnoreCase); }

            foreach (var r in ranges)
            {
                if (r == null || r.Length < 2) continue;
                CheckSlot(lines, 1, Math.Max(1, r[0]), Math.Min(lines.Length, r[1]), routines, markers);
            }
            return markers;
        }

        /// <summary>One embed slot as the page sends it in the R11 slice form: its first Monaco line and its text.</summary>
        public sealed class SlotText
        {
            public int Start;
            public string Text;
        }

        /// <summary>
        /// The slice form of <see cref="ComputeSlotChecks(string,List{int[]},string)"/> (1c685f2e R11): the page sends
        /// only the slots' text, never the 3.2 MB buffer. The routine set is <paramref name="routines"/> (the
        /// procedure family's ROUTINE labels from the host's span map) plus any ROUTINE label typed inside a slot.
        /// Markers come back in Monaco lines (each slot's Start + its line index).
        /// </summary>
        public static List<Dictionary<string, object>> ComputeSlotChecks(IList<SlotText> slots, IEnumerable<string> routines)
        {
            var markers = new List<Dictionary<string, object>>();
            if (slots == null || slots.Count == 0) return markers;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (routines != null) foreach (var r in routines) if (!string.IsNullOrEmpty(r)) set.Add(r);
            var split = new List<string[]>();
            foreach (var slot in slots)
            {
                string text = (slot != null ? slot.Text : null) ?? "";
                split.Add(SplitLines(text));
                try
                {
                    var parsed = ClarionAppDataReader.ParseRoutines(text, null);
                    if (parsed != null) foreach (var p in parsed) set.Add(p.Name);
                }
                catch { }
            }
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i] == null || slots[i].Start < 1) continue;
                int first = slots[i].Start;
                CheckSlot(split[i], first, first, first + split[i].Length - 1, set, markers);
            }
            return markers;
        }

        /// <summary>
        /// Passes 2 &amp; 3 over ONE slot: Monaco lines <paramref name="s"/>..<paramref name="e"/>, where the text of
        /// Monaco line <c>ln</c> is <c>lines[ln - first]</c> (first = 1 for a whole buffer, the slot's start for a slice).
        /// </summary>
        private static void CheckSlot(string[] lines, int first, int s, int e, HashSet<string> routines,
            List<Dictionary<string, object>> markers)
        {
            if (e < s) return;
            var open = new Stack<int[]>(); // [line1, col1] for each unmatched opener within this slot
            for (int ln = s; ln <= e; ln++)
            {
                // An unconditional OMIT block is not code: its ENDs and openers must not pair with the
                // structures around it. Skip it through its terminator line (see OmitBlockEnd).
                int omitEnd = OmitBlockEnd(lines, first, ln, e);
                if (omitEnd >= 0) { ln = omitEnd; continue; }

                string code = Sanitize(lines[ln - first]); // blanks comments + string interiors, preserves columns
                string trimmed = code.Trim();
                if (trimmed.Length == 0) continue;
                string u = trimmed.ToUpperInvariant();

                // Set when THIS line opens a structure (pushed, or self-terminated on the same
                // line). The trailing-'.' close below skips such a line: its '.' terminates the
                // structure it opened, so it closes nothing outer (a ".." run is not counted).
                bool lineOpensStructure = false;

                // Close: a line beginning with END..., or a lone '.'
                if (EndRx.IsMatch(u) || u == ".")
                {
                    if (open.Count > 0) open.Pop();
                    else
                        markers.Add(Marker(ln, FirstNonWs(code) + 1, ln, code.Length + 1,
                            "END has no matching structure in this embed slot.", SevWarning));
                    continue;
                }

                // Close (post-condition LOOP): 'LOOP ... UNTIL expr' / 'LOOP ... WHILE expr' ends the
                // LOOP with the UNTIL/WHILE line instead of END (GH #222 follow-up — SoftVelocity's own
                // libsrc\win\abbrowse.clw uses it). It closes ONLY a LOOP that is the innermost open
                // structure; with an IF/CASE/... on top it is not this LOOP's closer and closes nothing.
                // The pre-condition form 'LOOP WHILE x' starts with LOOP, so it never reaches here and
                // is still pushed as an opener that needs END. With no LOOP on top the line falls
                // through and is treated exactly as before (an ordinary statement) — no new warning
                // class, so this can only remove false positives (same reasoning as the trailing-'.'
                // close below).
                if (PostCondClose.IsMatch(u) && open.Count > 0 &&
                    EntryWord(lines, first, open.Peek()) == "LOOP")
                {
                    open.Pop();
                    continue;
                }

                // Block IF only — skip one-liners: 'IF .. THEN stmt' or a trailing '.' terminator.
                if (IfRx.IsMatch(u))
                {
                    lineOpensStructure = true;
                    Match thenMatch = ThenKw.Match(u);
                    int thenEnd = thenMatch.Success ? thenMatch.Index + thenMatch.Length : -1;
                    string afterThen = thenEnd >= 0 ? trimmed.Substring(thenEnd).Trim() : "";
                    bool oneLiner = afterThen.Length > 0 || TrailingDot.IsMatch(trimmed);
                    if (!oneLiner) open.Push(new[] { ln, FirstNonWs(code) + 1 });
                    else
                    {
                        // The rest of the line is walked as in part 3 below, with this IF already open:
                        // 'IF a THEN b END' / 'IF a THEN b.' close it, 'IF c THEN d = 1..' closes it and
                        // one outer structure. 'IF a THEN stmt' with no closer still needs one (an ELSIF
                        // ladder of such lines ends with '... THEN stmt END'), so what stays open is pushed
                        // SILENT: the next END or '.' closes it, and it is never reported itself.
                        var pending = new List<int> { 0 };
                        int outer = WalkClosers(u, thenEnd >= 0 ? thenEnd : 2, pending);
                        for (; outer > 0 && open.Count > 0; outer--) open.Pop();
                        foreach (int idx in pending) open.Push(new[] { ln, FirstNonWs(code) + idx + 1, Silent });
                    }
                    // fall through so a 'DO' on the same line is still checked
                }
                else
                {
                    Match structMatch = StructOpen.Match(u);
                    // A declaration keyword in the label position is the label itself (see the label
                    // gate below). Let the later patterns read the rest of the line, so a structure
                    // labelled with such a word ("Window ITEMIZE(1)", "File GROUP,PRE(F)") still opens.
                    if (structMatch.Success && structMatch.Groups[1].Index == 0 &&
                        DeclarationStructKeywords.Contains(structMatch.Groups[1].Value))
                        structMatch = Match.Empty;
                    Match bandMatch = structMatch.Success ? null : BandOpen.Match(u);
                    Match openMatch = structMatch.Success ? structMatch : bandMatch;
                    if (openMatch == null || !openMatch.Success)
                    {
                        // GROUP was pulled out of StructOpen's alternation (see GroupOpen's
                        // comment) — this is its own match slot, same shape as ToolbarOpen below.
                        Match groupMatch = GroupOpen.Match(u);
                        if (groupMatch.Success) openMatch = groupMatch;
                    }
                    if (openMatch == null || !openMatch.Success)
                    {
                        // RECORD was pulled out of StructOpen's alternation too (see RecordOpen's
                        // comment) — same shape as GroupOpen above.
                        Match recordMatch = RecordOpen.Match(u);
                        if (recordMatch.Success) openMatch = recordMatch;
                    }
                    if (openMatch == null || !openMatch.Success)
                    {
                        // TOOLBAR has its own tight pattern (see ToolbarOpen) and never takes a
                        // label, so the label gate below can't apply to it: ToolbarOpen has no
                        // capture group, Groups[1] is empty and never in DeclarationStructKeywords.
                        Match toolbarMatch = ToolbarOpen.Match(u);
                        if (toolbarMatch.Success) openMatch = toolbarMatch;
                    }
                    if (openMatch == null || !openMatch.Success)
                    {
                        // Same reasoning as ToolbarOpen, for MENU/MENUBAR/SHEET/TAB/OPTION: matched
                        // keyword never takes a label, so the label gate below can't apply — its
                        // Groups[1] value isn't checked against DeclarationStructKeywords here either
                        // (none of these five are in that set).
                        Match nestedMatch = NestedBandOpen.Match(u);
                        if (nestedMatch.Success) openMatch = nestedMatch;
                    }
                    if (openMatch == null || !openMatch.Success)
                    {
                        // MAP/MODULE/JOIN and ITEMIZE (see UnlabeledBlockOpen's comment). Neither
                        // keyword set is in DeclarationStructKeywords, so the label gate below
                        // never skips them.
                        Match blockMatch = UnlabeledBlockOpen.Match(u);
                        if (!blockMatch.Success) blockMatch = ItemizeOpen.Match(u);
                        if (blockMatch.Success) openMatch = blockMatch;
                    }

                    if (openMatch != null && openMatch.Success)
                    {
                        // ✅ FIX: if the matched keyword is a declaration-structure keyword AND it's at
                        // column 0 of this (already-trimmed) line, the optional label group backtracked
                        // to empty — meaning this word IS the label itself (e.g. "Report" in
                        // "Report          &STRING"), not a structure type in second position. A Clarion
                        // label always starts at column 0 (confirmed directly against the compiler:
                        // indenting a label desyncs the parser and produces unrelated errors on the
                        // following tokens), so a match at column 0 can only be the label — a real
                        // structure type always has a label before it. Skip it so it falls through as a
                        // plain statement instead of pushing a bogus, never-closed opener that would
                        // swallow a later real END and make an unrelated, genuinely-terminated structure
                        // misreport as unterminated.
                        string keyword = openMatch.Groups[1].Value;
                        bool keywordIsFirstWord = openMatch.Groups[1].Index == 0;
                        bool usedAsLabel = keywordIsFirstWord && DeclarationStructKeywords.Contains(keyword);

                        if (!usedAsLabel)
                        {
                            lineOpensStructure = true;
                            // Skip a self-terminated inline structure (trailing '.' or an END later on the
                            // same line, e.g. "EXECUTE n; a; b END") — only multi-line openers are tracked.
                            bool selfTerminated = TrailingDot.IsMatch(trimmed) || InlineEnd.IsMatch(u);
                            if (!selfTerminated) open.Push(new[] { ln, FirstNonWs(code) + 1 });
                        }
                    }
                }

                // Close (part 2): a trailing '.' is Clarion's END-EQUIVALENT terminator and is legal at
                // the END OF AN ORDINARY STATEMENT, not only on a line of its own — "return self.Bind(x).",
                // "hr = ok." and "return -1." all close the enclosing IF/LOOP/CASE. The branch above only
                // recognised a line STARTING with END or a line that is EXACTLY ".", so every such
                // statement-terminator left its opener on the stack; the slot then ran out of closers and
                // an enclosing, perfectly legal IF was reported as unterminated (this shape is pervasive —
                // 136 occurrences in a single hand-written library source). A line that OPENED a structure
                // spends its trailing '.' terminating ITSELF (already handled as the IF one-liner /
                // selfTerminated cases above), so it closes nothing further here.
                //
                // Each '.' of a trailing run closes one structure: ".." and "..." close two and three, the
                // way the compiler reads them. They first close what the line itself opened (part 3 below:
                // "x; IF a THEN b." ends its own IF, not the enclosing LOOP).
                //
                // Guards, matching the discipline of the two existing TrailingDot call sites:
                //   * Sanitize() has already blanked '!' comments and string-literal interiors, so a
                //     period inside 'All done.' or a trailing comment can never reach here.
                //   * A digit before the '.' is NOT a decimal point — Clarion writes "return -1." with the
                //     '.' as the terminator (verified against real library source).
                //   * '|' line continuation needs no special handling even though this scanner is purely
                //     per-line: a continued statement carries its terminating '.' on its LAST physical
                //     line, which is the line examined here. (A continued line ends with '|', never '.'.)
                //   * When nothing is open this stays SILENT rather than reporting "END has no matching
                //     structure" — deliberately no new warning class, so the change can only remove false
                //     positives, never add one. The pre-existing lone-'.' branch above keeps its warning.
                //
                // Close (part 3): an END inside the statement line closes the enclosing structure the same
                // way — "OF 5 OROF 7 TO 11; CYCLE END" ends its CASE. Only lines starting with END were
                // counted, so the CASE stayed open, took the LOOP's END, and the LOOP was reported as
                // unterminated. Keywords are walked in order: an IF/LOOP/CASE/... opened on this line is
                // closed first by the END (or '.') that follows it, and only an END with nothing of the
                // line's own left to close closes an outer structure.
                //
                // An opener the line leaves open ("OF 1; IF b = 1 |" continued, or "OF 1; IF b" with its
                // END lines below) is pushed as a SILENT entry: it takes the next END or '.' in nesting
                // order, as the compiler does, but is never reported when nothing closes it. An inline
                // "IF a THEN stmt" is pushed the same way: Clarion ends every IF with END or '.', and an
                // ELSIF ladder of such lines closes on its last line. With nothing open, an END here
                // stays silent too, so this can only remove false positives.
                if (!lineOpensStructure)
                {
                    var pending = new List<int>();
                    int outer = WalkClosers(u, 0, pending);
                    for (; outer > 0 && open.Count > 0; outer--) open.Pop();
                    foreach (int idx in pending) open.Push(new[] { ln, FirstNonWs(code) + idx + 1, Silent });
                }

                // Undefined routine: DO <name>
                if (routines.Count > 0)
                {
                    var m = DoStmt.Match(code);
                    if (m.Success)
                    {
                        string name = m.Groups[1].Value;
                        if (!routines.Contains(name))
                        {
                            int col = m.Groups[1].Index + 1;
                            markers.Add(Marker(ln, col, ln, col + name.Length,
                                "Routine '" + name + "' is not defined in this procedure.", SevWarning));
                        }
                    }
                }
            }

            // Unmatched openers left on the stack → unterminated within this slot.
            while (open.Count > 0)
            {
                var o = open.Pop();
                if (o.Length > 2 && o[2] == Silent) continue; // an inline opener (part 3): never reported
                string word = StructWord(lines[o[0] - first]);
                markers.Add(Marker(o[0], o[1], o[0], o[1] + Math.Max(1, word.Length),
                    word + " is not terminated with END or '.' in this embed slot.", SevError));
            }
        }

        /// <summary>Per-phase timings of one <see cref="ComputeAsync"/> call, for the hosts' [diag-timing]
        /// log line (16d140e9: a squiggle took ~5 minutes to appear on a 3.2 MB generated module).
        /// -1 = the phase did not run.</summary>
        public sealed class Timing
        {
            public bool LspRan;
            /// <summary>Why the LSP pass did not run: emptyBuffer, emptyRanges, noFile or lspDown; null when
            /// it ran. Logged as skip= (1c685f2e item 8).</summary>
            public string Skip;
            public long SyncMs = -1;       // EnsureBufferSynced (didChange of the whole buffer)
            public long WaitMs = -1;       // WaitForSettledDiagnosticsAsync, settle window included
            public string WaitEnd;         // how the wait ended: complete / timeout(pending) + settle outcome
            public int LspEntries = -1;    // server entries before clamping to slots
            /// <summary>K2: the LSP had no answer for the CURRENT text within the budget; ComputeAsync returned null.</summary>
            public bool Pending;
        }

        // The Clarion LSP publishes diagnostics progressively for a file that just changed: an early
        // batch (sometimes empty) arrives first, with slower checks — e.g. the cross-file scope
        // resolution behind an undeclared-variable warning — landing in a later republish. A single
        // bounded WaitForDiagnostics can catch that early batch and mistake it for final: confirmed
        // live (lsp_diagnostics raced an authoritative-looking "0 entries" twice in a row before the
        // real, complete set — including the undeclared-variable warning — arrived on the 3rd query).
        // That empty-but-premature result is indistinguishable from a genuinely clean file using
        // WasPublished alone (both are "published, zero entries") — the same ambiguity PR #169
        // (bb77f85) fixed for the diagnostics pill via a null-vs-empty check, which doesn't help here
        // since this isn't null.
        //
        // Only an EMPTY result gets the extra scrutiny — a non-empty result already found something
        // real and returns immediately, so files with existing diagnostics see no added latency.
        // For an empty result, keep re-checking the (passive, non-blocking) diagnostics cache for a
        // short settle window and take whatever lands, so a slow-to-resolve identifier gets the extra
        // time its diagnostic needs instead of losing the race to the file's first, still-catching-up
        // publish.
        private const int SettleIntervalMs = 400;
        private const int SettleMaxChecks = 5; // ~2s extra ceiling, on top of the initial 1500ms wait

        // await Task.Delay, NOT Thread.Sleep: this runs on a thread-pool thread (both call sites
        // dispatch through Task.Run), and slow typing — keystrokes further apart than the page's 600ms
        // debounce — puts several of these requests in flight at once. Sleeping would park one pool
        // thread per request for the whole settle window; past the pool's core-count baseline .NET only
        // injects replacements at roughly 1-2/sec, so queuing delay compounds exactly when requests
        // overlap, which is the same slow-machine case this settle window exists to serve.
        private static async Task<List<LspClient.DiagnosticEntry>> WaitForSettledDiagnosticsAsync(string lspFileName, Timing timing = null)
        {
            var wait = SharedLspBridge.WaitForDiagnostics(lspFileName, 1500, true);
            bool complete = wait != null && !wait.Pending && wait.Entries != null;
            if (!complete)
            {
                // K2 (1c685f2e): pending is pending. The old fallback to the cache served whatever was cached for the
                // URI, which after an embeditor reopen was the ON-DISK module's publish (other line numbers), so a
                // squiggle sat on a comment and the real DO lines had none. The caller answers {markers:null,
                // pending:true}; the page keeps its current LSP markers and asks again.
                if (timing != null) { timing.WaitEnd = "timeout(1500ms,pending)"; timing.Pending = true; }
                return null;
            }
            List<LspClient.DiagnosticEntry> last = wait.Entries;
            string end = "complete";

            int polls = 0;
            bool republished = false;
            for (int i = 0; last.Count == 0 && i < SettleMaxChecks; i++)
            {
                await Task.Delay(SettleIntervalMs).ConfigureAwait(false);
                polls++;
                var next = SharedLspBridge.GetCachedDiagnostics(lspFileName);
                if (next == null) continue; // no fresher publish yet — keep waiting out the settle window
                last = next;
                if (last.Count > 0) { republished = true; break; } // a fuller batch landed — done, no need to keep waiting
            }
            if (timing != null)
                timing.WaitEnd = end + (polls == 0 ? "" : republished ? "+settle:republish@" + polls : "+settle:quiet@" + polls);
            return last;
        }

        private static bool InAnyRange(int line1, List<int[]> ranges)
        {
            foreach (var r in ranges)
                if (r != null && r.Length >= 2 && line1 >= r[0] && line1 <= r[1]) return true;
            return false;
        }

        private static Dictionary<string, object> Marker(int line, int col, int endLine, int endCol, string msg, int sev)
        {
            return new Dictionary<string, object>
            {
                { "line", line }, { "column", col }, { "endLine", endLine }, { "endColumn", endCol },
                { "message", msg }, { "severity", sev }
            };
        }

        private static int LspSevToMonaco(int lspSeverity)
        {
            switch (lspSeverity)
            {
                case 1: return SevError;
                case 2: return SevWarning;
                case 3: return SevInfo;
                case 4: return SevHint;
                default: return SevWarning;
            }
        }

        // Returns the structure keyword on a line (for the unterminated-structure message), or "Structure".
        private static string StructWord(string rawLine)
        {
            var m = StructWordRx.Match(Sanitize(rawLine ?? "").Trim());
            // "Window ITEMIZE(1)": a declaration keyword first on the line is the label, so name the
            // structure after the keyword that follows it.
            if (m.Success && m.Index == 0 && DeclarationStructKeywords.Contains(m.Value))
            {
                var next = m.NextMatch();
                if (next.Success) m = next;
            }
            return m.Success ? m.Value.ToUpperInvariant() : "Structure";
        }

        // Walks the openers and closers of a sanitized, upper-cased line from 'start', in order (see
        // InlineKeyword). 'pending' holds the column offsets of the openers still open on this line; a
        // closer (END, or each dot of a terminator run) closes the last of them first. Returns how many
        // closers were left over for the enclosing structures; 'pending' keeps what stays open.
        private static int WalkClosers(string upper, int start, List<int> pending)
        {
            int outer = 0;
            foreach (Match k in InlineKeyword.Matches(upper, Math.Min(start, upper.Length)))
            {
                if (k.Groups[1].Success && k.Groups[1].Value != "END") { pending.Add(k.Index); continue; }
                for (int c = k.Groups[2].Success ? k.Groups[2].Length : 1; c > 0; c--)
                {
                    if (pending.Count > 0) pending.RemoveAt(pending.Count - 1);
                    else outer++;
                }
            }
            return outer;
        }

        // The structure keyword of an open-stack entry, read from the entry's own column: an inline
        // opener's line can hold an earlier structure word ("OPEN(Window); LOOP").
        private static string EntryWord(string[] lines, int first, int[] entry)
        {
            string line = lines[entry[0] - first] ?? "";
            int col = Math.Max(0, Math.Min(line.Length, entry[1] - 1));
            return StructWord(line.Substring(col));
        }

        private static string[] SplitLines(string text)
        {
            return text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        }

        private static int FirstNonWs(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (!char.IsWhiteSpace(s[i])) return i;
            return 0;
        }

        // Blank out '!' line-comments and Clarion string-literal interiors while preserving the line's
        // length, so structure/DO detection never trips on the word "END"/"IF"/"DO" inside a string or
        // comment, and column positions of real code stay accurate.
        private static string Sanitize(string line)
        {
            if (string.IsNullOrEmpty(line)) return line ?? "";
            var sb = new StringBuilder(line.Length);
            bool inStr = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inStr)
                {
                    if (c == '\'')
                    {
                        // Doubled '' is an escaped quote inside the string — stays inside.
                        if (i + 1 < line.Length && line[i + 1] == '\'') { sb.Append(' '); sb.Append(' '); i++; continue; }
                        inStr = false; sb.Append('\''); continue;
                    }
                    sb.Append(' '); continue;
                }
                if (c == '\'') { inStr = true; sb.Append('\''); continue; }
                if (c == '!') { for (int j = i; j < line.Length; j++) sb.Append(' '); break; }
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
