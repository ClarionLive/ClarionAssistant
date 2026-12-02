using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClarionAssistant.Services;

// query_knowledge searches with the agent's text as plain words, not as FTS5 query syntax.
//
//   * Before: the text went to MATCH as it was, so "6.4.0", "Main.clw", "PRE:Field", "-tab", an unbalanced quote or
//     the words AND/OR/NOT failed with "fts5: syntax error", "no such column" or "unterminated string".
//   * KnowledgeService.BuildFtsQuery quotes every word (embedded " doubled; white space and control characters split
//     words) and joins them for all words (implicit AND) or any word (OR).
//   * Search tries all words first, so a query that found entries before returns the same ones; only when nothing
//     matches all words does it fall back to any word, ranked.
//   * Against a REAL knowledge database (temporary file, FTS5 loaded as the addin loads it): every such query runs
//     without an exception, punctuated words find the entry that contains them, a two-word query that matches an
//     entry with both returns only such entries, a sentence-style query falls back and ranks the best match first,
//     and an empty query still lists the most recent entries.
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

    const string Release = "Release 6.4.0 changed the tab strip";
    const string Crlf = "Main.clw needs CRLF";
    const string Prefix = "PRE:Field prefixes";
    const string Editor = "replace_range inserts LF";
    const string Undo = "Undo history after a long session";
    const string Trailing = "Strip trailing spaces";
    const string TabOrder = "Tab order of a window";

    static int Main(string[] args)
    {
        // ---- the pure query builder ----
        Ok("empty query -> null (Search lists recent entries)", KnowledgeService.BuildFtsQuery("   ") == null, null);
        Ok("null query -> null", KnowledgeService.BuildFtsQuery(null) == null, null);
        Ok("control characters only -> null", KnowledgeService.BuildFtsQuery("\0\u0001") == null, null);
        Ok("one word -> one quoted string", KnowledgeService.BuildFtsQuery("Main.clw") == "\"Main.clw\"",
            KnowledgeService.BuildFtsQuery("Main.clw"));
        Ok("words -> quoted, all of them (space = FTS5 AND)",
            KnowledgeService.BuildFtsQuery(" version  6.4.0\tPRE:Field ") == "\"version\" \"6.4.0\" \"PRE:Field\"",
            KnowledgeService.BuildFtsQuery(" version  6.4.0\tPRE:Field "));
        Ok("anyWord -> joined with OR",
            KnowledgeService.BuildFtsQuery("version 6.4.0", true) == "\"version\" OR \"6.4.0\"",
            KnowledgeService.BuildFtsQuery("version 6.4.0", true));
        Ok("an embedded double quote is doubled", KnowledgeService.BuildFtsQuery("say \"hi") == "\"say\" \"\"\"hi\"",
            KnowledgeService.BuildFtsQuery("say \"hi"));
        Ok("AND / NOT are quoted like any word", KnowledgeService.BuildFtsQuery("a AND NOT b") == "\"a\" \"AND\" \"NOT\" \"b\"",
            KnowledgeService.BuildFtsQuery("a AND NOT b"));
        Ok("a NUL splits words (FTS5 stops reading a quoted string at a NUL)",
            KnowledgeService.BuildFtsQuery("tab\0strip") == "\"tab\" \"strip\"", KnowledgeService.BuildFtsQuery("tab\0strip"));

        // ---- a real knowledge database ----
        string dir = Path.Combine(Path.GetTempPath(), "ca-knowledge-fts-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string db = Path.Combine(dir, "memory.db");
        try
        {
            using (var ks = new KnowledgeService(db))
            {
                ks.AddEntry(Release, "After 6.4.0 the tab strip scrolls when it overflows.", "decision", "tabs");
                ks.AddEntry(Crlf, "Main.clw must keep CRLF line endings after every edit.", "gotcha", "crlf");
                ks.AddEntry(Prefix, "A PRE:Field reference resolves through the file prefix.", "pattern", "prefix");
                ks.AddEntry(Editor, "replace_range sends LF-only line breaks.", "gotcha", "editor");
                ks.AddEntry(Undo, "The undo history grows after a long editing session.", "debug_insight", "editor");
                // Distractors sharing one word with the queries below.
                ks.AddEntry(Trailing, "Strip trailing spaces before comparing two lines.", "pattern", "text");
                ks.AddEntry(TabOrder, "The tab order follows the control order in the WINDOW structure.", "pattern", "window");

                Ok("database created at the given path, not in %APPDATA%", File.Exists(db), db);

                var r = Titles(ks, "6.4.0");
                Ok("\"6.4.0\" runs and finds the release entry", r.Count == 1 && r[0] == Release, Show(r));
                r = Titles(ks, "Main.clw");
                Ok("\"Main.clw\" runs and finds the CRLF entry", r.Count == 1 && r[0] == Crlf, Show(r));
                r = Titles(ks, "PRE:Field");
                Ok("\"PRE:Field\" runs and finds the prefix entry", r.Count == 1 && r[0] == Prefix, Show(r));
                r = Titles(ks, "replace_range");
                Ok("\"replace_range\" runs and finds the editor entry", r.Count == 1 && r[0] == Editor, Show(r));

                r = Titles(ks, "tab strip");
                Ok("all words first: \"tab strip\" returns only the entry with both, not the ones sharing one word",
                    r.Count == 1 && r[0] == Release, Show(r));
                r = Titles(ks, "21 min after 6.4.0 tab strip");
                Ok("no entry has all words: falls back to any word, best match first",
                    r.Count >= 3 && r[0] == Release && r.Contains(Trailing) && r.Contains(TabOrder), Show(r));
                r = Titles(ks, "undo nosuchword");
                Ok("a query with one unknown word still finds the entry matching the other", r.Count == 1 && r[0] == Undo, Show(r));
                r = Titles(ks, "nosuchword otherword");
                Ok("no word matches anything: nothing, without an exception", r.Count == 0, Show(r));

                foreach (var q in new[] { "\"unbalanced", "a AND", "NOT", "OR", "tab*", "(tab", "title:tab", "-tab", "^tab",
                                          "+", "-", "\"\"", "a\"b", "NEAR(tab strip)", "{title}: tab", "tab.", ".", ":",
                                          "tab\0strip", "\0" })
                {
                    r = Titles(ks, q);
                    Ok("runs without an exception: " + q.Replace("\0", "\\0"), !Threw(r), Show(r));
                }
                r = Titles(ks, "-tab");
                Ok("\"-tab\" (failed with 'no such column: tab') searches for tab", r.Contains(Release) && r.Contains(TabOrder), Show(r));
                r = Titles(ks, "tab\0strip");
                Ok("\"tab<NUL>strip\" searches for tab and strip", r.Count == 1 && r[0] == Release, Show(r));

                r = Titles(ks, "  ");
                Ok("an empty query still lists the recent entries", r.Count == 7, Show(r));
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
