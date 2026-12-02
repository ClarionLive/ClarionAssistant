using System;
using System.Collections.Generic;
using System.Threading;

namespace ClarionAssistant.Services
{
    /// <summary>
    /// b8f9431c: a tool result that IS a complete MCP tools/call result ({content: [...], isError}), passed through by
    /// <see cref="McpDispatcher"/> as it is. The standalone server's forwarded IDE tools return one, so the IDE's answer
    /// reaches the client verbatim, isError included; and so do their own refusals (no IDE, an older add-in), which must
    /// read as errors.
    /// </summary>
    public sealed class McpRawToolResult
    {
        public Dictionary<string, object> Result;

        public bool IsError
        {
            get
            {
                object e;
                return Result != null && Result.TryGetValue("isError", out e) && e is bool && (bool)e;
            }
        }

        /// <summary>The text of the first text block, or null.</summary>
        public string FirstText
        {
            get
            {
                object c;
                var list = Result != null && Result.TryGetValue("content", out c) ? c as System.Collections.IList : null;
                var first = list != null && list.Count > 0 ? list[0] as Dictionary<string, object> : null;
                object t;
                return first != null && first.TryGetValue("text", out t) ? t as string : null;
            }
        }

        /// <summary>An error result of one text block (isError true).</summary>
        public static McpRawToolResult Error(string text)
        {
            return new McpRawToolResult { Result = (Dictionary<string, object>)McpJsonRpc.BuildToolResult(text, true) };
        }
    }

    /// <summary>
    /// Transport-agnostic MCP/JSON-RPC dispatch (ticket d051fbd1).
    ///
    /// Lifted verbatim out of McpServer so the stdio server can reuse it rather than grow a
    /// second copy. McpServer.cs imports System.Windows.Forms and HttpListener, so it cannot be
    /// linked into the standalone build; without this split the only way to serve MCP over stdio
    /// would have been to duplicate initialize/tools/list/tools/call, and two copies of a wire
    /// protocol drift silently — one transport gains a fix and the other quietly does not.
    ///
    /// What stays in McpServer: HTTP, SSE, bearer auth, Host/Origin validation, port scanning,
    /// session tracking. All of that exists because it is a network listener inside a long-lived
    /// IDE. None of it means anything to a client-launched stdio process.
    /// </summary>
    public class McpDispatcher
    {
        // Max time a UI-thread MCP tool may run before the request is abandoned with a timeout
        // error, so a busy/wedged UI thread can't hold a worker (and leak the connection as
        // CLOSE_WAIT) indefinitely. No longer one constant (PR #198): see McpUiTimeoutPolicy and
        // ResolveUiToolTimeoutSeconds - default 30s, never below a tool's declared McpTool.UiTimeoutSeconds
        // and overridable per install (5-600s) by the "Mcp.UiToolTimeoutSeconds" setting.

        // Minimum interval between notifications/progress frames. The indexer emits at file
        // boundaries (up to ~30/s during parsing) — relaying every one would flood the client
        // for zero information gain.
        private const int ProgressThrottleMs = 1000;

        // ---- b8f9431c review M2 / M3: process-wide, shared by EVERY McpServer of the IDE (the chat pane's on 19372
        // and IdeCallbackHost's), because they marshal onto the same UI thread. ----

        /// <summary>
        /// params._meta key a forwarded call carries: the solution the plugin's server matched this IDE to
        /// (IdeToolForwarder). Its presence also marks the call as FORWARDED (from a client outside the IDE).
        /// </summary>
        public const string ExpectedSolutionMetaKey = "clarionAssistant/expectedSolution";

        /// <summary>
        /// M2: (expected solution) -> null when this IDE still has it open, else the complete refusal text. Set by the
        /// addin (IdeCallbackHost); null = no check (the standalone, the test harnesses). Called ON THE UI THREAD, just
        /// before the handler runs, for a call that carries <see cref="ExpectedSolutionMetaKey"/> - never for a CA tab's
        /// own calls, which carry none.
        /// </summary>
        public static Func<string, string> ExpectedSolutionGuard;

        /// <summary>A forwarded call (one that carries <see cref="ExpectedSolutionMetaKey"/>) passed its checks and is
        /// about to run: (tool name). The addin logs the write tools and shows a status-bar note. Never throws out.</summary>
        public static Action<string> ForwardedCallObserver;

        /// <summary>M1: (tool, arguments) -> the refusal for a FORWARDED call of a tool or command not served to clients
        /// outside the IDE, or null. Set by the addin (McpToolRegistry.ForwardedRefusal); checked before anything runs.</summary>
        public static Func<string, Dictionary<string, object>, string> ForwardedCallFilter;

        /// <summary>
        /// M3: tools that never take <see cref="UiGate"/> - the standalone server's CALL-BACKS (McpToolRegistry.
        /// IdeCallbackTools; IdeProxy.SourceScan.ps1 pins the two lists equal). The standalone may make one while an
        /// IDE tool it is serving waits on it; gating them could deadlock that tool until its timeout.
        /// </summary>
        public static readonly HashSet<string> UiGateExemptTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "get_live_text", "editor_tab_sync" };

        /// <summary>M3: how long a UI-thread call waits for another one to finish before it is refused as busy.
        /// Settable for the harness. Kept well under IdeToolForwarder.MarginSeconds, so the refusal reaches a
        /// forwarded caller before it stops waiting.</summary>
        public static int UiGateWaitSeconds = 10;

        /// <summary>TEST SEAM ONLY (tests\McpDispatcher.UiTimeout.Test.cs): its PR #198 timeout cases run several "UI
        /// threads" at once on purpose, which the real single UI thread never does. Never set in production.</summary>
        internal static bool UiGateBypassForTest;

        /// <summary>M3: ONE UI-thread tool call at a time across every dispatcher in the process. Taken on the WORKER
        /// thread before the call is posted, so a call can no longer be pumped into another one's DoEvents loop.</summary>
        private static readonly SemaphoreSlim UiGate = new SemaphoreSlim(1, 1);
        private static readonly object UiGateInfoLock = new object();
        private static string _uiGateTool;            // the tool holding the gate (for the busy message)
        private static McpDispatcher _uiGateOwner;    // its dispatcher

        private readonly McpToolRegistry _toolRegistry;
        private readonly IUiDispatcher _ui;
        private readonly Action<string, string> _onToolCall;
        private readonly string _serverName;
        private readonly string _serverVersion;

        /// <summary>
        /// Reads the raw "Mcp.UiToolTimeoutSeconds" setting, or null when unset. Optional: the addin
        /// points it at its SettingsService; a host that never marshals onto a UI thread (the
        /// standalone server) has no use for it and leaves it null, which means the 30s default.
        /// Read per call from the in-memory settings snapshot, so a hand edit of settings.txt takes
        /// effect on the next IDE start.
        /// </summary>
        public Func<string> UiTimeoutSettingReader { get; set; }

        /// <summary>
        /// </summary>
        /// <param name="toolRegistry">Required. The shared tool set.</param>
        /// <param name="ui">
        /// The host's UI thread, or null when there isn't one. See ExecuteWithUiPolicy for what
        /// null actually changes — it is not merely "skip the marshalling".
        /// </param>
        /// <param name="onToolCall">
        /// Optional observation sink (name, result-summary) for the addin's activity log. The
        /// stdio server passes null: it has no UI to report into, and writing to stdout would
        /// corrupt the protocol stream.
        /// </param>
        /// <param name="serverName">
        /// Reported in initialize. DELIBERATELY DIFFERENT per host ("clarion-assistant" vs
        /// "clarion-mcp-server") — the two advertise different tool counts, so a client that
        /// cannot tell them apart cannot explain to a user why a tool it saw yesterday is gone.
        /// </param>
        /// <summary>
        /// Optional: the MCP initialize result's "instructions" - text the client gives the MODEL, the one channel a
        /// host can rely on being read (e1df6c2e pipeline run 3: the standalone server's downgrade warning). Null/empty
        /// = no instructions, as before.
        /// </summary>
        public Func<string> InstructionsProvider { get; set; }

        public McpDispatcher(
            McpToolRegistry toolRegistry,
            IUiDispatcher ui,
            Action<string, string> onToolCall,
            string serverName,
            string serverVersion)
        {
            if (toolRegistry == null) throw new ArgumentNullException("toolRegistry");
            _toolRegistry = toolRegistry;
            _ui = ui;
            _onToolCall = onToolCall;
            _serverName = serverName ?? "clarion-assistant";
            _serverVersion = serverVersion ?? "1.0.0";
        }

        /// <summary>
        /// Process a JSON-RPC message. sendNotification, when non-null, is a transport sink for
        /// server→client notifications emitted DURING a tools/call (progress streaming, ticket
        /// 0d788f8b): the legacy SSE transport passes its session stream, the Streamable HTTP
        /// transport an SSE response writer. Null = the transport can't carry mid-call
        /// notifications; tools run buffered as before.
        /// </summary>
        public string ProcessJsonRpc(string body, Action<string> sendNotification)
        {
            JsonRpcRequest request;
            try
            {
                request = McpJsonRpc.ParseRequest(body);
            }
            catch (Exception ex)
            {
                return McpJsonRpc.SerializeError(null, -32700, "Parse error: " + ex.Message);
            }

            if (string.IsNullOrEmpty(request.Method))
            {
                return McpJsonRpc.SerializeError(request.Id, -32600, "Invalid request: missing method");
            }

            try
            {
                switch (request.Method)
                {
                    case "initialize":
                        string instructions = null;
                        try { instructions = InstructionsProvider != null ? InstructionsProvider() : null; } catch { }
                        var initResult = McpJsonRpc.BuildInitializeResult(_serverName, _serverVersion, instructions);
                        return McpJsonRpc.SerializeResponse(request.Id, initResult);

                    case "notifications/initialized":
                        return McpJsonRpc.SerializeResponse(request.Id, new Dictionary<string, object>());

                    case "ping":
                        return McpJsonRpc.SerializeResponse(request.Id, new Dictionary<string, object>());

                    case "tools/list":
                        var tools = _toolRegistry.GetToolDefinitions();
                        var listResult = new Dictionary<string, object> { { "tools", tools } };
                        return McpJsonRpc.SerializeResponse(request.Id, listResult);

                    case "tools/call":
                        return HandleToolCall(request, sendNotification);

                    default:
                        return McpJsonRpc.SerializeError(request.Id, -32601,
                            "Method not found: " + request.Method);
                }
            }
            catch (Exception ex)
            {
                return McpJsonRpc.SerializeError(request.Id, -32603,
                    "Internal error: " + ex.Message);
            }
        }

        /// <summary>
        /// Would this request be answered as a progress stream? A transport asks BEFORE
        /// dispatching, because it may have to commit to a streaming response shape first — the
        /// Streamable HTTP path has to switch the response to text/event-stream and chunked
        /// before any handler runs.
        ///
        /// It lives here, rather than in the transport, so the rules for what counts as a valid
        /// progressToken exist ONCE. A transport-side copy could accept a token this class
        /// rejects, and then stream a response nothing ever populates.
        /// </summary>
        public bool WouldStream(JsonRpcRequest request)
        {
            if (request == null || request.Method != "tools/call") return false;
            string toolName = McpJsonRpc.GetString(request.Params, "name");
            if (string.IsNullOrEmpty(toolName)) return false;
            return ExtractProgressToken(request.Params) != null
                && _toolRegistry.SupportsStreaming(toolName);
        }

        /// <summary>
        /// Extract the MCP progress token (params._meta.progressToken) from a tools/call request.
        /// Null when the client didn't ask for progress. The spec allows only string or number
        /// tokens; anything else (or an oversized string) is treated as absent rather than echoed
        /// into every progress frame — the token is reflected back once per notification, so it
        /// must stay a cheap scalar (Codex security finding, run 1).
        /// </summary>
        private static object ExtractProgressToken(Dictionary<string, object> parms)
        {
            if (parms == null) return null;
            object metaObj;
            if (!parms.TryGetValue("_meta", out metaObj)) return null;
            var meta = metaObj as Dictionary<string, object>;
            if (meta == null) return null;
            object token;
            meta.TryGetValue("progressToken", out token);

            string s = token as string;
            if (s != null) return s.Length <= 256 ? token : null;
            // JavaScriptSerializer materializes JSON numbers as int, long, decimal or double.
            if (token is int || token is long || token is decimal || token is double) return token;
            return null;
        }

        private string HandleToolCall(JsonRpcRequest request, Action<string> sendNotification)
        {
            var parms = request.Params;
            string toolName = McpJsonRpc.GetString(parms, "name");
            var arguments = parms != null && parms.ContainsKey("arguments")
                ? parms["arguments"] as Dictionary<string, object>
                : new Dictionary<string, object>();

            if (string.IsNullOrEmpty(toolName))
            {
                return McpJsonRpc.SerializeError(request.Id, -32602,
                    "Missing tool name in tools/call");
            }

            // A call that lacks a required argument and carries one the tool does not take is refused with the names
            // it takes (read_file called with file_path instead of path), instead of running the handler with that
            // argument empty; see McpJsonRpc.MisnamedArgumentRefusal. Before the forwarded-call checks, so the
            // standalone server answers it without a round trip to the IDE.
            string misnamed = McpJsonRpc.MisnamedArgumentRefusal(toolName, _toolRegistry.GetInputSchema(toolName), arguments);
            if (misnamed != null)
            {
                RaiseToolCall(toolName, "REFUSED (misnamed argument)");
                return McpJsonRpc.SerializeResponse(request.Id, McpJsonRpc.BuildToolResult(misnamed, true));
            }

            object progressToken = sendNotification != null ? ExtractProgressToken(parms) : null;
            bool streaming = progressToken != null && _toolRegistry.SupportsStreaming(toolName);
            string expectedSolution = ExtractExpectedSolution(parms);
            if (expectedSolution != null)
            {
                string filtered = null;
                var filter = ForwardedCallFilter;
                try { filtered = filter != null ? filter(toolName, arguments) : null; }
                catch (Exception ex) { filtered = "Error: " + toolName + " could not be checked (" + ex.Message + "); nothing was run."; }
                if (filtered != null)
                {
                    RaiseToolCall(toolName, "REFUSED (not served outside the IDE)");
                    return McpJsonRpc.SerializeResponse(request.Id, McpJsonRpc.BuildToolResult(filtered, true));
                }
            }

            object result;
            try
            {
                if (streaming)
                {
                    // A forwarded call never streams (the forwarder sends no progressToken); checked all the same.
                    string refusal = expectedSolution != null ? CheckExpectedSolutionMarshalled(toolName, expectedSolution) : null;
                    if (refusal != null)
                    {
                        RaiseToolCall(toolName, "REFUSED (solution changed)");
                        return McpJsonRpc.SerializeResponse(request.Id, McpJsonRpc.BuildToolResult(refusal, true));
                    }
                    if (expectedSolution != null) NotifyForwarded(toolName);
                    result = _toolRegistry.ExecuteToolStreaming(
                        toolName, arguments, BuildProgressRelay(progressToken, sendNotification));
                }
                else
                {
                    string timeoutError;
                    if (!ExecuteWithUiPolicy(request, toolName, arguments, expectedSolution, out result, out timeoutError))
                        return timeoutError;
                }
            }
            catch (Exception ex)
            {
                RaiseToolCall(toolName, "ERROR: " + ex.Message);
                var errorResult = McpJsonRpc.BuildToolResult(
                    "Error executing tool '" + toolName + "': " + ex.Message, true);
                return McpJsonRpc.SerializeResponse(request.Id, errorResult);
            }

            // b8f9431c: a tool the standalone forwarded to the IDE returns the IDE's MCP result itself (content AND
            // isError), which goes out as it came instead of being wrapped as one text block with isError false.
            var raw = result as McpRawToolResult;
            if (raw != null && raw.Result != null)
            {
                RaiseToolCall(toolName, raw.IsError ? "ERROR (from the IDE)" : "(from the IDE)");
                return McpJsonRpc.SerializeResponse(request.Id, raw.Result);
            }

            string resultText = result is string
                ? (string)result
                : McpJsonRpc.Serialize(result);

            RaiseToolCall(toolName, resultText.Length > 100
                ? resultText.Substring(0, 100) + "..."
                : resultText);

            var toolResult = McpJsonRpc.BuildToolResult(resultText);
            return McpJsonRpc.SerializeResponse(request.Id, toolResult);
        }

        /// <summary>
        /// Run a tool under the host's threading policy. Returns false, and sets
        /// <paramref name="timeoutResponse"/> to a complete JSON-RPC response, when a UI-thread
        /// tool timed out.
        ///
        /// THE STANDALONE CASE IS NOT "NO UI THREAD, SO SKIP THE MARSHALLING" — it is that the
        /// marshalling was never about the tool. THREE tools flagged RequiresUiThread survive the
        /// IdeOnly gate and DO register standalone: execute_command, get_solution_info and
        /// index_solution. Measured, not assumed. They are flagged because in the addin they read
        /// _workspace, which there IS the WinForms chat control and so is thread-affine. In a
        /// standalone host IWorkspaceContext is a plain object with no affinity, so running them
        /// inline on the calling thread is correct — not a degraded fallback.
        ///
        /// Those three are also, awkwardly, among the tools this whole ticket exists to deliver:
        /// index_solution is what builds the CodeGraph a non-IDE client would query. Had this
        /// path thrown or refused instead, the standalone server would have registered them and
        /// then failed every call.
        /// </summary>
        private bool ExecuteWithUiPolicy(
            JsonRpcRequest request,
            string toolName,
            Dictionary<string, object> arguments,
            string expectedSolution,
            out object result,
            out string timeoutResponse)
        {
            result = null;
            timeoutResponse = null;

            bool marshal = _toolRegistry.RequiresUiThread(toolName) && _ui != null && _ui.HasUiThread;
            if (!marshal)
            {
                // M2: a worker-thread tool (open_file, the EditorRouter writes, build_app, ...) is checked on the UI
                // thread too, right before its handler runs here.
                if (expectedSolution != null)
                {
                    string refusal = CheckExpectedSolutionMarshalled(toolName, expectedSolution);
                    if (refusal != null)
                    {
                        RaiseToolCall(toolName, "REFUSED (solution changed)");
                        timeoutResponse = McpJsonRpc.SerializeResponse(request.Id, McpJsonRpc.BuildToolResult(refusal, true));
                        return false;
                    }
                    NotifyForwarded(toolName);
                }
                result = _toolRegistry.ExecuteTool(toolName, arguments);
                return true;
            }

            object uiResult = null;
            Exception uiException = null;
            string uiRefusal = null;
            int timeoutSeconds = ResolveUiToolTimeoutSeconds(toolName);

            // M3 (b8f9431c review): ONE UI-thread call at a time across every server of this IDE. The gate is taken
            // HERE, on the worker, before anything is posted: a second client's call (or a second parallel call of the
            // same client) waits on this thread until the running one is done, instead of being pumped into its
            // DoEvents loop and running in the middle of it. Not acquired within UiGateWaitSeconds = refused as busy,
            // never run. The standalone's call-backs are exempt (UiGateExemptTools).
            bool gated = !UiGateBypassForTest && !UiGateExemptTools.Contains(toolName);
            if (gated && !UiGate.Wait(TimeSpan.FromSeconds(Math.Max(0, UiGateWaitSeconds))))
            {
                string holder; McpDispatcher owner;
                lock (UiGateInfoLock) { holder = _uiGateTool; owner = _uiGateOwner; }
                RaiseToolCall(toolName, "REFUSED (UI busy with " + (holder ?? "another call") + ")");
                timeoutResponse = McpJsonRpc.SerializeResponse(request.Id, McpJsonRpc.BuildToolResult(
                    BusyMessage(toolName, holder, owner == this), true));
                return false;
            }
            if (gated) lock (UiGateInfoLock) { _uiGateTool = toolName; _uiGateOwner = this; }
            int released = 0;
            Action release = () =>
            {
                if (!gated || Interlocked.Exchange(ref released, 1) != 0) return;
                lock (UiGateInfoLock) { _uiGateTool = null; _uiGateOwner = null; }
                UiGate.Release();
            };

            // Marshal onto the UI thread WITHOUT blocking the worker forever. A synchronous
            // Control.Invoke here deadlocks (and leaks the connection as CLOSE_WAIT) whenever the
            // UI thread is busy/wedged.
            // The call's lifecycle token (PR #198 review): on timeout we ABANDON it, and a tool that
            // mutates the IDE checks it at its commit point (McpCallContext.TryCommit) so it cannot
            // save after the caller was told the call failed. A call the UI thread never picked up
            // does not run at all.
            var token = new McpCallToken();
            using (var done = new ManualResetEventSlim(false))
            {
                _ui.BeginInvokeOnUi(() =>
                {
                    bool started = false;
                    try
                    {
                        if (!token.TryStart()) return;   // abandoned before the UI thread got to it (the worker releases)
                        started = true;
                        // M2: on the UI thread, immediately before the handler - nothing can switch the solution between.
                        if (expectedSolution != null)
                        {
                            uiRefusal = CheckExpectedSolution(expectedSolution);
                            if (uiRefusal != null) return;
                            NotifyForwarded(toolName);
                        }
                        var outer = McpCallContext.Current;   // an exempt call-back pumped re-entrantly still nests
                        McpCallContext.Current = token;
                        try { uiResult = _toolRegistry.ExecuteTool(toolName, arguments); }
                        finally { McpCallContext.Current = outer; }
                    }
                    catch (Exception ex) { uiException = ex; }
                    finally
                    {
                        if (started) { token.Complete(); release(); }
                        try { done.Set(); } catch { }
                    }
                });

                // Give the UI thread a bounded window to run the tool. On timeout we abandon the call
                // and return an error instead of holding the worker + connection open.
                if (!done.Wait(TimeSpan.FromSeconds(timeoutSeconds)))
                {
                    int found = token.Abandon();
                    if (found == McpCallToken.NotStarted) release();   // it will never run: free the gate now
                    // Running/Committed: the UI thread is still inside it and releases the gate when it returns,
                    // so nothing else is run in the middle of an abandoned call.
                    if (found == McpCallToken.Completed)
                    {
                        // Finished in the same instant we gave up: its result is real, use it.
                        done.Wait(TimeSpan.FromSeconds(5));
                    }
                    else
                    {
                        RaiseToolCall(toolName, "TIMEOUT (UI thread busy)");
                        timeoutResponse = McpJsonRpc.SerializeResponse(request.Id, McpJsonRpc.BuildToolResult(
                            BuildTimeoutMessage(toolName, timeoutSeconds, found), true));
                        return false;
                    }
                }
            }

            if (uiRefusal != null)
            {
                RaiseToolCall(toolName, "REFUSED (solution changed)");
                timeoutResponse = McpJsonRpc.SerializeResponse(request.Id, McpJsonRpc.BuildToolResult(uiRefusal, true));
                return false;
            }
            if (uiException != null) throw uiException;
            result = uiResult;
            return true;
        }

        /// <summary>M3: the refusal for a call that could not get the UI thread. Says nothing ran.</summary>
        public static string BusyMessage(string toolName, string holder, bool sameClient)
        {
            string what = holder == null ? "another call"
                : sameClient ? holder + " (an earlier call of this client)" : "another client's " + holder;
            return "Error: Clarion is busy with " + what + "; " + toolName + " was not run, try again"
                + (holder != null ? " when " + holder + " has finished." : ".");
        }

        /// <summary>params._meta[ExpectedSolutionMetaKey] as a non-empty string, or null.</summary>
        internal static string ExtractExpectedSolution(Dictionary<string, object> parms)
        {
            object metaObj;
            if (parms == null || !parms.TryGetValue("_meta", out metaObj)) return null;
            var meta = metaObj as Dictionary<string, object>;
            object v;
            if (meta == null || !meta.TryGetValue(ExpectedSolutionMetaKey, out v)) return null;
            var s = v as string;
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        /// <summary>M2, on the calling thread (the UI thread for a marshalled call). A guard that throws refuses.</summary>
        private static string CheckExpectedSolution(string expected)
        {
            var guard = ExpectedSolutionGuard;
            if (guard == null) return null;
            try { return guard(expected); }
            catch (Exception ex) { return "Error: this Clarion could not check which solution it has open (" + ex.Message + "); nothing was run."; }
        }

        /// <summary>M2 for a call that runs OFF the UI thread: the check itself is marshalled (bounded) when there is one.</summary>
        private string CheckExpectedSolutionMarshalled(string toolName, string expected)
        {
            if (ExpectedSolutionGuard == null) return null;
            if (_ui == null || !_ui.HasUiThread) return CheckExpectedSolution(expected);
            string refusal = null;
            using (var done = new ManualResetEventSlim(false))
            {
                _ui.BeginInvokeOnUi(() =>
                {
                    try { refusal = CheckExpectedSolution(expected); }
                    finally { try { done.Set(); } catch { } }
                });
                if (!done.Wait(TimeSpan.FromSeconds(Math.Max(1, UiGateWaitSeconds))))
                    return "Error: Clarion's UI thread did not answer the solution check for " + toolName + " within "
                        + Math.Max(1, UiGateWaitSeconds) + " s; nothing was run, try again.";
            }
            return refusal;
        }

        private static void NotifyForwarded(string toolName)
        {
            var o = ForwardedCallObserver;
            if (o == null) return;
            try { o(toolName); } catch { }
        }

        /// <summary>
        /// The timeout error, truthful about what the abandoned call may still do. <paramref name="found"/>
        /// is the state McpCallToken.Abandon saw: NotStarted = it never ran and never will; Running = it
        /// was cancelled - tool-specific, because the tools that honour the token react differently:
        /// apply_embed_edits discards its writes at its save step (after this reply, so unconfirmed), save_and_close_embeditor skips the save and leaves the
        /// edits unsaved in the open embeditor, and work other tools already did cannot be interrupted;
        /// Committed = it was already saving and may still complete.
        /// </summary>
        public static string BuildTimeoutMessage(string toolName, int timeoutSeconds, int found)
        {
            string head = "Error executing tool '" + toolName + "': the IDE did not answer within "
                + timeoutSeconds + "s. ";
            string what;
            if (found == McpCallToken.NotStarted)
                what = "The UI thread was busy and never started the call; it was cancelled and will not run. ";
            else if (found == McpCallToken.Committed)
                what = "The call was already SAVING when the wait ended, so it may still complete. ";
            else if (string.Equals(toolName, "apply_embed_edits", StringComparison.OrdinalIgnoreCase))
                what = "The call was cancelled: when the IDE reaches its save step it discards the embed edits "
                    + "instead of saving them. That rollback happens after this reply and is NOT confirmed here - "
                    + "if it fails, the embeditor stays open with unsaved agent edits (close it without saving). ";
            else if (string.Equals(toolName, "save_and_close_embeditor", StringComparison.OrdinalIgnoreCase))
                what = "The call was cancelled before saving: nothing was saved, and the edits remain UNSAVED in the "
                    + "open embeditor. ";
            else
                what = "The call was cancelled, but work it had already done in the IDE may stand (it cannot be "
                    + "interrupted part-way). ";
            return head + what
                + "Re-read with get_embeditor_source (or check the IDE) before retrying - line numbers may have "
                + "moved. If the IDE was working rather than wedged, set '" + McpUiTimeoutPolicy.SettingKey
                + "' in " + @"%APPDATA%\ClarionAssistant\settings.txt ("
                + McpUiTimeoutPolicy.MinSeconds + "-" + McpUiTimeoutPolicy.MaxSeconds
                + "s; never below a tool's own minimum) and restart the IDE.";
        }

        /// <summary>
        /// Timeout budget for ONE UI-thread tool call, in seconds - see McpUiTimeoutPolicy.Resolve.
        /// A throwing settings reader is treated as "unset": the guard must never be lost to it.
        /// </summary>
        private int ResolveUiToolTimeoutSeconds(string toolName)
        {
            string configured = null;
            var reader = UiTimeoutSettingReader;
            if (reader != null)
            {
                try { configured = reader(); } catch { configured = null; }
            }
            return McpUiTimeoutPolicy.Resolve(configured, _toolRegistry.UiTimeoutSeconds(toolName));
        }

        /// <summary>
        /// Build the throttled progress relay handed to a streaming tool.
        ///
        /// Streaming handlers run on the CALLING thread regardless of RequiresUiThread — streaming
        /// must not hold the UI thread; the handler marshals its own UI work. Notification
        /// failures are swallowed after the first: a disconnected client must not abort a long
        /// index run and leave a partial database behind.
        /// </summary>
        private static Action<double, string> BuildProgressRelay(
            object progressToken, Action<string> sendNotification)
        {
            // Throttle math uses unchecked int subtraction so the TickCount wrap (~24.9 days
            // uptime) can't permanently silence the stream.
            int lastSentTick = 0;
            bool sentAny = false;
            bool sinkBroken = false;
            double lastSentPercent = 0.0;

            return (percent, message) =>
            {
                if (sinkBroken) return;
                int now = Environment.TickCount;
                if (sentAny && unchecked(now - lastSentTick) < ProgressThrottleMs) return;
                sentAny = true;
                lastSentTick = now;
                // MCP requires progress to increase with each notification. Phases that pin their
                // percentage (finishing-tail heartbeats sit at 98) get a minimal synthetic
                // increment, capped short of 100 so only a real completion can claim it.
                if (percent <= lastSentPercent)
                    percent = Math.Min(99.9, lastSentPercent + 0.1);
                lastSentPercent = percent;
                try
                {
                    sendNotification(McpJsonRpc.Serialize(new Dictionary<string, object>
                    {
                        { "jsonrpc", "2.0" },
                        { "method", "notifications/progress" },
                        { "params", new Dictionary<string, object>
                            {
                                { "progressToken", progressToken },
                                { "progress", Math.Round(percent, 1) },
                                { "total", 100 },
                                { "message", message }
                            }
                        }
                    }));
                }
                catch
                {
                    sinkBroken = true;
                }
            };
        }

        private void RaiseToolCall(string name, string summary)
        {
            try
            {
                if (_onToolCall != null) _onToolCall(name, summary);
            }
            catch { }
        }
    }
}
