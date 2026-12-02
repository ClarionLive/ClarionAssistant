using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClarionAssistant.Services;

// query_knowledge no longer fails on ordinary text, and every query that worked keeps its results.
//
//   * Before: the text went to FTS5 MATCH as written, so "6.4.0", "Main.clw", "PRE:Field", "-tab" or an unbalanced
//     quote failed with "fts5: syntax error", "no such column" or "unterminated string".
//   * Now Search still runs the text as written first; only when FTS5 rejects it does it search again as plain
//     words (KnowledgeService.BuildFtsQuery: every word quoted, all of them required).
//   * Against a REAL knowledge database (temporary file, FTS5 loaded as the addin loads it), with entries that
//     contain "or", "and", "not", "Tables" and a retired entry:
//       - queries that worked before return the same entries: OR, NOT, prefix*, column:term, "phrases", plain words;
//       - queries that failed now run as plain words and find their entries;
//       - there is no any-word fallback: a query whose words no entry has all of returns nothing;
//       - only returned entries are bumped (reference count), exactly once;
//       - a corrupt FTS index still throws Corrupt: only SQLITE_ERROR (a rejected query) is retried.
// Run:  tests\Run-Tests.ps1
static class KnowledgeFtsQueryTest
{
    static int pass = 0, fail = 0;
    static void Ok(string name, bool cond, string detail)
    {
        if (cond) { pass++; Console.WriteLine("  [ok]   " + name); }
        else { fail++; Console.WriteLine("  [FAIL] " + name + (detail != null ? "  -> " + detail : "")); }
    }

    /// <summary>Search, returning the titles found, or "EXCEPTION: ..." as the only element.</summary>
    static List<string> Titles(KnowledgeService ks, string query)
    {
        try { return ks.Search(query, 20).Select(e => e.Title).ToList(); }
        catch (Exception ex) { return new List<string> { "EXCEPTION: " + ex.Message.Replace("\r", " ").Replace("\n", " ") }; }
    }

    static string Show(List<string> titles) { return titles.Count == 0 ? "(none)" : string.Join(" | ", titles.ToArray()); }

    static bool Threw(List<string> r) { return r.Count == 1 && r[0].StartsWith("EXCEPTION"); }

    /// <summary>The same titles, in any order.</summary>
    static bool Same(List<string> r, params string[] expected)
    {
        return r.Count == expected.Length && expected.All(r.Contains);
    }

    const string Release = "Release 6.4.0 changed the tab strip";
    const string Crlf = "Main.clw needs CRLF";
    const string Prefix = "PRE:Field prefixes";
    const string Editor = "replace_range inserts LF";
    const string Undo = "Undo history after a long session";
    const string Trailing = "Strip trailing spaces";
    const string TabOrder = "Tab order of a window";
    const string Tables = "Tables or views";
    const string Templates = "Template CRLF rules";
    const string Retired = "Tab strip wraps (retired)";

    static int Main(string[] args)
    {
        // ---- the plain-words query builder ----
        Ok("empty query -> null", KnowledgeService.BuildFtsQuery("   ") == null, null);
        Ok("null query -> null", KnowledgeService.BuildFtsQuery(null) == null, null);
        Ok("control characters only -> null", KnowledgeService.BuildFtsQuery("\0\u0001") == null, null);
        Ok("one word -> one quoted string", KnowledgeService.BuildFtsQuery("Main.clw") == "\"Main.clw\"",
            KnowledgeService.BuildFtsQuery("Main.clw"));
        Ok("words -> quoted, all of them (space = FTS5 AND)",
            KnowledgeService.BuildFtsQuery(" version  6.4.0\tPRE:Field ") == "\"version\" \"6.4.0\" \"PRE:Field\"",
            KnowledgeService.BuildFtsQuery(" version  6.4.0\tPRE:Field "));
        Ok("an embedded double quote is doubled", KnowledgeService.BuildFtsQuery("say \"hi") == "\"say\" \"\"\"hi\"",
            KnowledgeService.BuildFtsQuery("say \"hi"));
        Ok("a NUL splits words (FTS5 stops reading a quoted string at a NUL)",
            KnowledgeService.BuildFtsQuery("tab\0strip") == "\"tab\" \"strip\"", KnowledgeService.BuildFtsQuery("tab\0strip"));

        // ---- a real knowledge database ----
        string dir = Path.Combine(Path.GetTempPath(), "ca-knowledge-fts-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string db = Path.Combine(dir, "memory.db");
        try
        {
            using (var ks = new KnowledgeService(db))
            {
                int idRelease = ks.AddEntry(Release, "After 6.4.0 the tab strip scrolls when it overflows.", "decision", "tabs");
                ks.AddEntry(Crlf, "Main.clw must keep CRLF line endings after every edit.", "gotcha", "crlf");
                ks.AddEntry(Prefix, "A PRE:Field reference resolves through the file prefix.", "pattern", "prefix");
                ks.AddEntry(Editor, "replace_range sends LF-only line breaks.", "gotcha", "editor");
                ks.AddEntry(Undo, "The undo history grows after a long editing session.", "debug_insight", "editor");
                ks.AddEntry(Trailing, "Strip trailing spaces before comparing two lines.", "pattern", "text");
                ks.AddEntry(TabOrder, "The tab order follows the control order in the WINDOW structure.", "pattern", "window");
                ks.AddEntry(Tables, "Either a table or a view can back a browse, not both.", "pattern", "data");
                ks.AddEntry(Templates, "Templates do not convert CRLF, and they keep the file encoding.", "gotcha", "crlf");
                int idRetired = ks.AddEntry(Retired, "The tab strip wraps instead of scrolling.", "gotcha", "tabs");
                ks.SupersedeEntry(idRetired, KnowledgeService.RetractedNoReplacement);

                Ok("database created at the given path, not in %APPDATA%", File.Exists(db), db);

                // Queries that worked before: same entries as before (this block passes on the old code too).
                var r = Titles(ks, "tab strip");
                Ok("kept: plain words, all required", Same(r, Release), Show(r));
                r = Titles(ks, "tab OR strip");
                Ok("kept: OR is an operator (entries with only the word 'or' are not added)", Same(r, Release, Trailing, TabOrder), Show(r));
                r = Titles(ks, "crlf NOT template");
                Ok("kept: NOT excludes (the template entry stays out)", Same(r, Crlf), Show(r));
                r = Titles(ks, "templ*");
                Ok("kept: prefix search", Same(r, Templates), Show(r));
                r = Titles(ks, "title:tab");
                Ok("kept: column filter", Same(r, Release, TabOrder), Show(r));
                r = Titles(ks, "\"tab strip\"");
                Ok("kept: phrase in order", Same(r, Release), Show(r));
                r = Titles(ks, "\"strip tab\"");
                Ok("kept: phrase out of order finds nothing", r.Count == 0, Show(r));
                r = Titles(ks, "tab strip wraps");
                Ok("kept: only a retired entry has all words -> nothing", r.Count == 0, Show(r));

                // Queries that failed before: now searched as plain words.
                r = Titles(ks, "6.4.0");
                Ok("was a syntax error: \"6.4.0\" finds the release entry", Same(r, Release), Show(r));
                r = Titles(ks, "Main.clw");
                Ok("was a syntax error: \"Main.clw\" finds the CRLF entry", Same(r, Crlf), Show(r));
                r = Titles(ks, "PRE:Field");
                Ok("was 'no such column: PRE': \"PRE:Field\" finds the prefix entry", Same(r, Prefix), Show(r));
                r = Titles(ks, "-tab");
                Ok("was 'no such column: tab': \"-tab\" finds the tab entries", Same(r, Release, TabOrder), Show(r));
                r = Titles(ks, "tab strip after 6.4.0");
                Ok("was a syntax error: a sentence whose words one entry has all of finds it", Same(r, Release), Show(r));
                r = Titles(ks, "21 min after 6.4.0 tab strip");
                Ok("no any-word fallback: no entry has all words -> nothing", r.Count == 0, Show(r));

                foreach (var q in new[] { "\"unbalanced", "a\"b", "a AND", "NOT", "OR", "(tab", "+", "-", "\"\"", "tab.", ".", ":",
                                          "tab\0strip", "\0", "C++", "{title}: tab", "NEAR(tab strip)", "^tab" })
                {
                    r = Titles(ks, q);
                    Ok("runs without an exception: " + q.Replace("\0", "\\0"), !Threw(r), Show(r));
                }

                // Only returned entries are bumped, exactly once per search; no other entry is touched.
                Func<string> counts = () => string.Join(",", Enumerable.Range(1, idRetired)
                    .Select(id => id == idRelease ? "R" : ks.GetEntry(id).ReferenceCount.ToString()).ToArray());
                int before = ks.GetEntry(idRelease).ReferenceCount;
                string others = counts();
                Titles(ks, "6.4.0");
                Ok("a search that falls back to plain words bumps its result once, and nothing else",
                    ks.GetEntry(idRelease).ReferenceCount == before + 1 && counts() == others,
                    before + " -> " + ks.GetEntry(idRelease).ReferenceCount + "; others " + others + " -> " + counts());
                before = ks.GetEntry(idRelease).ReferenceCount;
                others = counts();
                Titles(ks, "21 min after 6.4.0 tab strip");
                Ok("a search that finds nothing bumps nothing", ks.GetEntry(idRelease).ReferenceCount == before && counts() == others,
                    before + " -> " + ks.GetEntry(idRelease).ReferenceCount + "; others " + others + " -> " + counts());

                r = Titles(ks, "  ");
                Ok("an empty query still lists the recent entries (retired one excluded)", r.Count == 9 && !r.Contains(Retired), Show(r));
            }

            // A corrupt FTS index is not a rejected query: it is never swallowed by the plain-words retry.
            string corruptDb = Path.Combine(dir, "corrupt.db");
            using (var ks = new KnowledgeService(corruptDb))
            {
                for (int i = 0; i < 20; i++)
                    ks.AddEntry("Release 6.4.0 note " + i, "After 6.4.0 the tab strip scrolls, note " + i + ".", "decision", "tabs");
                using (var conn = new System.Data.SQLite.SQLiteConnection("Data Source=" + corruptDb + ";Version=3;"))
                {
                    conn.Open();
                    using (var cmd = new System.Data.SQLite.SQLiteCommand(
                        "UPDATE knowledge_fts_data SET block = X'0102030405060708090A0B0C0D0E0F10' WHERE id > 10", conn))
                        cmd.ExecuteNonQuery();
                }
                foreach (var q in new[] { "tab", "6.4.0" })
                {
                    System.Data.SQLite.SQLiteErrorCode? code = null;
                    try { ks.Search(q, 20); }
                    catch (System.Data.SQLite.SQLiteException ex) { code = ex.ResultCode; }
                    Ok("corrupt index: \"" + q + "\" throws Corrupt (not retried away, not reported as a syntax error)",
                        code == System.Data.SQLite.SQLiteErrorCode.Corrupt, code.HasValue ? code.Value.ToString() : "no exception");
                }
            }
        }
        finally
        {
            try { System.Data.SQLite.SQLiteConnection.ClearAllPools(); Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine("  " + pass + " passed, " + fail + " failed");
        return fail == 0 ? 0 : 1;
    }
}
