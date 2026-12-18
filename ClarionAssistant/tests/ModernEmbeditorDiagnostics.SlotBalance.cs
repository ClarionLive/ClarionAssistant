using System;
using System.Collections.Generic;
using System.Linq;
using ClarionAssistant.Services;

// Regression coverage for the Modern Embeditor's per-embed-slot structure balance pass
// (ModernEmbeditorDiagnostics.ComputeAsync, Passes 2 & 3), with the LSP pass stubbed out.
//
// First case family: the POST-CONDITION LOOP (GH #222 follow-up). Clarion lets a trailing
// 'UNTIL expr' or 'WHILE expr' line close a LOOP in place of END — SoftVelocity's own
// libsrc\win\abbrowse.clw uses it. The balance pass only closed on END / '.', so every such LOOP
// was reported "LOOP is not terminated with END or '.' in this embed slot." The pre-condition form
// ('LOOP WHILE x' / 'LOOP UNTIL x') starts with LOOP, is an opener, and still needs END.
//
// Run:  tests\Run-Tests.ps1
//
// Not in ClarionAssistant.csproj — it has its own Main(). See VsCodeSettingsImporter.SmokeTest.cs's
// header for why these harnesses live outside the project.
static class SlotBalance
{
    static int pass = 0, fail = 0;
    static void Ok(string name, bool cond, string detail = null)
    {
        if (cond) { pass++; Console.WriteLine("  [ok]   " + name); }
        else { fail++; Console.WriteLine("  [FAIL] " + name + (detail != null ? "  -> " + detail : "")); }
    }

    // Whole buffer is one editable slot.
    static List<Dictionary<string, object>> Diag(params string[] lines)
    {
        string buf = string.Join("\r\n", lines);
        var ranges = new List<int[]> { new[] { 1, lines.Length } };
        return ModernEmbeditorDiagnostics.ComputeSlotChecks(buf, ranges, "TestProc");
    }

    // 1c685f2e item 7 fixture: a procedure with one embed slot (lines 4-7) holding an unterminated LOOP and a
    // DO of an undefined routine, and a DO of a routine that is defined OUTSIDE the slot, further down.
    static readonly string[] SplitFixture = {
        "TestProc PROCEDURE",                 // 1
        "  CODE",                             // 2
        "  ! für the slot below",        // 3
        "  LOOP",                             // 4  slot start: never terminated
        "    DO NoSuchRoutine",               // 5
        "    DO RealRtn",                     // 6
        "    x# += 1",                        // 7  slot end
        "  RETURN",                           // 8
        "! für: a comment with a cp1252 byte before the ROUTINE", // 9
        "RealRtn ROUTINE",                    // 10
        "  x# = 0"                            // 11
    };
    static readonly List<int[]> SplitSlot = new List<int[]> { new[] { 4, 7 } };

    static string Show(List<Dictionary<string, object>> ms)
    {
        if (ms.Count == 0) return "(no markers)";
        return string.Join(" | ", ms.Select(m => "L" + m["line"] + " sev" + m["severity"] + ": " + m["message"]));
    }

    static int Main()
    {
        // --- the reported snippet: two post-condition LOOPs, one UNTIL, one WHILE ---
        {
            var ms = Diag(
                "LOOP",
                "  x# += 1",
                "UNTIL x# > 10",
                "LOOP",
                "  x# -= 1",
                "WHILE x# > 0");
            Ok("LOOP..UNTIL and LOOP..WHILE: no markers", ms.Count == 0, Show(ms));
        }

        // --- a block IF nested inside a LOOP..UNTIL: END closes the IF, UNTIL closes the LOOP ---
        {
            var ms = Diag(
                "LOOP",
                "  IF a = 1",
                "    b# += 1",
                "  END",
                "UNTIL b# > 5",
                "c# = 1");
            Ok("IF nested in LOOP..UNTIL: no markers", ms.Count == 0, Show(ms));
        }

        // --- a LOOP..WHILE nested inside an IF: WHILE closes the LOOP, END closes the IF ---
        {
            var ms = Diag(
                "IF a = 1",
                "  LOOP",
                "    x# -= 1",
                "  WHILE x# > 0",
                "END");
            Ok("LOOP..WHILE nested in IF: no markers", ms.Count == 0, Show(ms));
        }

        // --- lowercase keywords ---
        {
            var ms = Diag(
                "loop",
                "  x# += 1",
                "until x# > 10",
                "loop",
                "  x# -= 1",
                "while x# > 0");
            Ok("lowercase loop..until / loop..while: no markers", ms.Count == 0, Show(ms));
        }

        // --- pre-condition forms: LOOP WHILE / LOOP UNTIL are openers that still need END ---
        {
            var ms = Diag(
                "LOOP WHILE x# > 0",
                "  x# -= 1",
                "END",
                "LOOP UNTIL x# > 10",
                "  x# += 1",
                "END");
            Ok("LOOP WHILE..END / LOOP UNTIL..END: no markers", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "LOOP WHILE x# > 0",
                "  x# -= 1");
            Ok("unterminated LOOP WHILE is still flagged",
                ms.Count == 1 && (int)ms[0]["severity"] == 8 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("LOOP is not terminated"), Show(ms));
        }
        {
            // The pre-condition LOOP's own WHILE is on the opener line — it must not close anything,
            // and a later UNTIL line does close it (post-condition closer on a pre-condition opener is
            // not something this check polices; it only balances).
            var ms = Diag(
                "LOOP UNTIL x# > 10",
                "  x# += 1");
            Ok("unterminated LOOP UNTIL is still flagged",
                ms.Count == 1 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("LOOP is not terminated"), Show(ms));
        }

        // --- UNTIL/WHILE with an IF (not a LOOP) on top must NOT close the IF ---
        {
            // The UNTIL belongs to nothing (IF is innermost), so END closes the IF and the LOOP is
            // left unterminated. A naive "UNTIL always closes" would pop the IF, let END close the
            // LOOP, and report nothing.
            var ms = Diag(
                "LOOP",
                "  IF a = 1",
                "    b# += 1",
                "  UNTIL b# > 5",
                "END");
            Ok("UNTIL with IF on top does not close the IF (LOOP left unterminated)",
                ms.Count == 1 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("LOOP is not terminated"), Show(ms));
        }
        {
            var ms = Diag(
                "IF a = 1",
                "  b# += 1",
                "WHILE b# > 5");
            Ok("WHILE with only an IF open does not close the IF",
                ms.Count == 1 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("IF is not terminated"), Show(ms));
        }

        // --- UNTIL/WHILE with nothing open: silent (no new warning class) ---
        {
            var ms = Diag(
                "x# = 1",
                "UNTIL x# > 10",
                "WHILE x# > 0");
            Ok("stray UNTIL/WHILE with nothing open: silent", ms.Count == 0, Show(ms));
        }

        // --- existing behaviour kept: a stray END still warns ---
        {
            var ms = Diag("x# = 1", "END");
            Ok("stray END still warns", ms.Count == 1 && (int)ms[0]["severity"] == 4, Show(ms));
        }

        // --- a prefixed name spelled like the keyword is not a closer ---
        {
            // Closed by END, so a While:Count misread as the WHILE closer would pop the LOOP early and
            // leave that END stray ("END has no matching structure").
            var ms = Diag(
                "LOOP",
                "  While:Count += 1",
                "END");
            Ok("While:Count (prefixed name) is a statement, not a closer", ms.Count == 0, Show(ms));
        }

        // --- an END inside a statement line closes the enclosing structure ---
        {
            // The reported shape: the OF line's END ends the CASE. Counted only at line start, the CASE
            // stayed open, took the LOOP's END, and the LOOP was reported unterminated.
            var ms = Diag(
                "LOOP a = 1 TO 12",
                "  CASE a",
                "  OF 5 OROF 7 TO 11; CYCLE END",
                "  b = 1",
                "END");
            Ok("OF ..; CYCLE END closes the CASE (LOOP not flagged)", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "LOOP a = 1 TO 12",
                "  CASE a",
                "  OF 5; CYCLE END");
            Ok("...and the LOOP left without its own END is still flagged",
                ms.Count == 1 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("LOOP is not terminated"), Show(ms));
        }
        {
            // The END belongs to the IF opened on the same line, so it closes nothing outer: the LOOP's
            // own END must still find the LOOP (no "END has no matching structure").
            var ms = Diag(
                "LOOP",
                "  x# += 1; IF x# > 5 THEN BREAK END",
                "END");
            Ok("x; IF .. THEN BREAK END closes only its own IF", ms.Count == 0, Show(ms));
        }
        {
            // Same for a trailing '.': it ends the IF opened on the line, not the LOOP.
            var ms = Diag(
                "LOOP",
                "  x# += 1; IF x# > 5 THEN BREAK.",
                "END");
            Ok("x; IF .. THEN BREAK. closes only its own IF", ms.Count == 0, Show(ms));
        }
        {
            // Names, strings and comments spelled END never close the CASE early.
            var ms = Diag(
                "CASE a",
                "OF 1; Loop:End = 1",
                "OF 2; SELF.End = 2",
                "OF 3; ?End{PROP:Hide} = 1",
                "OF 4; s = 'END' ! END",
                "OF 5; x = y{PROP:End}",
                "END");
            Ok("Loop:End / SELF.End / ?End / PROP:End / 'END' / ! END are not closers", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "loop a = 1 to 12",
                "  case a",
                "  of 5; cycle end",
                "end");
            Ok("lowercase of ..; cycle end closes the case", ms.Count == 0, Show(ms));
        }
        {
            // An IF opened mid-line and continued with '|': the END on the next line is the IF's, so the
            // CASE's own END must still find the CASE.
            var ms = Diag(
                "CASE a",
                "OF 1; IF b = 1 |",
                "        AND c = 2 THEN d = 1 END",
                "END");
            Ok("OF 1; IF .. | continued, its END on the next line closes the IF only", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "CASE a",
                "OF 1; IF b",
                "  c = 1",
                "ELSE; d = 1 END",
                "END");
            Ok("OF 1; IF b over several lines, closed by ELSE; .. END", ms.Count == 0, Show(ms));
        }
        {
            // Before the inline opener was tracked, the first END closed the CASE and the second was stray.
            var ms = Diag(
                "CASE a",
                "OF 1; IF b",
                "  c = 1",
                "  END",
                "END");
            Ok("OF 1; IF b closed by an END line of its own", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag("x# = 1; LOOP");
            Ok("an inline opener left open is never reported", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "IF a = 1",
                "  x = 1",
                "ELSIF a = 2 THEN x = 2 END");
            Ok("ELSIF .. THEN x END closes the IF", ms.Count == 0, Show(ms));
        }
        {
            // An IF/ELSIF ladder of THEN one-liners closed on its last line: that END is the ladder's,
            // so the enclosing IF's own END must still find it.
            var ms = Diag(
                "IF a",
                "  IF    b = 1 THEN x = 1",
                "  ELSIF b = 2 THEN x = 2",
                "  ELSIF b = 3 THEN x = 3 END",
                "END");
            Ok("IF .. THEN / ELSIF .. THEN .. END ladder closes only itself", ms.Count == 0, Show(ms));
        }
        {
            // The IF's '.' sits mid-line before ';': it closes that IF, which must not take the outer END.
            var ms = Diag(
                "IF a",
                "  p = 1; IF b THEN PEEK(p,p).; q = p",
                "  IF c THEN PEEK(q,q).; r = q",
                "END");
            Ok("x; IF .. THEN stmt.; y closes the IF at its mid-line '.'", ms.Count == 0, Show(ms));
        }
        {
            // UNTIL/WHILE must see the inline LOOP, not an earlier structure word on its line.
            var ms = Diag(
                "IF a",
                "  OPEN(Window); LOOP",
                "    x# += 1",
                "  UNTIL x# > 3",
                "END");
            Ok("OPEN(Window); LOOP .. UNTIL: the UNTIL closes the inline LOOP", ms.Count == 0, Show(ms));
            ms = Diag(
                "CASE a",
                "OF 1; CLEAR(Cus:Record); LOOP",
                "    x# += 1",
                "  WHILE x# < 3",
                "END");
            Ok("CLEAR(Cus:Record); LOOP .. WHILE: the WHILE closes the inline LOOP", ms.Count == 0, Show(ms));
        }
        {
            // Decimal points are not terminators; only the final '.' of "x = 1.5." is.
            var ms = Diag(
                "IF a",
                "  x = 1.5",
                "  y = .5; z = 2.25",
                "  w = FORMAT(y,@N10.)",
                "  v = 1.5.");
            Ok("decimals never close; '1.5.' closes once", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag("IF a THEN b = 1");
            Ok("a lone IF .. THEN stmt is never reported", ms.Count == 0, Show(ms));
        }
        {
            // The compiler needs no space before THEN. Read as a block IF, the line's own END went
            // unseen, the IF took the ACCEPT's END and the ACCEPT was reported not terminated.
            var ms = Diag(
                "ACCEPT",
                "  IF a = ''THEN CYCLE END",
                "  IF (b)THEN CYCLE END",
                "END");
            Ok("IF a = ''THEN / IF (b)THEN .. END are one-liners", ms.Count == 0, Show(ms));
        }
        {
            // The rest of the line is read from right after THEN: one character later and this
            // '.' would be skipped, leaving the IF open to take the ACCEPT's END.
            var ms = Diag(
                "ACCEPT",
                "  IF a = ''THEN.",
                "END");
            Ok("IF a = ''THEN. closes its own IF", ms.Count == 0, Show(ms));
        }
        {
            // THEN at the very end of the line: a block IF, nothing after THEN to read.
            var ms = Diag(
                "ACCEPT",
                "  IF a = ''THEN",
                "    CYCLE",
                "  END",
                "END");
            Ok("IF a = ''THEN at end of line is a block IF closed by its END", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "IF a = ''THEN",
                "  CYCLE");
            Ok("IF a = ''THEN at end of line without its own END is reported",
                ms.Count == 1 && ((string)ms[0]["message"]).StartsWith("IF is not terminated"), Show(ms));
        }
        {
            // A name that contains Then is not the keyword: these stay block IFs that need an END.
            var ms = Diag(
                "IF Then:Count = 1",
                "  x = 1",
                "IF Rec.Then = 1",
                "  x = 2",
                "IF ?Then{PROP:Hide} = 1",
                "  x = 3");
            Ok("Then:Count / Rec.Then / ?Then do not make an IF a one-liner",
                ms.Count == 3 && ms.All(m => ((string)m["message"]).StartsWith("IF is not terminated")), Show(ms));
        }
        {
            var ms = Diag(
                "LOOP",
                "  CASE a",
                "  OF 1",
                "    IF b",
                "      c = 1...");
            Ok("'...' closes three", ms.Count == 0, Show(ms));
        }
        {
            // The IF line's second dot closes the ELSE's IF ladder; the LOOP's END must still find it.
            var ms = Diag(
                "LOOP",
                "  IF a THEN b = 1",
                "  ELSE",
                "    IF c THEN d = 1..",
                "END");
            Ok("IF c THEN d = 1.. also closes the enclosing IF", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "LOOP",
                "  IF a THEN IF b THEN c = 1 END",
                "  END",
                "END");
            Ok("IF a THEN IF b THEN c END: the END closes the inner IF only", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "LOOP",
                "  CASE a",
                "  OF 1; CYCLE END.");
            Ok("CYCLE END. closes the CASE and the LOOP", ms.Count == 0, Show(ms));
        }
        {
            // ".." closes two: here the inline IF and the CASE.
            var ms = Diag(
                "LOOP",
                "  CASE a",
                "  OF 1; IF b THEN c = 1..",
                "  d = 1",
                "END");
            Ok("OF 1; IF .. THEN c = 1.. closes the IF and the CASE", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "LOOP",
                "  IF a",
                "    x = 1..");
            Ok("x = 1.. closes the IF and the LOOP", ms.Count == 0, Show(ms));
        }

        // --- MAP / MODULE / JOIN / ITEMIZE spelled as a data label are not openers ---
        {
            // The reported shape: a QUEUE field labelled Module took the QUEUE's END as a MODULE
            // block's, and the QUEUE was reported "not terminated".
            var ms = Diag(
                "PendingQ     QUEUE",
                "Module         LONG",
                "Item           &ItemType",
                "             END");
            Ok("QUEUE with a field labelled Module: no markers", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "Settings     GROUP",
                "Map            &MapType",
                "Join           LONG",
                "Itemize        LONG(0)",
                "             END");
            Ok("GROUP with fields labelled Map / Join / Itemize: no markers", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "module         long",
                "map            long",
                "  x# = 1",
                "END");
            Ok("lowercase module / map labels open nothing (the END is stray)",
                ms.Count == 1 && ((string)ms[0]["message"]).StartsWith("END has no matching"), Show(ms));
        }
        {
            // The real structures still open and still balance.
            var ms = Diag(
                "  MAP",
                "    MODULE('helpers.clw')",
                "Helper PROCEDURE(LONG pValue),LONG",
                "    END",
                "    module ('other.clw')   ! space before the paren",
                "Other PROCEDURE",
                "    END",
                "  END");
            Ok("MAP with MODULE('x') blocks: balanced, no markers", ms.Count == 0, Show(ms));
        }
        {
            var ms = Diag(
                "  MAP",
                "    MODULE('helpers.clw')",
                "Helper PROCEDURE",
                "    END");
            Ok("MAP left open after its MODULE's END is still flagged",
                ms.Count == 1 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("MAP is not terminated"), Show(ms));
        }
        {
            // The ';' form: MAP opens, the MODULE after ';' is not walked, and the line-leading END of
            // "END; END" closes the MAP, so nothing is reported. Without ';' in the lookahead the MAP
            // never opened and that END was reported as having no matching structure.
            var ms = Diag(
                "  MAP; MODULE('helpers.clw')",
                "Helper PROCEDURE",
                "  END; END");
            Ok("MAP; MODULE('x') .. END; END: no markers", ms.Count == 0, Show(ms));
            ms = Diag(
                "  MAP; MODULE('helpers.clw')",
                "Helper PROCEDURE");
            Ok("MAP; MODULE('x') never closed: the MAP is flagged",
                ms.Count == 1 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("MAP is not terminated"), Show(ms));
        }
        {
            var ms = Diag(
                "Color        ITEMIZE(1),PRE(Clr)",
                "Red            EQUATE",
                "             END",
                "             ITEMIZE,PRE(Shp)",
                "Square         EQUATE",
                "             END",
                "             ITEMIZE",
                "Low            EQUATE",
                "             END");
            Ok("labelled, bare and bare-with-attributes ITEMIZE: balanced", ms.Count == 0, Show(ms));
        }
        {
            // In code: an assignment to a variable named map is a statement, not a MAP.
            var ms = Diag(
                "LOOP",
                "  map &= otherMap",
                "  x# += 1",
                "END");
            Ok("map &= otherMap inside a LOOP: no markers", ms.Count == 0, Show(ms));
        }
        {
            // An empty MAP closed on its own line opens and closes itself; Map.Init() is a call.
            var ms = Diag(
                "LOOP",
                "  MAP.",
                "  Map.Init()",
                "END");
            Ok("MAP. and Map.Init() inside a LOOP: no markers", ms.Count == 0, Show(ms));
        }
        {
            // A header continued on the next line still opens its block (PR #316 review): '|' counts.
            var ms = Diag(
                "  MAP |",
                "  END",
                "Clr  ITEMIZE |",
                "       ,PRE(C)",
                "Red    EQUATE",
                "     END");
            Ok("MAP | and ITEMIZE | (continued headers): balanced", ms.Count == 0, Show(ms));
        }
        {
            // Combined with the OMIT skip (PR #323) and inline closers (PR #311): an OMITted MAP block
            // contributes nothing, the real MAP after it balances, and an inline END on a statement
            // line inside a LOOP closes only that LOOP.
            var ms = Diag(
                "  OMIT('***')",
                "  MAP",
                "***",
                "  MAP",
                "    MODULE('x.clw')",
                "    END",
                "  END",
                "LOOP",
                "  CASE a",
                "  OF 1; CYCLE END",
                "END");
            Ok("OMIT'd MAP + real MAP + inline END: balanced", ms.Count == 0, Show(ms));
        }
        {
            // A structure whose label is itself a declaration keyword still opens.
            var ms = Diag(
                "Window       ITEMIZE(1),PRE(W)",
                "A              EQUATE",
                "             END",
                "File         GROUP,PRE(F)",
                "B              LONG",
                "             END");
            Ok("Window ITEMIZE(1) and File GROUP: balanced", ms.Count == 0, Show(ms));
            ms = Diag("Window       ITEMIZE(1),PRE(W)", "A              EQUATE");
            Ok("Window ITEMIZE(1) left open is flagged",
                ms.Count == 1 && ((string)ms[0]["message"]).StartsWith("ITEMIZE is not terminated"), Show(ms));
        }
        {
            var ms = Diag("Color        ITEMIZE(1),PRE(Clr)", "Red            EQUATE");
            Ok("unterminated ITEMIZE still flagged",
                ms.Count == 1 && ((string)ms[0]["message"]).StartsWith("ITEMIZE is not terminated"), Show(ms));
        }
        {
            var ms = Diag(
                "OrderView    VIEW(Orders)",
                "               JOIN(Itm:OrderKey,Ord:Id)",
                "               END",
                "             END");
            Ok("VIEW with a JOIN: balanced", ms.Count == 0, Show(ms));
            ms = Diag(
                "OrderView    VIEW(Orders)",
                "               JOIN(Itm:OrderKey,Ord:Id)",
                "             END");
            Ok("VIEW whose JOIN took the only END: the VIEW is flagged",
                ms.Count == 1 && (int)ms[0]["line"] == 1 &&
                ((string)ms[0]["message"]).StartsWith("VIEW is not terminated"), Show(ms));
        }

        // --- 1c685f2e 8.6: [diag-timing] names WHY the LSP pass did not run (skip=) ---
        {
            var one = new List<int[]> { new[] { 1, 1 } };
            Func<string, string, List<int[]>, string> skip = (file, buf, ranges) =>
            {
                var t = new ModernEmbeditorDiagnostics.Timing();
                ModernEmbeditorDiagnostics.ComputeAsync(file, buf, ranges, timing: t).GetAwaiter().GetResult();
                return t.Skip ?? "(null)";
            };
            SharedLspBridge.Reset();
            SharedLspBridge.Running = true;
            SharedLspBridge.FixedEntries.Add(new LspClient.DiagnosticEntry { Line = 0, Character = 0, EndLine = 0, EndCharacter = 3, Severity = 1, Message = "lsp says" });
            Ok("8.6 empty buffer -> skip=emptyBuffer", skip("x.clw", "", one) == "emptyBuffer", skip("x.clw", "", one));
            Ok("8.6 empty ranges -> skip=emptyRanges", skip("x.clw", "x = 1", new List<int[]>()) == "emptyRanges", skip("x.clw", "x = 1", new List<int[]>()));
            Ok("8.6 null ranges -> skip=emptyRanges", skip("x.clw", "x = 1", null) == "emptyRanges", skip("x.clw", "x = 1", null));
            Ok("8.6 no LSP file name -> skip=noFile", skip("", "x = 1", one) == "noFile", skip("", "x = 1", one));
            Ok("8.6 LSP ran -> skip is null", skip("x.clw", "x = 1", one) == "(null)", skip("x.clw", "x = 1", one));
            SharedLspBridge.Running = false;
            Ok("8.6 server not running -> skip=lspDown", skip("x.clw", "x = 1", one) == "lspDown", skip("x.clw", "x = 1", one));
            SharedLspBridge.Reset();

            // K2: no answer for the CURRENT text within the wait -> null (the host replies {markers:null, pending:true}),
            // never the cache: after an embeditor reopen that held the on-disk module's publish (other line numbers).
            SharedLspBridge.Running = true;
            SharedLspBridge.PendingResult = true;
            SharedLspBridge.CachedEntries = new List<LspClient.DiagnosticEntry> {
                new LspClient.DiagnosticEntry { Line = 0, Character = 0, EndLine = 0, EndCharacter = 3, Severity = 1, Message = "from another text" } };
            var kt = new ModernEmbeditorDiagnostics.Timing();
            var pendingMarkers = ModernEmbeditorDiagnostics.ComputeAsync("x.clw", "x = 1", one, timing: kt).GetAwaiter().GetResult();
            Ok("K2 a pending wait -> ComputeAsync returns null (pending), not the cached entries",
                pendingMarkers == null && kt.Pending, pendingMarkers == null ? "null" : Show(pendingMarkers));
            Ok("K2 ...and the cache is not even consulted", SharedLspBridge.CachedCalls == 0, "cached calls=" + SharedLspBridge.CachedCalls);
            SharedLspBridge.Reset();
        }

        // --- 1c685f2e item 7: the slot checks are their own pure function; the LSP pass carries LSP markers only ---
        {
            string buf = string.Join("\r\n", SplitFixture);

            SharedLspBridge.Reset();
            SharedLspBridge.Running = true;   // even with a server "running", the slot pass must not touch it
            var slot = ModernEmbeditorDiagnostics.ComputeSlotChecks(buf, SplitSlot, "TestProc");
            Ok("7.3 ComputeSlotChecks never touches SharedLspBridge (every stub counter 0)",
                SharedLspBridge.TotalCalls == 0,
                "IsRunning=" + SharedLspBridge.IsRunningCalls + " sync=" + SharedLspBridge.SyncCalls + " wait=" + SharedLspBridge.WaitCalls + " cached=" + SharedLspBridge.CachedCalls);
            Ok("7.4 DO NoSuchRoutine is flagged",
                slot.Any(m => (int)m["line"] == 5 && ((string)m["message"]).Contains("'NoSuchRoutine' is not defined")), Show(slot));
            Ok("7.4 DO RealRtn (defined outside the slot, later in the buffer) is not",
                !slot.Any(m => ((string)m["message"]).Contains("RealRtn")), Show(slot));
            Ok("7.4 the unterminated LOOP in the slot is flagged",
                slot.Any(m => (int)m["line"] == 4 && ((string)m["message"]).StartsWith("LOOP is not terminated")), Show(slot));

            // 7.5: the same fixture decoded from a UTF-8-with-BOM file and from a cp1252 file.
            var cp1252 = System.Text.Encoding.GetEncoding(1252);
            byte[] ansiBytes = cp1252.GetBytes(buf);
            byte[] utf8Bytes = new System.Text.UTF8Encoding(true).GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(buf)).ToArray();
            string fromAnsi = cp1252.GetString(ansiBytes);
            string fromUtf8;
            using (var r = new System.IO.StreamReader(new System.IO.MemoryStream(utf8Bytes), System.Text.Encoding.UTF8, true)) fromUtf8 = r.ReadToEnd();
            Ok("7.5 seeded: the cp1252 bytes really hold 0xFC (the check could tell the encodings apart)",
                ansiBytes.Contains((byte)0xFC) && !utf8Bytes.Skip(3).Contains((byte)0xFC));
            Ok("7.5 the same markers from the BOM file and the cp1252 file",
                Show(ModernEmbeditorDiagnostics.ComputeSlotChecks(fromUtf8, SplitSlot, "TestProc")) ==
                Show(ModernEmbeditorDiagnostics.ComputeSlotChecks(fromAnsi, SplitSlot, "TestProc")) && Show(slot) ==
                Show(ModernEmbeditorDiagnostics.ComputeSlotChecks(fromAnsi, SplitSlot, "TestProc")));

            // 7.2: the LSP pass over the same buffer returns ONLY the server's entry, no slot markers.
            SharedLspBridge.Reset();
            SharedLspBridge.Running = true;
            SharedLspBridge.FixedEntries.Add(new LspClient.DiagnosticEntry { Line = 5, Character = 4, EndLine = 5, EndCharacter = 9, Severity = 2, Message = "from the server" });
            var lsp = ModernEmbeditorDiagnostics.ComputeAsync("x.clw", buf, SplitSlot).GetAwaiter().GetResult();
            Ok("7.2 ComputeAsync carries only the LSP entry (no slot markers)",
                lsp.Count == 1 && (string)lsp[0]["message"] == "from the server" && (int)lsp[0]["line"] == 6, Show(lsp));
            SharedLspBridge.Reset();

            // 7.4b: a real ABC shape. The procedure name also appears as a MAP prototype, and the local
            // ThisWindow CLASS holds column-1 method prototypes (Coder-A found master's scope scan taking
            // those for the procedure header). The routine set must still hold the real routine and only it.
            string abc = string.Join("\r\n", new[] {
                "  MEMBER('app.clw')",                          // 1
                "  MAP",                                        // 2
                "Browse PROCEDURE",                             // 3  the MAP prototype of the same name
                "  END",                                        // 4
                "Browse PROCEDURE",                             // 5  the real header
                "ThisWindow           CLASS(WindowManager)",    // 6
                "Init PROCEDURE(),BYTE,PROC,DERIVED",           // 7  column-1 method prototype
                "Kill PROCEDURE(),BYTE,PROC,DERIVED",           // 8
                "                     END",                     // 9
                "  CODE",                                       // 10
                "  GlobalResponse = ThisWindow.Run()",          // 11
                "  DO RefreshTotals",                           // 12 slot
                "  DO NotThere",                                // 13 slot
                "RefreshTotals ROUTINE",                        // 14
                "  x# = 1",                                     // 15
                "ThisWindow.Init PROCEDURE",                    // 16
                "  CODE",                                       // 17
                "  RETURN ReturnValue" });                      // 18
            var abcMarkers = ModernEmbeditorDiagnostics.ComputeSlotChecks(abc, new List<int[]> { new[] { 12, 13 } }, "Browse");
            Ok("7.4b ABC shape: DO NotThere flagged, DO RefreshTotals not",
                abcMarkers.Count == 1 && (int)abcMarkers[0]["line"] == 13 && ((string)abcMarkers[0]["message"]).Contains("NotThere"), Show(abcMarkers));

            // R11: the slice form. The page sends only the slot's text and the span map's routine names; the
            // markers must be the full-buffer form's, at the same Monaco lines.
            var sliceSlots = new List<ModernEmbeditorDiagnostics.SlotText> {
                new ModernEmbeditorDiagnostics.SlotText { Start = 4, Text = string.Join("\r\n", SplitFixture.Skip(3).Take(4)) } };
            var fromSlice = ModernEmbeditorDiagnostics.ComputeSlotChecks(sliceSlots, new[] { "RealRtn" });
            Ok("R11 slice form: the same markers at the same Monaco lines as the full-buffer form",
                Show(fromSlice) == Show(slot), Show(fromSlice) + " vs " + Show(slot));
            var typed = new List<ModernEmbeditorDiagnostics.SlotText> {
                new ModernEmbeditorDiagnostics.SlotText { Start = 20, Text = "  DO Fresh\r\nFresh ROUTINE\r\n  x# = 1" } };
            Ok("R11 slice form: a ROUTINE typed inside a slot counts (no marker for DO Fresh)",
                ModernEmbeditorDiagnostics.ComputeSlotChecks(typed, new[] { "RealRtn" }).Count == 0,
                Show(ModernEmbeditorDiagnostics.ComputeSlotChecks(typed, new[] { "RealRtn" })));
            var twoSlots = new List<ModernEmbeditorDiagnostics.SlotText> {
                new ModernEmbeditorDiagnostics.SlotText { Start = 10, Text = "  x# = 1" },
                new ModernEmbeditorDiagnostics.SlotText { Start = 50, Text = "  x# = 2\r\n  IF a = 1" } };
            var tm = ModernEmbeditorDiagnostics.ComputeSlotChecks(twoSlots, new string[0]);
            Ok("R11 slice form: each slot is balanced on its own, lines offset by its start (IF at 51)",
                tm.Count == 1 && (int)tm[0]["line"] == 51 && ((string)tm[0]["message"]).StartsWith("IF is not terminated"), Show(tm));

            // 7.6: budget on a module-sized buffer (86k lines) with one 30-line slot.
            var big = new System.Text.StringBuilder();
            big.Append("BigProc PROCEDURE\r\n  CODE\r\n");
            for (int i = 0; i < 30; i++) big.Append(i == 5 ? "  DO NoSuchRoutine\r\n" : "  x# += 1\r\n");
            int n = 32;
            while (n < 86000) { big.Append(n % 500 == 0 ? "Rtn" + n + " ROUTINE\r\n" : "    IF LOC:Count > 0 THEN DO Rtn500. ! padding\r\n"); n++; }
            string bigBuf = big.ToString();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var bigMarkers = ModernEmbeditorDiagnostics.ComputeSlotChecks(bigBuf, new List<int[]> { new[] { 3, 32 } }, "BigProc");
            long ms = sw.ElapsedMilliseconds;
            Console.WriteLine("  (7.6: 86,000-line buffer, one 30-line slot: " + ms + " ms, " + bigMarkers.Count + " marker(s))");
            Ok("7.6 86k-line buffer, one slot: under 1000 ms and the DO is flagged",
                ms < 1000 && bigMarkers.Any(m => ((string)m["message"]).Contains("NoSuchRoutine")), ms + " ms; " + Show(bigMarkers));
        }

        // --- an unconditional OMIT block is not code: its ENDs and openers pair with nothing outside ---
        {
            // The reported shape: a CASE holding an OMIT body with one END too many (and a stray ELSE,
            // as in the real code). Read as code, that END closed the CASE, the CASE's own END closed
            // the IF, and the IF's END was reported as having no matching structure.
            var ms = Diag(
                "IF a = 1",
                "  CASE b",
                "  OF 'X'",
                "    c# = 1",
                "  OMIT('xxx')",
                "    IF c# = 2",
                "      c# = 3",
                "    END",
                "    ELSE  ! no structure here",
                "      c# = 4",
                "    END",
                "  !xxx",
                "  ELSE",
                "    c# = 5",
                "  END",
                "END");
            Ok("OMIT body with a stray ELSE and an extra END: no markers", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  OMIT('***')",
                "  LOOP",
                "    x# += 1",
                "  !***",
                "END");
            Ok("an opener left open in an OMIT body is not reported and closes nothing", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  OMIT('ENDX')",
                "  END  ! endx: lower case does not end the block",
                "  END",
                "  !ENDX",
                "END");
            Ok("the terminator is case-sensitive, as in the compiler", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  OMIT('**')  ! ** on the OMIT line itself ends the block",
                "END");
            Ok("a terminator after the argument on the OMIT line ends the block there", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  OMIT('zz')  ! no terminator yet: still being typed",
                "  x# = 1",
                "END");
            Ok("an OMIT with no terminator in the slot stays code (no new marker on the IF)", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  omit ('zz')",
                "  END",
                "  !zz",
                "END");
            Ok("lower-case omit with a space before ( is recognised", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  OMIT('it''s')",
                "  END",
                "  ! it's done",
                "END");
            Ok("a doubled quote in the terminator is one quote", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  x# = 1 ! OMIT('zz')",
                "  END",
                "  !zz",
                "END");
            Ok("OMIT( after other text is not a directive: the extra END is still counted",
                ms.Count == 1 && ((string)ms[0]["message"]).StartsWith("END has no matching structure") && (int)ms[0]["line"] == 5, Show(ms));

            var sliceOmit = new List<ModernEmbeditorDiagnostics.SlotText> {
                new ModernEmbeditorDiagnostics.SlotText { Start = 40, Text = "IF a = 1\r\nOMIT('zz')\r\n  END\r\n!zz\r\nEND" } };
            var sm = ModernEmbeditorDiagnostics.ComputeSlotChecks(sliceOmit, new string[0]);
            Ok("slice form (slot starting at line 40): the OMIT body is skipped there too", sm.Count == 0, Show(sm));

            // The undefined-routine check runs only when the procedure has routines, hence RealRtn.
            ms = Diag(
                "TestProc PROCEDURE",
                "  CODE",
                "  OMIT('***')",
                "  DO NoSuchRoutine",
                "  !***",
                "  DO RealRtn",
                "RealRtn ROUTINE",
                "  x# = 0");
            Ok("a DO in an OMIT body is not checked", ms.Count == 0, Show(ms));

            ms = Diag(
                "IF a = 1",
                "  OMIT('***', _SomeFlag_)",
                "  END",
                "  !***",
                "END");
            Ok("a conditional OMIT stays code: its extra END is still counted",
                ms.Count == 1 && ((string)ms[0]["message"]).StartsWith("END has no matching structure") && (int)ms[0]["line"] == 5, Show(ms));
        }

        Console.WriteLine();
        Console.WriteLine("  " + pass + " passed, " + fail + " failed.");
        return fail == 0 ? 0 : 1;
    }
}
