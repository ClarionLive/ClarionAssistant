using System;
using System.Collections.Generic;
using ClarionAssistant.Services;

// A misnamed tool argument is refused with the right names instead of running the handler with the required
// argument empty. Before: read_file called with file_path instead of path came back as the path policy's
// "the path is empty ... cannot be overridden", which sends an agent to its own Read tool instead of back to
// read_file with the right name.
//
//   * McpJsonRpc.MisnamedArgumentRefusal: refuses only when a required argument is missing AND an argument the
//     schema does not declare is present; a missing required argument alone, or an extra argument alone, still
//     runs (clients do not enforce "required", and BuildSchema marks every key without '?' required).
//   * The text says what the call lacked and carried, never that a name is "required": schemas without an explicit
//     required list over-mark alternatives and defaulted keys.
//   * The REAL McpDispatcher.cs answers such a call with isError true and does not run the tool (worker-thread,
//     UI-thread and forwarded calls alike); a correct call, and a call of a tool without a schema, run as before.
//   * The real registry still declares read_file's schema the way this test mirrors it (source scan).
// Run:  tests\Run-Tests.ps1   (arg 0 = the ClarionAssistant project dir)
static class MisnamedArgumentTest
{
    static int pass = 0, fail = 0;
    static void Ok(string name, bool cond, string detail)
    {
        if (cond) { pass++; Console.WriteLine("  [ok]   " + name); }
        else { fail++; Console.WriteLine("  [FAIL] " + name + (detail != null ? "  -> " + detail : "")); }
    }

    static Dictionary<string, object> Args(params string[] kv)
    {
        var d = new Dictionary<string, object>();
        for (int i = 0; i + 1 < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    static string Call(McpDispatcher d, string tool, string argumentsJson)
    {
        return d.ProcessJsonRpc(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + argumentsJson + "}}",
            null);
    }

    static bool IsError(string response) { return response != null && response.Contains("\"isError\":true"); }

    static int Executed(string name) { int v; return McpToolRegistry.Executions.TryGetValue(name, out v) ? v : 0; }

    static int Main(string[] args)
    {
        // read_file's schema as McpToolRegistry builds it: path required, the line range optional.
        var readFile = McpJsonRpc.BuildSchema(new Dictionary<string, string>
        {
            { "path", "Absolute path to the file" },
            { "start_line", "First line" },
            { "end_line", "Last line" }
        }, new[] { "path" });

        // ---- the pure check ----
        string r = McpJsonRpc.MisnamedArgumentRefusal("read_file", readFile,
            Args("file_path", @"C:\MyApp\Main.clw", "start_line", "10", "end_line", "20"));
        Ok("file_path instead of path is refused, naming both",
            r != null && r.StartsWith("Error: read_file does not take the argument 'file_path', and was called without 'path'."), r);
        Ok("  ...saying nothing was run", r != null && r.Contains("Nothing was run."), r);
        Ok("  ...one missing + one unknown: says which to use instead", r != null && r.Contains("Use 'path' instead of 'file_path'."), r);
        Ok("  ...listing the names it takes", r != null && r.EndsWith("The arguments read_file takes: 'path', 'start_line', 'end_line'."), r);
        Ok("  ...and is not a path policy refusal", r != null && !r.Contains("path policy"), r);
        Ok("  ...and never claims a name is required (schemas over-mark it)", r != null && !r.Contains("required"), r);

        Ok("the right names run", McpJsonRpc.MisnamedArgumentRefusal("read_file", readFile,
            Args("path", @"C:\MyApp\Main.clw", "start_line", "10")) == null, null);
        Ok("a missing required argument ALONE still runs (handler decides, as before)",
            McpJsonRpc.MisnamedArgumentRefusal("read_file", readFile, Args("start_line", "1")) == null, null);
        Ok("no arguments at all still run", McpJsonRpc.MisnamedArgumentRefusal("read_file", readFile, null) == null, null);
        Ok("an extra argument ALONE still runs (ignored, as before)",
            McpJsonRpc.MisnamedArgumentRefusal("read_file", readFile, Args("path", "x", "encoding", "utf8")) == null, null);
        Ok("a tool without a schema runs", McpJsonRpc.MisnamedArgumentRefusal("x", null, Args("anything", "1")) == null, null);
        Ok("a schema without required keys runs", McpJsonRpc.MisnamedArgumentRefusal("x",
            McpJsonRpc.BuildSchema(new Dictionary<string, string> { { "a?", "" } }), Args("b", "1")) == null, null);

        var nullValue = new Dictionary<string, object> { { "path", null }, { "file", "x" } };
        Ok("a required argument sent as null counts as missing",
            McpJsonRpc.MisnamedArgumentRefusal("read_file", readFile, nullValue) != null, null);

        // BuildSchema without an explicit required array: every key without '?' is required.
        var implicitReq = McpJsonRpc.BuildSchema(new Dictionary<string, string> { { "path", "" }, { "content", "" } });
        string w = McpJsonRpc.MisnamedArgumentRefusal("write_file", implicitReq, Args("file_path", "x", "content", "y"));
        Ok("implicitly required key missing + unknown key: refused", w != null
            && w.Contains("does not take the argument 'file_path', and was called without 'path'."), w);
        string w2 = McpJsonRpc.MisnamedArgumentRefusal("write_file", implicitReq, Args("file_path", "x", "text", "y"));
        Ok("two missing, two unknown: plural wording, no single 'instead' hint", w2 != null
            && w2.Contains("does not take the arguments 'file_path', 'text', and was called without 'path', 'content'.")
            && !w2.Contains("instead of"), w2);

        // Alternatives over-marked required (a build tool taking app_path OR project_path): the text lists what the
        // call lacked, and pushes no "required" claim.
        var alternatives = McpJsonRpc.BuildSchema(new Dictionary<string, string>
            { { "app_path", "" }, { "project_path", "" }, { "timeout", "" } });
        string a = McpJsonRpc.MisnamedArgumentRefusal("build_tool", alternatives, Args("timeout_ms", "300000"));
        Ok("alternatives: refused for the unknown name, without calling them required", a != null
            && a.Contains("does not take the argument 'timeout_ms'") && !a.Contains("required") && !a.Contains("instead of"), a);

        // ---- the real dispatcher ----
        var reg = new McpToolRegistry();
        reg.AddWorker("read_file", 0);
        reg.SetSchema("read_file", readFile);
        reg.AddWorker("no_schema_tool", 0);
        var d = new McpDispatcher(reg, new ThreadUiDispatcher(), null, "test", "1");

        int before = Executed("read_file");
        string bad = Call(d, "read_file", "{\"file_path\":\"C:\\\\MyApp\\\\Main.clw\",\"start_line\":\"10\"}");
        Ok("dispatcher: misnamed call answered with isError true", IsError(bad), bad);
        // JavaScriptSerializer writes ' as \u0027.
        string badText = bad != null ? bad.Replace("\\u0027", "'") : null;
        Ok("dispatcher: ...carrying the refusal text", badText != null && badText.Contains("Use 'path' instead of 'file_path'."), bad);
        Ok("dispatcher: ...and the tool did not run", Executed("read_file") == before, before + " -> " + Executed("read_file"));

        string good = Call(d, "read_file", "{\"path\":\"C:\\\\MyApp\\\\Main.clw\"}");
        Ok("dispatcher: the right name runs the tool", good != null && good.Contains("done:read_file") && !IsError(good), good);

        string loose = Call(d, "read_file", "{}");
        Ok("dispatcher: no arguments still reach the tool (its own answer, as before)", loose != null && loose.Contains("done:read_file"), loose);

        string noSchema = Call(d, "no_schema_tool", "{\"whatever\":\"1\"}");
        Ok("dispatcher: a tool without a schema runs", noSchema != null && noSchema.Contains("done:no_schema_tool"), noSchema);

        // A UI-thread tool: refused before it is posted to the UI thread, so it never runs.
        reg.Add("ui_read", 0, 0);
        reg.SetSchema("ui_read", readFile);
        int uiBefore = Executed("ui_read");
        string uiBad = Call(d, "ui_read", "{\"file_path\":\"x\"}");
        Ok("dispatcher: a misnamed call of a UI-thread tool is refused and not run",
            IsError(uiBad) && Executed("ui_read") == uiBefore, uiBad);
        string uiGood = Call(d, "ui_read", "{\"path\":\"x\"}");
        Ok("dispatcher: ...the right name runs it on the UI thread", uiGood != null && uiGood.Contains("done:ui_read"), uiGood);

        // A forwarded call (params._meta expected solution, as the standalone server sends to the IDE): refused before
        // ForwardedCallFilter is even asked; a correct forwarded call goes through the filter as before.
        int filterCalls = 0;
        McpDispatcher.ForwardedCallFilter = (t, a2) => { filterCalls++; return null; };
        string meta = ",\"_meta\":{\"clarionAssistant/expectedSolution\":\"C:\\\\Work\\\\A.sln\"}";
        int fwdBefore = Executed("read_file");
        string fwdBad = d.ProcessJsonRpc("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_file\","
            + "\"arguments\":{\"file_path\":\"x\"}" + meta + "}}", null);
        Ok("dispatcher: a misnamed FORWARDED call is refused before the forwarded-call filter, and not run",
            IsError(fwdBad) && filterCalls == 0 && Executed("read_file") == fwdBefore, filterCalls + " filter call(s); " + fwdBad);
        string fwdGood = d.ProcessJsonRpc("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_file\","
            + "\"arguments\":{\"path\":\"x\"}" + meta + "}}", null);
        Ok("dispatcher: ...a correct forwarded call passes the filter and runs",
            fwdGood != null && fwdGood.Contains("done:read_file") && filterCalls == 1, filterCalls + " filter call(s); " + fwdGood);
        McpDispatcher.ForwardedCallFilter = null;

        // ---- the real registry: read_file still names its file 'path', required (this test's schema mirrors it) ----
        string projectDir = args.Length > 0 ? args[0] : null;
        string regPath = projectDir != null ? System.IO.Path.Combine(projectDir, @"Services\McpToolRegistry.cs") : null;
        if (regPath == null || !System.IO.File.Exists(regPath))
            Ok("McpToolRegistry.cs found", false, regPath ?? "(no project dir argument)");
        else
        {
            var m = System.Text.RegularExpressions.Regex.Match(System.IO.File.ReadAllText(regPath),
                "Name = \"read_file\"(.*?)Handler =", System.Text.RegularExpressions.RegexOptions.Singleline);
            Ok("real read_file schema: 'path', 'start_line', 'end_line', required = { \"path\" }",
                m.Success && m.Groups[1].Value.Contains("{ \"path\",") && m.Groups[1].Value.Contains("{ \"start_line\",")
                && m.Groups[1].Value.Contains("{ \"end_line\",") && m.Groups[1].Value.Contains("new[] { \"path\" }"),
                m.Success ? m.Groups[1].Value : "read_file not found");
        }

        Console.WriteLine();
        Console.WriteLine("  " + pass + " passed, " + fail + " failed");
        return fail == 0 ? 0 : 1;
    }
}
