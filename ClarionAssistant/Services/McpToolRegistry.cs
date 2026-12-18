using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ClarionAssistant.Services
{
    /// <summary>
    /// Defines a single MCP tool with its metadata and handler.
    /// </summary>
    public class McpTool
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public Dictionary<string, object> InputSchema { get; set; }
        public Func<Dictionary<string, object>, object> Handler { get; set; }
        public bool RequiresUiThread { get; set; }

        /// <summary>
        /// 73bd1f03 fix (2): asked per call; true = run THIS call off the UI thread even though the tool
        /// RequiresUiThread. For a tool whose native path must stay on the UI thread (dispatcher timeout and
        /// abandon-before-save token) but whose CA Embeditor route has to wait on the page, which a UI-thread wait
        /// would deadlock. A throwing predicate = false (the native, UI-thread path).
        /// </summary>
        public Func<bool> OffUiWhen { get; set; }

        /// <summary>
        /// Minimum seconds this tool needs on the UI thread before McpDispatcher may abandon
        /// the call as timed out (resolved by McpUiTimeoutPolicy). 0 (default) = take the
        /// configured budget. Only set it where the handler's OWN internal waits already exceed
        /// that budget — the embeditor round-trips, whose single native open waits up to 45s
        /// (ModernEmbeditorLauncher, addin only) — so the timeout stays a wedged-UI guard
        /// everywhere else instead of becoming a blanket grace period.
        /// </summary>
        public int UiTimeoutSeconds { get; set; }

        /// <summary>
        /// This tool's handler drives the IDE itself, so it is registered ONLY in a host that has
        /// one. Set on 57 of the 118 tools (ticket d051fbd1; get_app_dictionary added for GitHub #210;
        /// supersede_knowledge + remove_knowledge added standalone by PR #199 -
        /// the mcp-server --selftest asserts the split stays a partition, so update this when it moves).
        ///
        /// DELIBERATELY SEPARATE FROM RequiresUiThread, which is NOT a safe proxy - measured, and
        /// it disagrees in BOTH directions. Five tools are UI-thread-bound yet touch no IDE
        /// service (execute_command, export_dctx, import_dctx, get_solution_info, index_solution);
        /// seven touch one while not being UI-bound (append_to_file, get_diff_result,
        /// get_diff_content, build_app, generate_source, search_content, get_ca_project_info).
        /// Gating on RequiresUiThread would have dropped working tools AND shipped crashing ones.
        /// </summary>
        public bool IdeOnly { get; set; }

        /// <summary>
        /// Optional long-running variant used when the MCP client supplied a
        /// progressToken (ticket 0d788f8b). Second argument is a progress callback
        /// (percent 0..100, message). ALWAYS invoked on a worker thread — even when
        /// RequiresUiThread is true — because streaming must not hold the UI thread;
        /// the handler marshals its own UI work. Null = tool does not stream.
        /// </summary>
        public Func<Dictionary<string, object>, Action<double, string>, object> StreamingHandler { get; set; }
    }

    /// <summary>
    /// Registry of MCP tools that expose Clarion IDE operations.
    /// Each tool maps to methods on EditorService and ClarionClassParser.
    /// </summary>
    public class McpToolRegistry
    {
        // MCP streaming (ticket 0d788f8b): steady-state silence budget for index_solution's
        // event relay. A healthy run is never quiet this long (per-file events every phase,
        // heartbeats in the finishing tail) — tripping this means wedged or killed.
        private const int StreamWatchdogMinutes = 10;
        // Bounded relay queue: drop-when-full keeps a stalled SSE client from growing an
        // unbounded backlog while the UI thread keeps producing progress events.
        private const int StreamEventQueueCapacity = 256;

        // UI-thread budget for the embeditor round-trips (McpTool.UiTimeoutSeconds). One
        // native open alone waits up to 45s (ModernEmbeditorLauncher.WaitForEmbedOpen) and
        // OpenAndMirror may retry it at a slower locator speed, on top of the mirror read,
        // the slot writes and the save+close handshake — so these tools' own internal budget
        // already exceeds the 30s server default and the old outer window could never let a
        // large procedure (a ~3k-line generated UpdateNalog) finish. 180s covers that with
        // headroom while still bounding a genuinely wedged UI.
        private const int EmbedRoundTripTimeoutSeconds = 180;

        private readonly Dictionary<string, McpTool> _tools = new Dictionary<string, McpTool>(StringComparer.OrdinalIgnoreCase);
        // Interfaces, not concrete types (ticket d051fbd1). This file has no IDE imports of
        // its own; depending on the seam is what lets it compile in the standalone MCP server.
        private readonly IEditorService _editorService;
        private readonly ClarionClassParser _parser;
        private readonly IAppTreeService _appTree;
        private readonly IIdeProbeService _ideProbe;
        // Was AssistantChatControl. Split in two because the control served two unrelated
        // roles: it answered "which solution am I on" AND it was the UI thread to marshal to.
        // Null in a standalone host, where the tools needing them are not registered.
        private IWorkspaceContext _workspace;
        private IUiDispatcher _ui;
        // fc420c30: the editor tools go to the CA Editor (Monaco) when one holds the active file, else the native editor.
        private EditorToolRouter _editorRouterField;
        // fc420c30 safety: a write names the file it changed; with file_path it is refused unless that file is active.
        private static EditorToolRouter.RouteOptions WriteOpts(Dictionary<string, object> args, int nativeLine = 0)
        {
            return new EditorToolRouter.RouteOptions { IsWrite = true, ExpectedPath = McpJsonRpc.GetString(args, "file_path"), NativeLine = nativeLine };
        }
        private const string WriteFilePathHelp = "Optional. Absolute path of the file you mean to change: refused (nothing changed) unless it is the active editor. Pass it after open_file. " +
            "Edits and saves are also refused when the active file is one the path policy does not let these tools write (e.g. .vscode\\tasks.json, CLAUDE.md, a file under the Clarion folders); embed code in the embeditor is not affected.";
        // GH #262: the column rules replace_range / delete_range / select_range share (EditorTextOps.ColumnIndex, both editors).
        private const string RangeColumnRules = "Columns count characters (a tab is 1). end_col is EXCLUSIVE: the character AT end_col is kept. " +
            "Omit start_col for column 1. Omit end_col to go to the end of end_line (its line break is kept). " +
            "Columns past a line's end are clamped to it.";
        private const string RangeStartColHelp = "Start column (1-based, characters; a tab is 1). Default 1.";
        private const string RangeEndColHelp = "End column, EXCLUSIVE (the character at end_col is kept). Default: end of end_line. Clamped to the line's end.";
        private EditorToolRouter EditorRouter { get { return _editorRouterField ?? (_editorRouterField = new EditorToolRouter(() => _ui, () => _editorService.GetActiveDocumentPath(), ActiveDocumentWriteRefusal)); } }
        // b8f9431c N1: the #266 WRITE gate on the ACTIVE document, for every editor write (edits, undo/redo, save) on a CA
        // tab and on a forwarded call alike. open_file needs only the read gate, so without this a file the policy refuses
        // to write (.vscode\tasks.json, .git\config, CLAUDE.md, .mcp.json, a .sln/.red, a template under the Clarion root)
        // could be opened, edited and saved through the tools. The embeditor is exempt in the router (EmbedExemption).
        private string ActiveDocumentWriteRefusal(string tool, string activePath)
        {
            string canonical;
            return McpPathGate.GatePath(tool, activePath, PathAccess.Write, _workspace, out canonical);
        }
        // 73bd1f03 fix (2): the embed tools, routed to the CA Embeditor's Monaco buffer while it holds the procedure.
        private EmbedToolRouter _embedRouterField;
        private EmbedToolRouter EmbedRouter { get { return _embedRouterField ?? (_embedRouterField = new EmbedToolRouter(() => _ui)); } }
        private LspClient _lspClient;

        /// <summary>
        /// Exposes the LspClient so AssistantChatControl can subscribe to its events
        /// (OnLspRequest for the activity strip) and poll GetCachedDiagnostics
        /// for the header diagnostics pill. May be null if LSP hasn't started yet.
        /// </summary>
        public LspClient LspClientInstance { get { return _lspClient; } }
        private IDiffService _diffService;
        private DocGraphService _docGraph;
        private ClarionTraceService _traceService;
        private KnowledgeService _knowledgeService;
        private InstanceCoordinationService _instanceCoord;

        /// <summary>
        /// Set by the addin at startup so this file never names the IDE-coupled AppTreeService.
        /// Left null by a standalone host, where the app-tree and embeditor tools are not
        /// registered at all - a factory returning a stub would be worse, because the server
        /// would then advertise embeditor tools it cannot possibly perform.
        /// </summary>
        public static Func<IAppTreeService> AppTreeFactory;

        /// <summary>
        /// Same pattern as AppTreeFactory: supplied by the addin, left null by a standalone
        /// host. Backs the IDE introspection and native-probe tools, which have nothing to
        /// reflect over in a process with no IDE in it.
        /// </summary>
        public static Func<IIdeProbeService> IdeProbeFactory;

        /// <summary>
        /// Host-supplied diagnostic sink. The addin points this at MonacoSpikeLog.Write so the
        /// line still lands in monaco-spike.log, which is a channel that gets read; a standalone
        /// host can point it at stderr or leave it null. Routed through a hook rather than swapped
        /// for Debug.WriteLine, because that would have silently moved an existing diagnostic to a
        /// place nobody looks (MonacoSpikeLog lives in MonacoClarionSourceEditor.cs, which is
        /// IDE-coupled and cannot be linked into the standalone build).
        /// </summary>
        public static Action<string> DiagnosticLog;

        /// <summary>
        /// Supplied by the addin (left null by a standalone host, which registers no embed or editor tools):
        /// true while the CA Embeditor (Monaco overlay or live tab) holds the native embeditor open. Read on
        /// the UI thread, by <see cref="ExecuteTool"/>, for the tools <see cref="EmbedOverlayGuard"/> covers.
        /// </summary>
        public static Func<bool> CaEmbeditorLiveProbe;

        /// <summary>
        /// Supplied by the addin: true when the ACTIVE editor's text area is the native embed document hidden
        /// under the CA Embeditor overlay, i.e. where the editor tools would land. See
        /// <see cref="EmbedOverlayGuard"/>. Both probes must be callable from ANY thread: a tool flagged
        /// RequiresUiThread=false reaches ExecuteTool off the UI thread, so the addin's implementation does
        /// its own bounded UI marshal, and a timeout throws (refused, fail closed).
        /// </summary>
        public static Func<bool> ActiveEditorCoveredProbe;

        /// <summary>
        /// 73bd1f03 fix (2), supplied by the addin: the CA Embeditor's page is ready, so the embed and editor tools are
        /// ROUTED to its Monaco buffer instead of refused. Any thread. Null or throwing = not routable (refused).
        /// </summary>
        public static Func<bool> EmbedRoutableProbe;

        /// <summary>
        /// True when the editor-agnostic tools are served by a SEPARATE process and this registry
        /// must not also offer them (ticket d051fbd1). Set by the addin once clarion-mcp-server.exe
        /// is installed beside it; the two then partition the tool set instead of duplicating it.
        /// Read during registration, hence a constructor argument rather than a property.
        /// </summary>
        private readonly bool _ideToolsOnly;

        public McpToolRegistry(IEditorService editorService, ClarionClassParser parser)
            : this(editorService, parser, false) { }

        /// <param name="ideToolsOnly">
        /// Register ONLY the tools that drive the IDE, because something else is serving the rest.
        ///
        /// DEFAULTS FALSE, and every existing call site keeps today's behaviour. The addin opts in
        /// only when it can see clarion-mcp-server.exe next to itself: without that check an
        /// upgrade that had not yet placed the exe would leave a developer with 56 tools and no
        /// indication where the other 59 went. Nobody should ever end up with fewer tools than
        /// they had before.
        /// </param>
        public McpToolRegistry(IEditorService editorService, ClarionClassParser parser, bool ideToolsOnly)
        {
            _ideToolsOnly = ideToolsOnly;
            _editorService = editorService;
            _parser = parser;
            _appTree = AppTreeFactory != null ? AppTreeFactory() : null;
            _ideProbe = IdeProbeFactory != null ? IdeProbeFactory() : null;
            _docGraph = new DocGraphService();
            _traceService = new ClarionTraceService();
            RegisterAllTools();
        }

        /// <summary>
        /// b8f9431c: a registry that only READS the tool definitions (<see cref="IdeOnlyToolDefinitions"/>): it registers as
        /// a host with an IDE would (HasIde true, IdeOnly tools only) but has no editor, app tree or probe, and its
        /// handlers are never called. The self-test's GateProbeEditorService proves registration itself touches none of them.
        /// </summary>
        private McpToolRegistry(ClarionClassParser parser, bool definitionsOnly)
        {
            _definitionsOnly = definitionsOnly;
            _ideToolsOnly = true;
            _parser = parser;
            _docGraph = new DocGraphService();
            _traceService = new ClarionTraceService();
            RegisterAllTools();
        }

        private readonly bool _definitionsOnly;

        /// <summary>
        /// Supply the workspace ("which solution am I on") and the UI thread to marshal to.
        /// Was SetChatControl(AssistantChatControl); the control implements both interfaces, so
        /// the addin passes itself twice and nothing about its behaviour changes.
        /// </summary>
        public void SetWorkspace(IWorkspaceContext workspace, IUiDispatcher ui)
        {
            _workspace = workspace;
            _ui = ui;
            // Wire the CodeGraph LSP fallback (#40) to resolve the same .codegraph.db that
            // query_codegraph uses (selected solution → active-document walk-up). Lets
            // SharedLspBridge answer cross-project definition/references/workspace-symbol in C#
            // when the LSP returns nothing (needed once we adopt Mark's pure upstream server.js).
            SharedLspBridge.CodeGraphDbPathProvider = () => FindCodeGraphDb();
            // Same wiring for the dictionary schema DB — lets SharedLspBridge's completion merges resolve
            // the same .schemagraph.db that query_schema/search_tables/get_table already use.
            SharedLspBridge.SchemaGraphDbPathProvider = () => FindSchemaGraphDb();
        }

        public void SetDiffService(IDiffService diffService)
        {
            _diffService = diffService;
        }

        public void SetKnowledgeService(KnowledgeService knowledgeService)
        {
            _knowledgeService = knowledgeService;
        }

        public void SetInstanceCoordination(InstanceCoordinationService instanceCoord)
        {
            _instanceCoord = instanceCoord;
        }

        public int GetToolCount() { return _tools.Count; }

        /// <summary>
        /// GH #205: keep only <paramref name="names"/> and drop every other tool. (IdeCallbackHost used it to serve only the
        /// two call-backs; since b8f9431c it serves every IdeOnly tool, see <see cref="BuildIdeCallbackRegistry"/>.)
        /// </summary>
        public void RetainOnly(params string[] names)
        {
            var keep = new HashSet<string>(names ?? new string[0], StringComparer.OrdinalIgnoreCase);
            foreach (var name in _tools.Keys.ToList())
                if (!keep.Contains(name)) _tools.Remove(name);
        }

        /// <summary>The standalone server's own call-backs into the IDE (lsp_diagnostics, write_file/append_to_file).
        /// IdeCallbackHost serves them, and since b8f9431c every other IdeOnly tool too.</summary>
        public static readonly string[] IdeCallbackTools = { "get_live_text", "editor_tab_sync" };

        /// <summary>
        /// b8f9431c: IdeOnly tools the IDE call-back endpoint does NOT serve, each with the reason. The standalone server
        /// forwards exactly the IdeOnly tools minus these, so a tool named here is neither listed nor forwarded there
        /// (it stays available in a CA tab). None is here for missing state: every IdeOnly handler was checked for
        /// chat-pane-only state. The five registry statics only the chat pane set (AppTreeFactory, IdeProbeFactory,
        /// DiagnosticLog, CaEmbeditorLiveProbe, ActiveEditorCoveredProbe) are now set by IdeCallbackHost at addin start;
        /// the diff tools get their own DiffService there (it is IDE-wide, not the pane's); open_procedure_embed's
        /// instance-coordination conflict check gets a read-only InstanceCoordinationService there (never Start()ed: this
        /// IDE does not register, it only reads which OTHER instance has the procedure open - review L3); build_app /
        /// generate_source read only the solution, version and Clarion root, which IdeWorkspace answers. The entries are
        /// excluded for what the tool CAN DO (review M1). tests\IdeProxy.SourceScan.ps1 fails if an IdeOnly tool is missing from the callback
        /// registry without an entry here.
        /// </summary>
        public static readonly Dictionary<string, string> IdeCallbackExcludedTools =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // b8f9431c review M1: excluded for what they can do, not for missing state.
                { "execute_command", "it instantiates ANY loaded type by name and calls its public Run() - arbitrary code in "
                    + "the IDE process, not an IDE tool; a CA tab keeps it" },
                { "dump_object_api", "it walks NON-PUBLIC properties and fields from the App object, dumps their values and "
                    + "INVOKES any no-argument method a path segment names (a mutating one included); a CA tab keeps it" },
            };

        /// <summary>
        /// b8f9431c M1: the inspect_ide commands the IDE call-back endpoint serves (read-only, public state). Every other
        /// command (probe_* native hooks, path:/embed_details/types/assemblies deep dumps) is refused there.
        /// </summary>
        public static readonly HashSet<string> CallbackInspectCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "active_view", "editor_text", "all_windows", "all_pads", "app_details" };

        /// <summary>
        /// b8f9431c: the IdeOnly tools that CHANGE something - an editor buffer, the embeditor, the app or dictionary,
        /// a file, generated source. When one arrives forwarded from a plugin client (outside the IDE) the IDE logs
        /// "[ide-callback] &lt;tool&gt; from plugin client" and shows a status-bar note, so a change made from outside is
        /// visible. tests\IdeProxy.SourceScan.ps1 pins that every IdeOnly tool is either here or in ReadOnlyIdeTools.
        /// </summary>
        public static readonly HashSet<string> IdeWriteTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "insert_text_at_cursor", "replace_text", "replace_range", "delete_range", "undo", "redo", "save_file",
            "close_file", "toggle_comment", "write_embed_content", "apply_embed_edits", "save_and_close_embeditor",
            "cancel_embeditor", "export_txa", "import_txa", "export_dctx", "import_dctx", "build_app", "generate_source",
            "execute_command", "editor_tab_sync", "warmup_abc"
        };

        /// <summary>b8f9431c: the IdeOnly tools that only read or navigate (the complement of <see cref="IdeWriteTools"/>).</summary>
        public static readonly HashSet<string> ReadOnlyIdeTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "get_active_file", "get_selected_text", "embeditor_get_selection", "get_word_under_cursor", "get_cursor_position",
            "go_to_line", "select_range", "get_open_files", "get_line_text", "get_lines_range", "find_in_file", "is_modified",
            "inspect_ide", "get_app_info", "get_app_dictionary", "list_procedures", "get_procedure_details",
            "open_procedure_embed", "select_procedure", "get_embed_info", "open_embeditor_source", "next_embed", "prev_embed",
            "next_filled_embed", "prev_filled_embed", "list_embeds", "find_embed", "get_embeditor_source",
            "search_embeditor_source", "get_embed_content", "dump_object_api", "dump_appmain_api", "open_file",
            "get_live_text", "show_diff", "get_diff_result", "get_diff_content"
        };

        /// <summary>True on the registry <see cref="BuildIdeCallbackRegistry"/> built (plugin clients outside the IDE).</summary>
        private bool _callbackHost;

        /// <summary>
        /// b8f9431c review M1: the refusal for a call from OUTSIDE the IDE (the call-back registry, or a forwarded call
        /// that reached the chat pane's server because it holds the endpoint record) of a tool or command that is not
        /// served there, or null. McpDispatcher.ForwardedCallFilter points here, so the chat pane refuses the same.
        /// </summary>
        public static string ForwardedRefusal(string toolName, Dictionary<string, object> args)
        {
            string why;
            if (toolName != null && IdeCallbackExcludedTools.TryGetValue(toolName, out why))
                return "Error: " + toolName + " is not available to clients outside the Clarion IDE (" + why + "); nothing was run.";
            if (string.Equals(toolName, "inspect_ide", StringComparison.OrdinalIgnoreCase))
            {
                string command = (McpJsonRpc.GetString(args, "command", "active_view") ?? "").Trim();
                if (!CallbackInspectCommands.Contains(command))
                    return "Error: inspect_ide '" + command + "' is not available to clients outside the Clarion IDE; "
                        + "nothing was run. Commands available here: " + string.Join(", ", CallbackInspectCommands.OrderBy(c => c).ToArray())
                        + ". (A Clarion Assistant tab inside the IDE has every command.)";
            }
            return null;
        }

        /// <summary>
        /// GH #205 pipeline run 2: the IDE call-back endpoint's registry, WITH a workspace. editor_tab_sync's check is
        /// read-gated by the #266 path policy, which is built from the workspace (solution, project folders, Clarion
        /// root, .red folders); with none, every solution file is "outside every allowed root" and every check fails.
        /// The workspace and dispatcher are set on THIS registry only: unlike <see cref="SetWorkspace"/>, the shared
        /// SharedLspBridge providers are left alone, so a call-back host started after the chat pane cannot rebind them.
        ///
        /// b8f9431c: it serves EVERY IdeOnly tool (minus <see cref="IdeCallbackExcludedTools"/>), so the standalone server
        /// a plugin client (MultiTerminal, VS Code) runs can forward them to this IDE. The handlers are the same ones a
        /// CA tab runs, with this IDE's workspace, so the #266 path policy (McpPathGate.BuildPolicy) and the 73bd1f03
        /// overlay guard apply exactly as there. <paramref name="diffService"/> backs show_diff / get_diff_result /
        /// get_diff_content (null: they answer "not initialized", as before).
        /// </summary>
        public static McpToolRegistry BuildIdeCallbackRegistry(IEditorService editorService, ClarionClassParser parser,
                                                               IWorkspaceContext workspace, IUiDispatcher ui,
                                                               IDiffService diffService = null,
                                                               InstanceCoordinationService instanceCoord = null)
        {
            var registry = new McpToolRegistry(editorService, parser, true);   // ideToolsOnly: only the IdeOnly tools register
            foreach (var name in IdeCallbackExcludedTools.Keys) registry._tools.Remove(name);
            registry._workspace = workspace;
            registry._ui = ui;
            registry._diffService = diffService;
            registry._instanceCoord = instanceCoord;   // L3: read-only use (open_procedure_embed's conflict check)
            registry._callbackHost = true;
            return registry;
        }

        /// <summary>
        /// b8f9431c: the IdeOnly tools as a host with an IDE registers them - name, description, schema, UI-thread flag and
        /// declared UI budget - for a host WITHOUT one (the standalone server) to list and forward. Built from the same
        /// RegisterAllTools the addin runs, in a registry that only pretends to have an IDE: no handler of it is ever
        /// invoked (the copies <see cref="AddForwardedIdeTools"/> registers have their own). Excludes
        /// <see cref="IdeCallbackExcludedTools"/>.
        /// </summary>
        public static List<McpTool> IdeOnlyToolDefinitions()
        {
            var defs = new McpToolRegistry(new ClarionClassParser(), definitionsOnly: true);
            return defs._tools.Values.Where(t => t.IdeOnly && !IdeCallbackExcludedTools.ContainsKey(t.Name))
                                     .OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// b8f9431c, the standalone server: register every IdeOnly tool (<see cref="IdeOnlyToolDefinitions"/>) with its
        /// REAL description and schema, and a handler that hands the call to <paramref name="forward"/> (which sends it to
        /// a running Clarion IDE that has this solution open). <paramref name="descriptionNote"/> is appended to each
        /// description. The copy runs OFF any UI thread here (RequiresUiThread false): the IDE marshals it. A name this
        /// registry already serves is skipped (the split is a partition, so none is). Returns how many were added.
        /// </summary>
        public int AddForwardedIdeTools(Func<McpTool, Dictionary<string, object>, object> forward, string descriptionNote)
        {
            if (forward == null) throw new ArgumentNullException("forward");
            int added = 0;
            foreach (var def in IdeOnlyToolDefinitions())
            {
                if (_tools.ContainsKey(def.Name)) continue;
                var meta = def;
                _tools[def.Name] = new McpTool
                {
                    Name = def.Name,
                    Description = string.IsNullOrEmpty(descriptionNote) ? def.Description : def.Description + " " + descriptionNote,
                    InputSchema = def.InputSchema,
                    IdeOnly = true,
                    RequiresUiThread = false,
                    UiTimeoutSeconds = def.UiTimeoutSeconds,
                    Handler = args => forward(meta, args ?? new Dictionary<string, object>())
                };
                added++;
            }
            return added;
        }

        public IAppTreeService GetAppTreeService() { return _appTree; }

        public bool RequiresUiThread(string toolName)
        {
            McpTool tool;
            if (!_tools.TryGetValue(toolName, out tool) || !tool.RequiresUiThread) return false;
            if (tool.OffUiWhen == null) return true;
            try { return !tool.OffUiWhen(); }
            catch { return true; }
        }

        /// <summary>73bd1f03 fix (2): the CA Embeditor holds a procedure and its page answers, so the embed tools are
        /// routed to it. False when either probe is unset or throws.</summary>
        private static bool CaEmbeditorRoutable()
        {
            try
            {
                return CaEmbeditorLiveProbe != null && CaEmbeditorLiveProbe()
                    && EmbedRoutableProbe != null && EmbedRoutableProbe();
            }
            catch { return false; }
        }

        /// <summary>
        /// The tool's declared minimum UI-thread budget in seconds, or 0 when it takes the
        /// server default. See <see cref="McpTool.UiTimeoutSeconds"/>.
        /// </summary>
        public int UiTimeoutSeconds(string toolName)
        {
            McpTool tool;
            return _tools.TryGetValue(toolName, out tool) ? tool.UiTimeoutSeconds : 0;
        }

        public object ExecuteTool(string name, Dictionary<string, object> arguments)
        {
            McpTool tool;
            if (!_tools.TryGetValue(name, out tool))
                throw new ArgumentException("Unknown tool: " + name);

            // 73bd1f03: never write the native embed document from behind the CA Embeditor.
            return EmbedOverlayGuard.Run(name, CaEmbeditorLiveProbe, ActiveEditorCoveredProbe, EmbedRoutableProbe,
                () => tool.Handler(arguments ?? new Dictionary<string, object>()), DiagnosticLog);
        }

        /// <summary>True when the tool has a streaming variant (progressToken-aware clients).</summary>
        public bool SupportsStreaming(string toolName)
        {
            McpTool tool;
            return _tools.TryGetValue(toolName, out tool) && tool.StreamingHandler != null;
        }

        /// <summary>
        /// Run a tool's streaming variant. Caller (McpServer) guarantees this runs on a
        /// worker thread; onProgress relays (percent 0..100, message) to the client.
        /// </summary>
        public object ExecuteToolStreaming(string name, Dictionary<string, object> arguments,
            Action<double, string> onProgress)
        {
            McpTool tool;
            if (!_tools.TryGetValue(name, out tool))
                throw new ArgumentException("Unknown tool: " + name);
            if (tool.StreamingHandler == null)
                throw new InvalidOperationException("Tool does not support streaming: " + name);

            return tool.StreamingHandler(arguments ?? new Dictionary<string, object>(), onProgress);
        }

        /// <summary>The tool's input schema, or null for an unknown tool (McpDispatcher's misnamed-argument check).</summary>
        public Dictionary<string, object> GetInputSchema(string toolName)
        {
            McpTool tool;
            return _tools.TryGetValue(toolName, out tool) ? tool.InputSchema : null;
        }

        public List<Dictionary<string, object>> GetToolDefinitions()
        {
            return _tools.Values.Select(t => McpJsonRpc.BuildToolDefinition(
                t.Name, t.Description, t.InputSchema
            )).ToList();
        }

        #region Tool Registration

        private void RegisterAllTools()
        {
            // === IDE Context Tools ===

            Register(new McpTool
            {
                Name = "get_active_file",
IdeOnly = true,
                Description = "Get the path and full content of the file currently open in the Clarion IDE editor",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args => EditorRouter.Run("get_active_file", () =>
                {
                    string path = _editorService.GetActiveDocumentPath();
                    string content = _editorService.GetActiveDocumentContent();
                    return new Dictionary<string, object>
                    {
                        { "path", path ?? "(no file open)" },
                        { "content", content ?? "(unable to read)" }
                    };
                }, ov => ov.GetActiveFile())
            });

            Register(new McpTool
            {
                Name = "get_selected_text",
IdeOnly = true,
                Description = "Get the currently selected text in the Clarion IDE editor. Returns null if nothing selected.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args => EditorRouter.Run("get_selected_text",
                    () => _editorService.GetSelectedText() ?? "(no selection)",
                    ov => ov.GetSelectedText())
            });

            Register(new McpTool
            {
                Name = "embeditor_get_selection",
IdeOnly = true,
                Description = "Get the text currently highlighted in the CA Embeditor (the Modern Monaco/WebView2 editor), with its 1-based line/column range. This is SEPARATE from get_selected_text, which reads only the NATIVE Clarion editor. Use this to see what the developer has selected in the CA Embeditor. The result includes a 'truncated' flag — when true, the selection was clipped (very large) and 'text' is only the first ~10K chars.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var sel = _ideProbe.GetFocusedEmbeditorSelection();
                    if (sel == null)
                        return "(no CA Embeditor open or focused)";
                    bool has = sel.ContainsKey("hasSelection") && sel["hasSelection"] is bool && (bool)sel["hasSelection"];
                    if (!has)
                    {
                        string proc = sel.ContainsKey("procedure") ? sel["procedure"] as string : null;
                        return string.IsNullOrEmpty(proc)
                            ? "(no selection in CA Embeditor)"
                            : "(no selection in CA Embeditor — procedure: " + proc + ")";
                    }
                    return sel;
                }
            });

            Register(new McpTool
            {
                Name = "get_word_under_cursor",
IdeOnly = true,
                Description = "Get the word at the current cursor position in the editor. Useful for identifying what symbol the developer is looking at.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args => EditorRouter.Run("get_word_under_cursor",
                    () => _editorService.GetWordUnderCursor() ?? "(no word at cursor)",
                    ov => ov.GetWordUnderCursor())
            });

            Register(new McpTool
            {
                Name = "get_cursor_position",
IdeOnly = true,
                Description = "Get the current cursor position (line and column, 1-based) and total line count in the active editor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args => EditorRouter.Run("get_cursor_position", () =>
                {
                    var pos = _editorService.GetCursorPosition();
                    int lineCount = _editorService.GetLineCount();
                    if (pos == null)
                        return "(no active editor)";
                    return new Dictionary<string, object>
                    {
                        { "line", pos[0] },
                        { "column", pos[1] },
                        { "totalLines", lineCount }
                    };
                }, ov => ov.GetCursorPosition())
            });

            // === Editor Operation Tools ===

            Register(new McpTool
            {
                Name = "go_to_line",
IdeOnly = true,
                Description = "Navigate to a specific line number in the currently open file in the Clarion IDE editor. Scrolls the view to show the line.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string> { { "line", "Line number to go to (1-based)" } },
                    new[] { "line" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    int line = McpJsonRpc.GetInt(args, "line", 1);
                    return EditorRouter.Run("go_to_line", () =>
                    {
                        if (_editorService.GoToLine(line))
                            return "Moved to line " + line;
                        return "Error: could not navigate to line " + line;
                    }, ov => ov.GoToLine(line));
                }
            });

            Register(new McpTool
            {
                Name = "insert_text_at_cursor",
IdeOnly = true,
                Description = "Insert text at the current cursor position in the Clarion IDE editor",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string> { { "text", "The text to insert" }, { "file_path?", WriteFilePathHelp } },
                    new[] { "text" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    string text = McpJsonRpc.GetString(args, "text");
                    if (string.IsNullOrEmpty(text))
                        return "Error: text parameter is required";
                    return EditorRouter.Run("insert_text_at_cursor", () =>
                    {
                        var result = _editorService.InsertTextAtCaret(text);
                        return result.Success ? "Text inserted successfully" : "Error: " + result.ErrorMessage;
                    }, ov => ov.InsertTextAtCursor(text), WriteOpts(args));
                }
            });

            Register(new McpTool
            {
                Name = "replace_text",
IdeOnly = true,
                Description = "Find and replace text in the active editor. Replaces ALL occurrences of old_text with new_text.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "old_text", "The exact text to find and replace" },
                        { "new_text", "The replacement text" },
                        { "file_path?", WriteFilePathHelp }
                    },
                    new[] { "old_text", "new_text" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    string oldText = McpJsonRpc.GetString(args, "old_text");
                    string newText = McpJsonRpc.GetString(args, "new_text", "");
                    if (string.IsNullOrEmpty(oldText))
                        return "Error: old_text is required";
                    return EditorRouter.Run("replace_text", () =>
                    {
                        var result = _editorService.ReplaceText(oldText, newText);
                        return result.Success ? "Text replaced successfully" : "Error: " + result.ErrorMessage;
                    }, ov => ov.ReplaceText(oldText, newText), WriteOpts(args));
                }
            });

            Register(new McpTool
            {
                Name = "replace_range",
IdeOnly = true,
                Description = "Replace text between two positions (line/column, 1-based) in the active editor. " + RangeColumnRules +
                              " So to replace through the last character of a line of length L, end_col = L+1 (or omit it). " +
                              "To replace whole lines N-M: start_line=N, end_line=M, omit start_col/end_col, and do not end new_text " +
                              "with a line break (the line break after line M is kept).",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "start_line", "Start line (1-based)" },
                        { "start_col", RangeStartColHelp },
                        { "end_line", "End line (1-based)" },
                        { "end_col", RangeEndColHelp },
                        { "new_text", "Replacement text (empty string to delete)" },
                        { "file_path?", WriteFilePathHelp }
                    },
                    new[] { "start_line", "end_line", "new_text" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    int startLine = McpJsonRpc.GetInt(args, "start_line");
                    int startCol = McpJsonRpc.GetInt(args, "start_col", 1);
                    int endLine = McpJsonRpc.GetInt(args, "end_line");
                    int endCol = McpJsonRpc.GetInt(args, "end_col", int.MaxValue);   // GH #262: the end of ANY line (999 fell short of long ones)
                    string newText = McpJsonRpc.GetString(args, "new_text", "");
                    return EditorRouter.Run("replace_range", () =>
                    {
                        var result = _editorService.ReplaceRange(startLine, startCol, endLine, endCol, newText);
                        return result.Success ? "Range replaced successfully" : "Error: " + result.ErrorMessage;
                    }, ov => ov.ReplaceRange(startLine, startCol, endLine, endCol, newText), WriteOpts(args, startLine));
                }
            });

            Register(new McpTool
            {
                Name = "select_range",
IdeOnly = true,
                Description = "Select a range of text in the active editor (line/column, 1-based). The selected text will be highlighted. " +
                              RangeColumnRules + " (The character AT end_col is not selected.)",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "start_line", "Start line (1-based)" },
                        { "start_col", RangeStartColHelp },
                        { "end_line", "End line (1-based)" },
                        { "end_col", RangeEndColHelp }
                    },
                    new[] { "start_line", "end_line" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    int startLine = McpJsonRpc.GetInt(args, "start_line");
                    int startCol = McpJsonRpc.GetInt(args, "start_col", 1);
                    int endLine = McpJsonRpc.GetInt(args, "end_line");
                    int endCol = McpJsonRpc.GetInt(args, "end_col", int.MaxValue);   // GH #262: the end of ANY line (999 fell short of long ones)
                    return EditorRouter.Run("select_range", () =>
                    {
                        var result = _editorService.SelectRange(startLine, startCol, endLine, endCol);
                        return result.Success ? "Text selected" : "Error: " + result.ErrorMessage;
                    }, ov => ov.SelectRange(startLine, startCol, endLine, endCol));
                }
            });

            Register(new McpTool
            {
                Name = "delete_range",
IdeOnly = true,
                Description = "Delete text between two positions (line/column, 1-based) in the active editor. " + RangeColumnRules +
                              " To delete whole lines N-M with their line breaks: start_line=N, start_col=1, end_line=M+1, end_col=1 " +
                              "(omitting end_col instead keeps line M's line break, leaving an empty line). If M is the last line and N>1: " +
                              "start_line=N-1 with start_col past its end (it clamps to the end of that line), end_line=M, end_col omitted. " +
                              "To empty the whole document: start_line=1, end_line=last, columns omitted.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "start_line", "Start line (1-based)" },
                        { "start_col", RangeStartColHelp },
                        { "end_line", "End line (1-based)" },
                        { "end_col", RangeEndColHelp },
                        { "file_path?", WriteFilePathHelp }
                    },
                    new[] { "start_line", "end_line" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    int startLine = McpJsonRpc.GetInt(args, "start_line");
                    int startCol = McpJsonRpc.GetInt(args, "start_col", 1);
                    int endLine = McpJsonRpc.GetInt(args, "end_line");
                    int endCol = McpJsonRpc.GetInt(args, "end_col", int.MaxValue);   // GH #262: the end of ANY line (999 fell short of long ones)
                    return EditorRouter.Run("delete_range", () =>
                    {
                        var result = _editorService.DeleteRange(startLine, startCol, endLine, endCol);
                        return result.Success ? "Text deleted" : "Error: " + result.ErrorMessage;
                    }, ov => ov.DeleteRange(startLine, startCol, endLine, endCol), WriteOpts(args, startLine));
                }
            });

            Register(new McpTool
            {
                Name = "undo",
IdeOnly = true,
                Description = "Undo the last edit in the active editor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string> { { "file_path?", WriteFilePathHelp } }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args => EditorRouter.Run("undo",
                    () => _editorService.Undo() ? "Undo successful" : "Nothing to undo",
                    ov => ov.Undo(), WriteOpts(args))
            });

            Register(new McpTool
            {
                Name = "redo",
IdeOnly = true,
                Description = "Redo the last undone edit in the active editor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string> { { "file_path?", WriteFilePathHelp } }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args => EditorRouter.Run("redo",
                    () => _editorService.Redo() ? "Redo successful" : "Nothing to redo",
                    ov => ov.Redo(), WriteOpts(args))
            });

            Register(new McpTool
            {
                Name = "save_file",
IdeOnly = true,
                Description = "Save the currently active file in the Clarion IDE editor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string> { { "file_path?", WriteFilePathHelp } }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                // fc420c30: with a CA Editor up this saves ITS text through its own save path. It used to Save() the
                // native shell, which the overlay keeps clean: the developer's unsaved edits were not saved at all.
                Handler = args => EditorRouter.Run("save_file",
                    () => _editorService.SaveActiveDocument() ? "File saved" : "Error: could not save",
                    ov => ov.Save(), WriteOpts(args))
            });

            Register(new McpTool
            {
                Name = "close_file",
IdeOnly = true,
                Description = "Close the currently active editor tab.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string> { { "file_path?", WriteFilePathHelp } }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                // fc420c30: a CA Editor with unsaved edits is NOT closed (John, 2026-10-05). CloseWindow(true) skips the
                // closing prompt, and the overlay's Dispose fallback would then write the edits silently.
                // b8f9431c N1: NoFileWrite - closing writes nothing (a dirty CA Editor refuses, a native close discards), so
                // the write gate does not stop the developer's tab on, say, .vscode\tasks.json from being closed.
                Handler = args =>
                {
                    var opts = WriteOpts(args);
                    opts.NoFileWrite = true;
                    return EditorRouter.Run("close_file",
                        () => _editorService.CloseActiveDocument() ? "File closed" : "Error: could not close",
                        ov => ov.Close(), opts);
                }
            });

            Register(new McpTool
            {
                Name = "get_open_files",
IdeOnly = true,
                Description = "List all files currently open in the Clarion IDE editor tabs.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var files = _editorService.GetOpenFiles();
                    // fc420c30: a CA Editor tab's native shell stays clean by design; mark it from the overlay's own flag.
                    var adjust = EditorToolRouter.OpenFilesAdjuster;
                    if (adjust != null) files = adjust(files) ?? files;
                    return files.Count > 0 ? string.Join("\n", files) : "(no files open)";
                }
            });

            Register(new McpTool
            {
                Name = "get_line_text",
IdeOnly = true,
                Description = "Get the text of a specific line (1-based) from the active editor buffer. Reflects unsaved changes.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string> { { "line", "Line number (1-based)" } },
                    new[] { "line" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    int line = McpJsonRpc.GetInt(args, "line", 1);
                    return EditorRouter.Run("get_line_text", () =>
                    {
                        string text = _editorService.GetLineText(line);
                        return text ?? "Error: could not read line " + line;
                    }, ov => ov.GetLineText(line));
                }
            });

            Register(new McpTool
            {
                Name = "get_lines_range",
IdeOnly = true,
                Description = "Get text of multiple lines (1-based) from the active editor buffer in one call. Returns lines prefixed with line numbers. Much faster than calling get_line_text repeatedly.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "start_line", "First line to read (1-based)" },
                        { "end_line", "Last line to read (1-based, inclusive)" }
                    },
                    new[] { "start_line", "end_line" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    int startLine = McpJsonRpc.GetInt(args, "start_line", 1);
                    int endLine = McpJsonRpc.GetInt(args, "end_line", startLine);
                    return EditorRouter.Run("get_lines_range", () =>
                    {
                        string result = _editorService.GetLinesRange(startLine, endLine);
                        return result ?? "Error: could not read lines " + startLine + "-" + endLine;
                    }, ov => ov.GetLinesRange(startLine, endLine));
                }
            });

            Register(new McpTool
            {
                Name = "find_in_file",
IdeOnly = true,
                Description = "Search for text in the active editor buffer (includes unsaved changes). Returns matching line numbers and columns.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "search", "Text to search for" },
                        { "case_sensitive", "true for case-sensitive search (default: false)" }
                    },
                    new[] { "search" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    string search = McpJsonRpc.GetString(args, "search");
                    if (string.IsNullOrEmpty(search)) return "Error: search parameter required";
                    bool caseSensitive = McpJsonRpc.GetString(args, "case_sensitive", "false")
                        .Equals("true", StringComparison.OrdinalIgnoreCase);

                    var found = EditorRouter.Run("find_in_file",
                        () => _editorService.FindInFile(search, caseSensitive),
                        ov => ov.FindInFile(search, caseSensitive));
                    var results = found as List<int[]>;
                    if (results == null) return found;   // an error string
                    if (results.Count == 0) return "No matches found for: " + search;

                    var sb = new StringBuilder();
                    sb.AppendLine(results.Count + " match(es) found:");
                    foreach (var match in results)
                        sb.AppendLine("  Line " + match[0] + ", Col " + match[1]);
                    return sb.ToString();
                }
            });

            Register(new McpTool
            {
                Name = "is_modified",
IdeOnly = true,
                Description = "Check if the active file has unsaved changes.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args => EditorRouter.Run("is_modified",
                    () => _editorService.IsModified() ? "Yes - file has unsaved changes" : "No - file is saved",
                    ov => ov.IsModified())
            });

            Register(new McpTool
            {
                Name = "toggle_comment",
IdeOnly = true,
                Description = "Toggle Clarion line comments (!) on the specified line range (1-based). If all lines are commented, uncomments them; otherwise comments them.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "start_line", "First line to toggle (1-based)" },
                        { "end_line", "Last line to toggle (1-based, inclusive)" },
                        { "file_path?", WriteFilePathHelp }
                    },
                    new[] { "start_line", "end_line" }),
                RequiresUiThread = false,   // fc420c30: EditorRouter marshals
                Handler = args =>
                {
                    int startLine = McpJsonRpc.GetInt(args, "start_line");
                    int endLine = McpJsonRpc.GetInt(args, "end_line");
                    return EditorRouter.Run("toggle_comment", () =>
                    {
                        var result = _editorService.ToggleComment(startLine, endLine);
                        return result.Success ? "Comment toggled on lines " + startLine + "-" + endLine : "Error: " + result.ErrorMessage;
                    }, ov => ov.ToggleComment(startLine, endLine), WriteOpts(args, startLine));
                }
            });

            // === IDE Inspector Tools ===

            Register(new McpTool
            {
                Name = "inspect_ide",
IdeOnly = true,
                Description = @"Inspect the Clarion IDE state using reflection. Available commands:
- 'active_view' - Full inspection of the active workbench window (type, properties, methods, control tree, text editor, secondary views, application object)
- 'editor_text' - Read the full text content of the active editor (text editor or embeditor, includes unsaved changes)
- 'all_windows' - List all open workbench windows with their types and filenames
- 'all_pads' - List all docked pads (tool windows) with their types and visibility
- 'app_details' - Deep inspect the Application object (procedures with all properties, modules)
- 'embed_details' - Inspect the embeditor state (ClaGenEditor, PweeEditorDetails, embed points)
- 'path:<dotpath>' - Inspect a specific property path starting from Workbench (e.g. 'path:ActiveWorkbenchWindow.ViewContent.App')
- 'types' - Discover automation-related types in loaded assemblies (AppGen, Embed, Generator)
- 'assemblies' - List all loaded assemblies

Use this tool to discover IDE APIs and understand what's available for automation.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "command", "Inspection command: active_view, editor_text, all_windows, all_pads, app_details, embed_details, path:<dotpath>, types, assemblies" }
                    },
                    new[] { "command" }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    string command = McpJsonRpc.GetString(args, "command", "active_view");

                    // b8f9431c M1: the IDE call-back endpoint (plugin clients outside the IDE) serves only the
                    // read-only inspections. The probe_* spikes install native hooks and inject into menus
                    // (NativeProbeService: SetWindowsHookEx), and path:/embed_details/types/assemblies dump
                    // NON-PUBLIC members of whatever they reach. A CA tab still has every command.
                    if (_callbackHost)
                    {
                        string notHere = ForwardedRefusal("inspect_ide", args);
                        if (notHere != null) return notHere;
                    }

                    switch (command.ToLower())
                    {
                        case "active_view": return _ideProbe.InspectActiveView();
                        case "editor_text": return _ideProbe.ReadActiveEditorText();
                        case "all_windows": return _ideProbe.ListAllWindows();
                        case "all_pads": return _ideProbe.ListAllPads();
                        case "app_details": return _ideProbe.InspectApplicationDetails();
                        case "embed_details": return _ideProbe.InspectEmbedDetails();
                        case "types": return _ideProbe.DiscoverAutomationTypes();
                        case "assemblies": return _ideProbe.ListLoadedAssemblies();
                        // --- TRANSIENT diagnostic (ticket 4b82f1de, right-click hook spike, phase 1 / 1.5) ---
                        case "probe_native_chain":     return _ideProbe.DumpNativeChain();
                        case "probe_clalist_read":     return _ideProbe.ProbeClaListRead();
                        case "probe_enum_lists":       return _ideProbe.EnumClaLists();
                        case "probe_popup_arm":        return _ideProbe.PopupArm();
                        case "probe_popup_arm_inject": return _ideProbe.PopupArmInject();
                        case "probe_popup_report":     return _ideProbe.PopupReport();
                        default:
                            // probe_mark[:label] — Tier-0 trace separator between right-clicks (ticket 4b82f1de).
                            if (command.StartsWith("probe_mark"))
                                return _ideProbe.PopupMark(command.Length > 11 && command[10] == ':' ? command.Substring(11) : "");
                            if (command.StartsWith("path:"))
                                return _ideProbe.InspectPath(command.Substring(5));
                            return "Unknown command: " + command + ". Use: active_view, editor_text, all_windows, all_pads, app_details, embed_details, path:<dotpath>, types, assemblies";
                    }
                }
            });

            // === Application Tree Tools ===

            // open_app and close_app removed — opening/closing apps from the assistant
            // can break the IDE. The developer opens and closes apps manually.

            Register(new McpTool
            {
                Name = "get_app_info",
IdeOnly = true,
                Description = "Get info about the currently open Clarion application (.app) - name, filename, target type, language, and dictionaryPath/dictionaryName: the dictionary the app is bound to (its Global Properties 'Dictionary File'). Use dictionaryPath - never a .dctx found on disk - when the developer asks about the current project's dictionary; for its tables and columns call get_app_dictionary.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var info = _appTree.GetAppInfo();
                    if (info == null) { ForgetDictionaryPath(); return "No .app file is currently open"; }
                    bool ambiguous = AnnotateAppAmbiguity(info);
                    if (!ambiguous) RememberDictionaryPath(info);
                    return info;
                }
            });

            // GitHub #210: "compare the table definition for item and itemservice" sent the assistant
            // through old SQL DDL and then a stale .dctx from another project, because nothing exposed
            // the dictionary the OPEN APP is bound to. AppTreeService.ReadLiveDictionaryTables() has
            // read exactly that off the live App.FileSchema since the Modern Data pad - this just
            // registers it. Live object, so always current: no ingest, no export, nothing to go stale.
            Register(new McpTool
            {
                Name = "get_app_dictionary",
                IdeOnly = true,
                Description = "Read the open app's OWN dictionary live from the IDE (the Global Properties 'Dictionary File') - tables with prefix, driver and file, and per table its fields, keys and relationships. Always current; needs no .dctx export and no ingest. USE THIS FIRST for any question about the current project's tables or columns ('what fields does ITEM have', 'compare ITEM and ITEMSERVICE', 'which table has prefix CUS'); use the SchemaGraph tools (search_tables, get_table, query_schema) when you need SQL over an ingested schema or a dictionary that is not the open app's. Default is a one-row-per-table summary, or a names-only index on dictionaries over 200 tables; pass table= (name or prefix) for full detail of one table, or detail='full' for everything (large on big dictionaries).",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "table?", "Table name or PRE() prefix, case-insensitive (e.g. 'Customer' or 'CUS'). The response's 'match' says how it resolved: 'exact' or 'prefix' (full detail for that table), 'contains' (tables whose name contains the text, listed as summary rows - re-query with the exact name), or 'none' (with a hint)." },
                    { "detail?", "'names' - name/prefix/driver per table (the DEFAULT on dictionaries over 200 tables, so the first call stays readable). 'summary' - adds file, description and field/key/relation counts (the default on smaller dictionaries). 'full' - every table with its fields, keys and relations (large). An explicit value is always honoured, including summary with table=." }
                }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var info = _appTree.GetAppInfo();
                    if (info == null) { ForgetDictionaryPath(); return "No .app file is currently open"; }
                    string ambiguity = AppAmbiguityError();
                    if (ambiguity != null) return ambiguity;      // fail closed: never the first app the IDE happened to list
                    RememberDictionaryPath(info);

                    string filter = McpJsonRpc.GetString(args, "table", "").Trim();
                    string detailArg = McpJsonRpc.GetString(args, "detail", "").Trim();
                    bool full = string.Equals(detailArg, "full", StringComparison.OrdinalIgnoreCase);
                    bool names = string.Equals(detailArg, "names", StringComparison.OrdinalIgnoreCase);
                    // Only a RECOGNISED value counts as explicit; "ful" must not silently mean summary.
                    bool detailExplicit = full || names || string.Equals(detailArg, "summary", StringComparison.OrdinalIgnoreCase);
                    string detailHint = detailArg.Length > 0 && !detailExplicit
                        ? "detail='" + detailArg + "' is not recognised (accepted: names, summary, full) - the default was used"
                        : null;

                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var tables = _appTree.ReadLiveDictionaryTables() ?? new List<ClarionAppDataReader.TableDef>();
                    long readMs = clock.ElapsedMilliseconds;
                    var result = new Dictionary<string, object>
                    {
                        { "app", info.ContainsKey("fileName") ? info["fileName"] : null },
                        { "dictionaryPath", info.ContainsKey("dictionaryPath") ? info["dictionaryPath"] : null },
                        { "dictionaryName", info.ContainsKey("dictionaryName") ? info["dictionaryName"] : null },
                        { "tableCount", tables.Count },
                        // Field names are the dictionary LABELS (unprefixed); relation mappings are
                        // written the way code writes them (PREFIX:Field). Said once so a caller
                        // matching the two does not conclude they are different columns.
                        { "fieldNames", "unprefixed labels - in code a field is <prefix>:<name>; relation mappings use that prefixed form" }
                    };

                    var selected = tables;
                    if (filter.Length > 0)
                    {
                        // Exact name or exact prefix wins; otherwise a contains-match on the name so
                        // "item" still surfaces ITEM and ITEMSERVICE side by side for the comparison
                        // question that raised this ticket.
                        selected = tables.FindAll(t => string.Equals(t.Name, filter, StringComparison.OrdinalIgnoreCase));
                        string match = "exact";
                        if (selected.Count == 0)
                        {
                            selected = tables.FindAll(t => string.Equals(t.Prefix, filter, StringComparison.OrdinalIgnoreCase));
                            if (selected.Count > 0) match = "prefix";
                        }
                        if (selected.Count == 0)
                        {
                            selected = tables.FindAll(t =>
                                t.Name != null && t.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
                            match = selected.Count > 0 ? "contains" : "none";
                        }
                        // An exact hit is the one-table question ("what fields does ITEM have") - full
                        // detail unless the caller said summary. A contains hit is a LISTING, as the
                        // description promises: "item" matches ITEM and ITEMSERVICE, "a" matches dozens,
                        // and full detail for every one of them is unbounded on a 217-table dictionary
                        // (pipeline run 1). Summary rows plus a hint to re-query the one that was meant.
                        if (!detailExplicit) full = match == "exact" || match == "prefix";
                        result["filter"] = filter;
                        result["match"] = match;
                        if (match == "none")
                            result["hint"] = "No table named or prefixed '" + filter + "'. Call without table= for the full list.";
                        else if (match == "contains" && !full)
                            result["hint"] = "Listing only (name contains '" + filter + "'). Re-query with table=<exact name> for its fields, keys and relations.";
                    }
                    // ADAPTIVE DEFAULT. The no-argument call - the one the description tells the
                    // model to make FIRST - returned 84 KB on one line for a 547-table dictionary and
                    // the harness rejected it outright, so the model got nothing for its 992 ms
                    // (CA-POSitiveAnywhere-CC, round 4). Kevin's 217 tables squeaked through at ~33 KB.
                    // Above the threshold, and with no filter and no explicit detail, answer with a
                    // names-only index (~40 chars per table) and say how to get more.
                    const int BigDictionaryTables = 200;
                    if (!detailExplicit && filter.Length == 0 && tables.Count > BigDictionaryTables)
                    {
                        names = true;
                        result["hint"] = tables.Count + " tables - showing name/prefix/driver only. Pass table=<name or prefix> for one table's fields, keys and relations, or detail='summary' for per-table counts (large).";
                    }
                    result["detail"] = names ? "names" : full ? "full" : "summary";
                    if (detailHint != null) result["detailHint"] = detailHint;

                    var rows = new List<Dictionary<string, object>>();
                    foreach (var t in selected) rows.Add(names ? ShapeLiveTableName(t) : ShapeLiveTable(t, full));
                    result["tables"] = rows;
                    // Server-side cost, so a tester's turn latency does not hide it (reviewer: cache the
                    // live read if it exceeds ~200 ms on a big dictionary).
                    result["elapsedMs"] = new Dictionary<string, object> { { "readDictionary", readMs }, { "total", clock.ElapsedMilliseconds } };
                    return result;
                }
            });

            Register(new McpTool
            {
                Name = "list_procedures",
IdeOnly = true,
                Description = "List all procedure names in the currently open Clarion application.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var names = _appTree.GetProcedureNames();
                    if (names.Count == 0) return "No procedures found (is an .app open?)";
                    return names.Count + " procedures:\n" + string.Join("\n", names);
                }
            });

            Register(new McpTool
            {
                Name = "get_procedure_details",
IdeOnly = true,
                Description = "Get detailed info about all procedures in the open app - name, prototype, module, parent, template.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var details = _appTree.GetProcedureDetails();
                    if (details.Count == 0) return "No procedures found (is an .app open?)";
                    return details;
                }
            });

            Register(new McpTool
            {
                Name = "open_procedure_embed",
IdeOnly = true,
                Description = "Open the embeditor for a specific procedure in the currently open Clarion app. The app must be loaded first. " +
                    "Brings the app tree forward itself, so it works whatever tab is active. The name must be an exact procedure of the app. " +
                    "Verified: it reports which procedure opened, and if a different procedure opened it is cancelled without saving and an error is returned. " +
                    "While the IDE is still loading the app it returns a retryable 'still loading' error. Automatically checks for conflicts with other IDE instances.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string> { { "procedure_name", "Name of the procedure to open" } },
                    new[] { "procedure_name" }),
                RequiresUiThread = true,
                // The verified open waits up to 45s per attempt, two attempts - see EmbedRoundTripTimeoutSeconds.
                UiTimeoutSeconds = EmbedRoundTripTimeoutSeconds,
                Handler = args =>
                {
                    string name = McpJsonRpc.GetString(args, "procedure_name");
                    if (string.IsNullOrEmpty(name)) return "Error: procedure_name required";

                    // Auto-check for conflicts with other IDE instances
                    string warning = null;
                    if (_instanceCoord != null)
                    {
                        try
                        {
                            string appFile = null;
                            var appInfo = _appTree.GetAppInfo();
                            if (appInfo != null && appInfo.ContainsKey("fileName"))
                                appFile = appInfo["fileName"]?.ToString();

                            var conflict = _instanceCoord.CheckProcedureConflict(appFile, name);
                            if (conflict != null)
                                warning = string.Format(
                                    "WARNING: Another IDE instance (PID {0}) has procedure '{1}' open in {2}. " +
                                    "Editing here may cause save conflicts. Proceeding anyway.",
                                    conflict.Pid, name, Path.GetFileName(conflict.AppFile ?? ""));
                        }
                        catch { /* conflict check failed — proceed anyway */ }
                    }

                    // a964cde3: the verified open (ProcedureOpenFlow) - it brings the app tree forward, waits for
                    // the open, and cancels a wrong procedure without saving. Its message says which happened.
                    string openResult = _appTree.OpenProcedureEmbed(name);
                    return warning != null ? warning + "\n\n" + openResult : openResult;
                }
            });

            Register(new McpTool
            {
                Name = "select_procedure",
IdeOnly = true,
                Description = "Select a procedure in the app tree without opening the embeditor. Brings the app tree forward itself; the name must be an exact procedure of the app, and the selection is read back and reported.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string> { { "procedure_name", "Name of the procedure to select" } },
                    new[] { "procedure_name" }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    string name = McpJsonRpc.GetString(args, "procedure_name");
                    if (string.IsNullOrEmpty(name)) return "Error: procedure_name required";
                    return _appTree.SelectProcedure(name);
                }
            });

            Register(new McpTool
            {
                Name = "get_embed_info",
IdeOnly = true,
                Description = "Get info about the currently open embeditor - procedure name, app name, file, embed position.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var info = _appTree.GetEmbedInfo();
                    if (info == null) return "No embeditor active";
                    // a964cde3: which procedure is open (null when it can't be read).
                    info["procedureName"] = _appTree.GetOpenEmbeditorProcedureName();
                    return info;
                }
            });

            Register(new McpTool
            {
                Name = "save_and_close_embeditor",
IdeOnly = true,
                Description = "Save changes and close the currently open embeditor. Use this when done editing embed code. " +
                    "While the CA Embeditor is open on the procedure this runs ITS save (save-and-exit, like the " +
                    "developer's Save button), so their unsaved edits and yours are saved together.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                // 73bd1f03 fix (2): the CA Embeditor route waits on the page and on EmbedSaveFinished, raised on the
                // UI thread, so that call must run off it. The native path below keeps the UI thread, its timeout
                // and the abandon-before-save token, unchanged.
                OffUiWhen = CaEmbeditorRoutable,
                // The native save regenerates the module; on a large procedure that outruns
                // the 30s default — see EmbedRoundTripTimeoutSeconds.
                UiTimeoutSeconds = EmbedRoundTripTimeoutSeconds,
                Handler = args =>
                {
                    if (System.Threading.Thread.CurrentThread.ManagedThreadId != EditorToolRouter.UiThreadId && EmbedToolRouter.Wired)
                    {
                        // Off the UI thread = OffUiWhen saw a routable CA Embeditor. Never the native save from
                        // here (it would run without the dispatcher's abandon token): if the CA Embeditor went away
                        // in between, say so and let the caller retry, which then takes the native path.
                        return EmbedRouter.Run("save_and_close_embeditor",
                            () => "Error: the CA Embeditor closed while the save was starting; nothing was saved. " +
                                  "Check the embeditor in the IDE, then retry.",
                            ov => ov.SaveAndClose());
                    }
                    // Claim the save first (PR #198 review): a call McpDispatcher already abandoned on timeout
                    // must not save behind the caller's back. The buffer is left open and unchanged.
                    return McpCallContext.TryCommit()
                        ? _appTree.SaveAndCloseEmbeditor()
                        : "Error: cancelled - the MCP call timed out before saving; nothing was saved and the " +
                          "embeditor is still open. Check it in the IDE before retrying.";
                }
            });

            Register(new McpTool
            {
                Name = "cancel_embeditor",
IdeOnly = true,
                Description = "Discard changes and close the currently open embeditor. Use this to abandon edits without saving.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args => _appTree.CancelEmbeditor()
            });

            Register(new McpTool
            {
                Name = "open_embeditor_source",
IdeOnly = true,
                Description = "Open the module .clw source file for the procedure currently displayed in the embeditor. " +
                    "Parses the module filename from the embeditor header and opens it in the text editor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    try
                    {
                        // Was an inline walk of WorkbenchSingleton.Workbench -> ActiveWorkbenchWindow
                        // -> ViewContent -> reflected "HeaderTitle" (ticket d051fbd1). Behind
                        // IIdeProbeService now, so this file names no IDE type. The three distinct
                        // "no workbench / no active window / no view content" errors collapse into
                        // one: they were never separately actionable, and the probe returns null for
                        // all three. HeaderTitle looks like "ProcName - Embeditor - (module001.clw)".
                        if (_ideProbe == null)
                            return new Dictionary<string, object> { { "error", "IDE introspection unavailable in this host" } };

                        string headerTitle = _ideProbe.GetActiveViewHeaderTitle();
                        if (string.IsNullOrEmpty(headerTitle))
                            return new Dictionary<string, object> { { "error", "Not in an embeditor window" } };

                        // Parse .clw filename from parentheses
                        var match = System.Text.RegularExpressions.Regex.Match(headerTitle, @"\(([^)]+\.clw)\)",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (!match.Success)
                            return new Dictionary<string, object> { { "error", "No module name found in: " + headerTitle } };

                        string clwFileName = match.Groups[1].Value;

                        // Get app directory from ViewContent.FileName
                        string appFilePath = _ideProbe.GetActiveViewFileName();
                        if (string.IsNullOrEmpty(appFilePath))
                            return new Dictionary<string, object> { { "error", "Could not determine app file path" } };

                        string appDir = Path.GetDirectoryName(appFilePath);
                        string clwFullPath = Path.Combine(appDir, clwFileName);

                        // Search subdirectories if not in app dir (e.g. source\ subfolder)
                        if (!File.Exists(clwFullPath))
                        {
                            string[] found = Directory.GetFiles(appDir, clwFileName, SearchOption.AllDirectories);
                            if (found.Length > 0)
                                clwFullPath = found[0];
                            else
                                return new Dictionary<string, object> { { "error", "File not found: " + clwFileName + " in " + appDir } };
                        }

                        // Open in editor
                        _editorService.NavigateToFileAndLine(clwFullPath, 1);

                        return new Dictionary<string, object>
                        {
                            { "success", true },
                            { "file", clwFullPath },
                            { "module", clwFileName },
                            { "header", headerTitle }
                        };
                    }
                    catch (Exception ex)
                    {
                        return new Dictionary<string, object> { { "error", ex.Message } };
                    }
                }
            });

            Register(new McpTool
            {
                Name = "execute_command",
                // IDE-only, and it escaped the gate the same way the knowledge service did: the
                // gate recognises references to four IDE-service FIELDS, and this tool's
                // dependency is a reflection scan over AppDomain.CurrentDomain.GetAssemblies()
                // looking for a SharpDevelop command class. No field to see, so no flag raised.
                // In a host with no addin assemblies loaded it can only ever answer "Class not
                // found", which is the definition of a tool that belongs behind this flag.
                // Caught by CC reading the tool's own description against its host, not by any
                // scan of mine.
                IdeOnly = true,
                Description = "Execute a registered SharpDevelop/Clarion IDE addin command by class name. " +
                    "Instantiates the command and calls Run(). Use to invoke toolbar buttons, menu commands, " +
                    "or any AbstractMenuCommand/AbstractCommand class loaded by an addin. " +
                    "Example: execute_command(class_name: 'OpenSourceButton.OpenSourceCommand')",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "class_name", "Fully qualified class name of the command to execute (e.g. 'OpenSourceButton.OpenSourceCommand')" }
                }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    string className = args.ContainsKey("class_name") ? args["class_name"]?.ToString() : null;
                    if (string.IsNullOrEmpty(className))
                        return new Dictionary<string, object> { { "error", "class_name is required" } };

                    try
                    {
                        // Search all loaded assemblies for the command type
                        Type cmdType = null;
                        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            try
                            {
                                cmdType = asm.GetType(className, false);
                                if (cmdType != null) break;
                            }
                            catch { }
                        }

                        if (cmdType == null)
                            return new Dictionary<string, object> { { "error", "Class not found: " + className } };

                        var cmd = Activator.CreateInstance(cmdType);
                        var runMethod = cmdType.GetMethod("Run");
                        if (runMethod == null)
                            return new Dictionary<string, object> { { "error", "No Run() method on: " + className } };

                        runMethod.Invoke(cmd, null);
                        return new Dictionary<string, object>
                        {
                            { "success", true },
                            { "command", className }
                        };
                    }
                    catch (Exception ex)
                    {
                        return new Dictionary<string, object>
                        {
                            { "error", ex.InnerException != null ? ex.InnerException.Message : ex.Message },
                            { "command", className }
                        };
                    }
                }
            });

            // === Embed Navigation Tools ===

            Register(new McpTool
            {
                Name = "next_embed",
IdeOnly = true,
                Description = "Navigate to the next embed point in the embeditor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args => _appTree.NavigateEmbed("next", false)
            });

            Register(new McpTool
            {
                Name = "prev_embed",
IdeOnly = true,
                Description = "Navigate to the previous embed point in the embeditor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args => _appTree.NavigateEmbed("prev", false)
            });

            Register(new McpTool
            {
                Name = "next_filled_embed",
IdeOnly = true,
                Description = "Navigate to the next filled embed point (one that contains user code) in the embeditor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args => _appTree.NavigateEmbed("next", true)
            });

            Register(new McpTool
            {
                Name = "prev_filled_embed",
IdeOnly = true,
                Description = "Navigate to the previous filled embed point (one that contains user code) in the embeditor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args => _appTree.NavigateEmbed("prev", true)
            });

            Register(new McpTool
            {
                Name = "list_embeds",
IdeOnly = true,
                Description = "List all embed sections in the active embeditor with their names and filled status. Use this to see what embed points are available before navigating.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    var embeds = _appTree.ListEmbeds();
                    if (embeds == null) return "Error: No embeditor is currently open or no PWEE parts found.";
                    if (embeds.Count == 0) return "No embed sections found.";
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("Embed sections (" + embeds.Count + "):");
                    foreach (var e in embeds)
                    {
                        string indent = new string(' ', (int)e["depth"] * 2);
                        string filled = (bool)e["filled"] ? " [FILLED]" : "";
                        sb.AppendLine(indent + "- " + e["name"] + filled);
                    }
                    return sb.ToString();
                }
            });

            Register(new McpTool
            {
                Name = "find_embed",
IdeOnly = true,
                Description = "Find an embed section by name and navigate the cursor there. Use a partial name like 'Local Proc' or 'Init' — matches case-insensitively.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "name", "Name or partial name of the embed section to find (e.g. 'Local Procedures', 'Init', 'Data')" }
                    },
                    new[] { "name" }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    string name = McpJsonRpc.GetString(args, "name");
                    if (string.IsNullOrEmpty(name)) return "Error: name is required";
                    return _appTree.FindEmbed(name, _editorService);
                }
            });

            Register(new McpTool
            {
                Name = "get_embeditor_source",
IdeOnly = true,
                Description = "Returns the full annotated PWEE embeditor source. " +
                    "Editable embed slots are marked «E:N/» (empty) or «E:N»...«/E:N» (filled). " +
                    "N is the 1-based line number — use it directly as line_number in write_embed_content. " +
                    "Generated code passes through as context; noise lines (! Start of, ! End of, ! [Priority N], !!!) are stripped. " +
                    "Use search_embeditor_source for targeted searches to avoid large output. " + EmbedSlotText.NumberingRule,
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,   // 73bd1f03: EmbedRouter marshals
                Handler = args => EmbedRouter.Run("get_embeditor_source", () =>
                {
                    var result = _appTree.GetEmbeditorSource();
                    return result ?? "Error: No PWEE embeditor is currently open.";
                }, ov => ov.GetEmbeditorSource())
            });

            Register(new McpTool
            {
                Name = "search_embeditor_source",
IdeOnly = true,
                Description = "Search the annotated PWEE embeditor source for lines matching a regex pattern. " +
                    "Returns only the matching lines and surrounding context — much faster than get_embeditor_source " +
                    "for finding a specific embed point. Use SPECIFIC patterns (e.g. 'AddCard', 'OPEN.Window') — " +
                    "broad terms may match too many lines and truncate output. " +
                    "Overlapping match windows are automatically merged. Output is capped at ~6 KB. " + EmbedSlotText.NumberingRule,
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "pattern",       "Regex pattern to search for (case-insensitive). Use specific terms to avoid truncation." },
                    { "context_lines", "Lines of context around each match (default 5)" }
                }, new[] { "pattern" }),
                RequiresUiThread = false,   // 73bd1f03: EmbedRouter marshals
                Handler = args =>
                {
                    string pattern = McpJsonRpc.GetString(args, "pattern");
                    if (string.IsNullOrEmpty(pattern)) return "Error: pattern is required.";
                    int ctx = McpJsonRpc.GetInt(args, "context_lines", 5);
                    return EmbedRouter.Run("search_embeditor_source", () =>
                    {
                        var result = _appTree.SearchEmbeditorSource(pattern, ctx);
                        return result ?? "Error: No PWEE embeditor is currently open.";
                    }, ov => ov.SearchEmbeditorSource(pattern, ctx));
                }
            });

            Register(new McpTool
            {
                Name = "get_embed_content",
IdeOnly = true,
                Description = "Read the current Clarion code inside a specific embed point identified by its " +
                    "1-based line number from get_embeditor_source or search_embeditor_source «E:N» tokens. " +
                    "Use this before write_embed_content when you need to see existing code before rewriting it. " +
                    "Returns '(empty embed)' if the slot has no user code yet.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "line_number", "1-based line number from «E:N» tokens in get_embeditor_source or search_embeditor_source output" }
                }, new[] { "line_number" }),
                RequiresUiThread = false,   // 73bd1f03: EmbedRouter marshals
                Handler = args =>
                {
                    int line = McpJsonRpc.GetInt(args, "line_number", 0);
                    if (line <= 0) return "Error: line_number is required and must be > 0.";
                    return EmbedRouter.Run("get_embed_content", () => _appTree.GetEmbedContent(line),
                        ov => ov.GetEmbedContent(line));
                }
            });

            Register(new McpTool
            {
                Name = "write_embed_content",
IdeOnly = true,
                Description = "Write Clarion code into an embed point identified by its 1-based line number " +
                    "from get_embeditor_source or search_embeditor_source «E:N» tokens. " +
                    "Pass the complete replacement code — existing content is overwritten. " +
                    "Indentation is applied automatically from the embed point's column position. " +
                    "Always end the code with a trailing newline: Ctrl-X in the PWEE editor will not delete " +
                    "the bottom-most line of an embed, so a trailing newline keeps every real code line " +
                    "user-deletable. When rewriting multiple embeds in one pass, write the HIGHEST line " +
                    "number first and work downward so earlier «E:N» tokens stay valid. " +
                    "Response reports the line delta: if non-zero, all «E:N» tokens after this line are stale — " +
                    "call search_embeditor_source or get_embeditor_source again before writing to later embeds. " +
                    "While the CA Embeditor is open on the procedure the code goes into ITS buffer (visible to the " +
                    "developer, saved by their save) and line numbers are the CA Embeditor's: read them with " +
                    "get_embeditor_source/search_embeditor_source while it is open. If it is still loading, the call is " +
                    "refused and nothing is written.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "line_number", "1-based line number from «E:N» tokens in get_embeditor_source or search_embeditor_source output" },
                    { "code",      "Complete replacement Clarion code for the embed. Include a trailing newline so Ctrl-X can delete every code line. Indentation is applied automatically." }
                }, new[] { "line_number", "code" }),
                RequiresUiThread = false,   // 73bd1f03: EmbedRouter marshals
                Handler = args =>
                {
                    int line = McpJsonRpc.GetInt(args, "line_number", 0);
                    if (line <= 0) return "Error: line_number is required and must be > 0.";
                    string code = McpJsonRpc.GetString(args, "code") ?? string.Empty;
                    return EmbedRouter.Run("write_embed_content",
                        () => EmbedToolRouter.Named(_appTree.WriteEmbedContentByLine(line, code),
                                                    EmbedToolRouter.NativeProcedureName(), line, "native embeditor"),
                        ov => ov.WriteEmbedContent(line, code));
                }
            });

            Register(new McpTool
            {
                Name = "apply_embed_edits",
IdeOnly = true,
                Description = "Apply one or more embed-slot edits to a procedure in a SINGLE transient " +
                    "open->write->save->close round-trip — NO interactive embeditor session stays open. " +
                    "Prefer this over open_procedure_embed + write_embed_content for LARGE procedures where the " +
                    "live PWEE editor is unstable under repeated interactive driving (it reuses the proven Modern " +
                    "Embeditor save path). 'edits' is a JSON array of {\"line_number\":N,\"code\":\"...\"}: line_number " +
                    "is the 1-based «E:N» slot start (from get_embeditor_source/search_embeditor_source), code is the " +
                    "COMPLETE replacement for that slot (end with a trailing newline). Edits are applied bottom-to-top. " +
                    "If an embeditor is ALREADY open on the SAME procedure it is adopted rather than refused — the edits " +
                    "go into that buffer and the save closes it (the IDE has no save-without-close), so re-open it if you " +
                    "want to keep working there. It is NOT adopted (the call aborts, nothing is written, the editor is " +
                    "left as it was) when the developer has unsaved changes in it, or when the CA Embeditor is open " +
                    "over it - ask the developer to save/close it, then retry. An embeditor open on a DIFFERENT " +
                    "procedure is never touched: the call aborts and asks you to close it. " +
                    "If ANY line_number is not a current embed-slot start, NOTHING is written. The procedure is opened, " +
                    "written, saved and closed automatically — do NOT wrap this in open_procedure_embed / " +
                    "save_and_close_embeditor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "procedure_name", "Name of the procedure to edit." },
                    { "edits", "JSON array of edits: [{\"line_number\":123,\"code\":\"...full slot code...\\n\"}]. " +
                               "line_number = 1-based «E:N» slot start; code = complete replacement for that slot." }
                }, new[] { "procedure_name", "edits" }),
                RequiresUiThread = true,
                // Whole open->write->save->close round-trip on one UI-thread call — see
                // EmbedRoundTripTimeoutSeconds.
                UiTimeoutSeconds = EmbedRoundTripTimeoutSeconds,
                Handler = args =>
                {
                    string proc = McpJsonRpc.GetString(args, "procedure_name");
                    if (string.IsNullOrWhiteSpace(proc)) return "Error: procedure_name is required.";
                    string editsJson = McpJsonRpc.GetString(args, "edits");
                    if (string.IsNullOrWhiteSpace(editsJson))
                        return "Error: edits is required (JSON array of {line_number, code}).";

                    var parsed = new List<KeyValuePair<int, string>>();
                    try
                    {
                        var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                        var arr = ser.DeserializeObject(editsJson) as object[];
                        if (arr == null) return "Error: edits must be a JSON array of {line_number, code}.";
                        foreach (var item in arr)
                        {
                            var d = item as Dictionary<string, object>;
                            if (d == null) return "Error: each edit must be an object {line_number, code}.";
                            int ln = 0;
                            if (d.ContainsKey("line_number")) int.TryParse(Convert.ToString(d["line_number"]), out ln);
                            if (ln <= 0) return "Error: every edit needs a positive line_number.";
                            string code = (d.ContainsKey("code") && d["code"] != null) ? d["code"].ToString() : "";
                            parsed.Add(new KeyValuePair<int, string>(ln, code));
                        }
                    }
                    catch (Exception ex) { return "Error parsing edits JSON: " + ex.Message; }

                    bool ok;
                    return _appTree.ApplyEmbedLineEdits(proc, parsed, out ok);
                }
            });

            // === TXA Export/Import Tools ===

            Register(new McpTool
            {
                Name = "export_txa",
IdeOnly = true,
                Description = "Export the ENTIRE current Clarion app to a TXA (Text Application) file. This always exports all procedures. To work with individual procedure code, use open_procedure_embed instead. " +
                              "Write the file to a subfolder of the solution that is in .gitignore (e.g. <solution>\\exports\\, not under .claude) " +
                              "so read_file can open it afterwards and it is not committed by accident: %TEMP% is OUTSIDE the file tools' read " +
                              "scope (GH #266) unless the developer adds it to Mcp.AllowedRoots.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path for the output TXA file - in a git-ignored subfolder of the solution (not %TEMP%, not under .claude), so read_file can open it" }
                    },
                    new[] { "path" }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    string path = McpJsonRpc.GetString(args, "path");
                    if (string.IsNullOrEmpty(path))
                        return "Error: path is required";
                    // b8f9431c H1: the #266 path policy, as write_file - BEFORE any I/O (a UNC path is never touched).
                    string refusal = McpPathGate.GatePath("export_txa", path, PathAccess.Write, _workspace, out path);
                    if (refusal != null) return refusal;

                    return _appTree.ExportTxa(path);
                }
            });

            Register(new McpTool
            {
                Name = "import_txa",
IdeOnly = true,
                Description = "Import a TXA (Text Application) file into the currently open Clarion app. Use clash_mode to control what happens when procedure names conflict.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path to the TXA file to import" },
                        { "clash_mode", "How to handle name conflicts: 'rename' (default) auto-renames clashing procedures, 'replace' overwrites existing procedures" }
                    },
                    new[] { "path" }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    string path = McpJsonRpc.GetString(args, "path");
                    if (string.IsNullOrEmpty(path))
                        return "Error: path is required";
                    // b8f9431c H1: the #266 path policy, as read_file - BEFORE any I/O (a UNC path is never touched).
                    string refusal = McpPathGate.GatePath("import_txa", path, PathAccess.Read, _workspace, out path);
                    if (refusal != null) return refusal;

                    string clashMode = McpJsonRpc.GetString(args, "clash_mode");
                    return _appTree.ImportTxa(path, clashMode);
                }
            });

            Register(new McpTool
            {
                Name = "dump_object_api",
IdeOnly = true,
                Description = "DIAGNOSTIC (pure managed reflection, no IDE mutation): navigate the IDE object graph from the " +
                              "App object by a dot-path and dump the target's type, properties (with simple values), fields, and " +
                              "methods. Used to discover the in-memory dictionary object model. Examples: path=\"\" (App itself), " +
                              "path=\"Dictionary\", path=\"Dictionary.Files[0]\".",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Dot-path from the App object (empty = App itself). Segments are property/field/no-arg-getter names; use Name[index] to index a collection." }
                    }),
                RequiresUiThread = true,
                Handler = args => _appTree.DumpObjectApi(McpJsonRpc.GetString(args, "path") ?? "")
            });

            Register(new McpTool
            {
                Name = "dump_appmain_api",
IdeOnly = true,
                Description = "DIAGNOSTIC (read-only reflection): dump the native ApplicationMainWindowControl's managed methods " +
                              "plus the enum values behind GlobalRequest/GlobalResponse. Used to hunt for a clean managed way to " +
                              "switch the app's in-window tab to 'Global Embeds' (which triggers the ABC class read).",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args => _appTree.DumpAppMainControlApi()
            });

            Register(new McpTool
            {
                Name = "warmup_abc",
IdeOnly = true,
                Description = "Force the IDE's lazy ABC class load NOW so the user's first Modern Embeditor open doesn't pay it " +
                              "concurrently with the WebView2 open (the conflict that freezes Clarion). Opens the first procedure's " +
                              "native embeditor (its source generation loads ABC), then cancels + waits for it to fully tear down " +
                              "(pumps DoEvents). No Monaco/WebView2 — that's what keeps it freeze-free. Returns a short diagnostic. " +
                              "Run once with an .app open.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                // The cold ABC load is the slowest open of the session — see
                // EmbedRoundTripTimeoutSeconds.
                UiTimeoutSeconds = EmbedRoundTripTimeoutSeconds,
                Handler = args => _appTree.WarmupAbc()
            });

            // === File System Tools ===

            Register(new McpTool
            {
                Name = "open_file",
IdeOnly = true,
                Description = "Open a file in the Clarion IDE editor and optionally navigate to a specific line number. " +
                              "If 'line' is omitted entirely, the file opens at whatever position the IDE last remembered for it " +
                              "(its own memento/reopen behavior) instead of being forced to line 1.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path to the file to open" },
                        { "line", "Line number to navigate to (optional, 1-based). Omit to leave the IDE's remembered last position untouched." }
                    },
                    new[] { "path" }),
                // fc420c30 safety: off the UI thread so it can wait (bounded) until the file IS the active editor and its
                // CA Editor is ready. It used to return "Opened" while the previous file was still active, and the next
                // write would have landed in that file (live, combined-1005b).
                RequiresUiThread = false,
                Handler = args =>
                {
                    string path = McpJsonRpc.GetString(args, "path");
                    if (string.IsNullOrEmpty(path))
                        return "Error: path is required";
                    // b8f9431c H1: the #266 path policy, as read_file (get_active_file then returns the content), BEFORE
                    // File.Exists: a UNC path is never touched (that would send this user's NTLM credentials to the host).
                    // N6: from here on only the GATED canonical path is used (checked, opened, waited for): the caller's
                    // own spelling is never handed to the IDE, so what opens is exactly what the policy judged.
                    string gatedPath;
                    string refusal = McpPathGate.GatePath("open_file", path, PathAccess.Read, _workspace, out gatedPath);
                    if (refusal != null) return refusal;
                    path = gatedPath;
                    if (!File.Exists(path))
                        return "Error: file not found: " + path;

                    bool lineProvided = args != null && args.ContainsKey("line") && args["line"] != null;
                    int line = McpJsonRpc.GetInt(args, "line", 1);
                    return EditorRouter.OpenAndWait(path, () =>
                    {
                        if (!lineProvided)
                        {
                            _editorService.OpenFileOnly(path);
                            return "Opened " + path;
                        }
                        _editorService.NavigateToFileAndLine(path, line);
                        return "Opened " + path + " at line " + line;
                    }, () => _editorService.ActivateOpenFile(path));
                }
            });

            // open_solution and close_solution removed — opening/closing solutions from
            // the assistant can break the IDE. The developer manages solutions manually.

            // open_dictionary removed — opening dictionaries from the assistant can
            // interfere with the IDE. The developer opens dictionaries manually.

            Register(new McpTool
            {
                Name = "export_dctx",
IdeOnly = true,
                Description = "Export the currently open Clarion data dictionary to a .dctx text file. The dictionary must be open in the IDE (use open_dictionary first). The .dctx format is a human-readable text representation of the dictionary. " +
                              "Leave path empty, or write the file to a subfolder of the solution that is in .gitignore (e.g. <solution>\\exports\\, " +
                              "not under .claude), so read_file can open it afterwards and it is not committed by accident: the default (the .dct's " +
                              "own folder) is inside that scope when the dictionary lives in the solution. " +
                              "%TEMP% is OUTSIDE the file tools' read scope (GH #266) unless the developer adds it to Mcp.AllowedRoots.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path for the output .dctx file (optional — defaults to same folder as the .dct with .dctx extension). Keep it in a git-ignored subfolder of the solution (not %TEMP%, not under .claude), so read_file can open it." }
                    }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    // b8f9431c H1: a caller-named path goes through the #266 path policy (as write_file) before anything
                    // else; the default beside the .dct is gated below once it is known.
                    string outPath = McpJsonRpc.GetString(args, "path", "");
                    if (!string.IsNullOrEmpty(outPath))
                    {
                        string callerRefusal = McpPathGate.GatePath("export_dctx", outPath, PathAccess.Write, _workspace, out outPath);
                        if (callerRefusal != null) return callerRefusal;
                    }

                    var dct = FindOpenDictionary();
                    if (dct == null)
                        return "Error: no dictionary is open in the IDE. Use open_dictionary first.";

                    var fileNameProp = dct.GetType().GetProperty("FileName",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    string dctPath = fileNameProp != null ? fileNameProp.GetValue(dct, null) as string : null;
                    if (string.IsNullOrEmpty(outPath))
                    {
                        if (string.IsNullOrEmpty(dctPath))
                            return "Error: could not determine dictionary path and no output path provided";
                        outPath = Path.ChangeExtension(dctPath, ".dctx");
                        // The default is gated too (a dictionary outside the solution folder is in a read-only root:
                        // pass a path in the solution then).
                        string refusal = McpPathGate.GatePath("export_dctx", outPath, PathAccess.Write, _workspace, out outPath);
                        if (refusal != null) return refusal;
                    }

                    // Call ExportToText(string destination, bool quiet, out string errorMessage)
                    var method = dct.GetType().GetMethod("ExportToText",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (method == null)
                        return "Error: ExportToText method not found on dictionary object";

                    var methodParams = new object[] { outPath, true, null };
                    bool success = (bool)method.Invoke(dct, methodParams);
                    string errorMsg = methodParams[2] as string;

                    if (success)
                        return "Dictionary exported to: " + outPath;
                    else
                        return "Export failed: " + (errorMsg ?? "unknown error");
                }
            });

            Register(new McpTool
            {
                Name = "import_dctx",
IdeOnly = true,
                Description = "Import a .dctx text file into the currently open Clarion data dictionary. The dictionary must be open in the IDE (use open_dictionary first). WARNING: This modifies the dictionary — changes must be saved manually.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path to the .dctx file to import" }
                    },
                    new[] { "path" }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    string importPath = McpJsonRpc.GetString(args, "path");
                    if (string.IsNullOrEmpty(importPath))
                        return "Error: path is required";
                    // b8f9431c H1: the #266 path policy, as read_file - first, BEFORE File.Exists (a UNC path is never touched).
                    string refusal = McpPathGate.GatePath("import_dctx", importPath, PathAccess.Read, _workspace, out importPath);
                    if (refusal != null) return refusal;

                    var dct = FindOpenDictionary();
                    if (dct == null)
                        return "Error: no dictionary is open in the IDE. Use open_dictionary first.";
                    if (!File.Exists(importPath))
                        return "Error: file not found: " + importPath;

                    // Call ImportFromText(string textFile, out string errorMessage)
                    var method = dct.GetType().GetMethod("ImportFromText",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (method == null)
                        return "Error: ImportFromText method not found on dictionary object";

                    var methodParams = new object[] { importPath, null };
                    bool success = (bool)method.Invoke(dct, methodParams);
                    string errorMsg = methodParams[1] as string;

                    if (success)
                        return "Dictionary imported from: " + importPath + ". Review changes in the Dictionary Editor and save when ready.";
                    else
                        return "Import failed: " + (errorMsg ?? "unknown error");
                }
            });

            // === File System Tools ===

            Register(new McpTool
            {
                Name = "read_file",
                Description = "Read content of a file from disk. Optionally specify start_line and end_line to read a specific line range (1-based, inclusive). " + PathScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path to the file" },
                        { "start_line", "First line to read, 1-based (optional — reads from start if omitted)" },
                        { "end_line", "Last line to read, 1-based inclusive (optional — reads to end if omitted)" }
                    },
                    new[] { "path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string path = McpJsonRpc.GetString(args, "path");
                    // GH #266: the policy BEFORE File.Exists, so a refused path's existence is not disclosed.
                    string refusal = McpPathGate.GatePath("read_file", path, PathAccess.Read, _workspace, out path);
                    if (refusal != null) return refusal;
                    if (!File.Exists(path))
                        return "Error: file not found: " + path;

                    int startLine = McpJsonRpc.GetInt(args, "start_line", 0);
                    int endLine = McpJsonRpc.GetInt(args, "end_line", 0);

                    // Encoding-aware on both branches: this is what the assistant sees when it reads
                    // source, and the no-encoding overload handed it U+FFFD in place of every
                    // high-bit character in a BOM-less cp1252 file (i.e. most Clarion source).
                    if (startLine > 0 || endLine > 0)
                    {
                        var allLines = EncodingHelper.ReadAllLines(path, out _);
                        int from = Math.Max(1, startLine) - 1; // convert to 0-based
                        int to = endLine > 0 ? Math.Min(endLine, allLines.Length) : allLines.Length;
                        var sb = new System.Text.StringBuilder();
                        for (int i = from; i < to; i++)
                        {
                            sb.AppendLine((i + 1).ToString().PadLeft(5) + "  " + allLines[i]);
                        }
                        return sb.ToString();
                    }

                    return EncodingHelper.ReadAllText(path, out _);
                }
            });

            Register(new McpTool
            {
                Name = "write_file",
                Description = "Write content to a file on disk. Creates the file if it doesn't exist, overwrites if it does. " +
                              "Clarion source (.clw/.inc/.equ/.int/.trn/.tpw/.tpl) is written with CRLF, no BOM, and in the file's " +
                              "existing encoding (the ANSI code page for a new or all-ASCII file); a character that encoding cannot " +
                              "hold is refused rather than written as '?'. " + OpenTabNote + " " + PathScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path to write to" },
                        { "content", "The content to write" },
                        { OpenTabGuard.OverrideArg, OpenTabOverrideArgNote }
                    },
                    new[] { "path", "content" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string path = McpJsonRpc.GetString(args, "path");
                    string content = McpJsonRpc.GetString(args, "content", "");
                    string asked = path;   // GH #205: the caller's spelling, which the IDE also matches tabs against
                    string refusal = McpPathGate.GatePath("write_file", path, PathAccess.Write, _workspace, out path);
                    if (refusal != null) return refusal;
                    // GH #205: never underneath a native editor tab's stale buffer. OpenTabGuard asks the IDE first:
                    // a tab with unsaved changes refuses (nothing written, not even the folder); a clean one is
                    // reloaded after the write; the result says what happened to any open tab.
                    string target = path;
                    return OpenTabGuard.Run(target, asked, OpenTabGuard.ParseFlag(args, OpenTabGuard.OverrideArg), () =>
                    {
                        string dir = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                            Directory.CreateDirectory(dir);
                        // Clarion source (.clw/.inc/.equ/.int/.trn/.tpw/.tpl) is forced to CRLF, no
                        // BOM, and the file's own encoding, so LF-only / BOM content can't reach the
                        // Clarion compiler (issue #34) and an ANSI file stays ANSI (GH #203).
                        Encoding written;
                        try { written = ClarionSourceText.WriteFile(target, content); }
                        catch (ClarionEncodingException ex) { return "Error: " + ex.Message; }
                        string crlfNote = written != null ? ", CRLF/no-BOM, " + written.WebName : "";
                        return "File written: " + target + " (" + content.Length + " chars" + crlfNote + ")";
                    });
                }
            });

            Register(new McpTool
            {
                Name = "append_to_file",
                Description = "Append text to the end of an existing file, on a new line. A line break (CRLF) is inserted first only if the file is non-empty and does not already end with one; an empty file gets no leading break. Clarion source (.clw/.inc/...) keeps its own encoding and CRLF endings, no BOM. " + OpenTabNote + " " + PathScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Absolute path to the file" },
                        { "text", "Text to append" },
                        { OpenTabGuard.OverrideArg, OpenTabOverrideArgNote }
                    },
                    new[] { "path", "text" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string path = McpJsonRpc.GetString(args, "path");
                    string text = McpJsonRpc.GetString(args, "text", "");
                    string asked = path;   // GH #205: the caller's spelling, which the IDE also matches tabs against
                    string refusal = McpPathGate.GatePath("append_to_file", path, PathAccess.Write, _workspace, out path);
                    if (refusal != null) return refusal;
                    if (!File.Exists(path))
                        return "Error: file not found: " + path;
                    // Appends DIRECTLY rather than through IEditorService. That indirection made
                    // this tool look IDE-coupled and it was withheld from the standalone server
                    // for a whole release cycle — but EditorService.AppendTextToFile is a bare
                    // file append (now ClarionSourceText.AppendFile, the same call as below) that
                    // never consults the editor, the open buffer, or
                    // anything else in the IDE. It was filed on the editor service, not dependent
                    // on it. Same bytes, same behaviour in the addin, minus a coupling that was
                    // never real. (EditorService keeps the method; ClassHelperControl uses it.)
                    //
                    // Appended Clarion source is CRLF-normalized (issue #34) and encoded in the
                    // file's own encoding (GH #203): UTF-8 appended onto an ANSI file leaves one
                    // file in two encodings. Other files are appended exactly as before.
                    //
                    // GH #205: the same open-tab guard as write_file (refuse under a dirty native tab, reload a clean one).
                    string target = path;
                    return OpenTabGuard.Run(target, asked, OpenTabGuard.ParseFlag(args, OpenTabGuard.OverrideArg), () =>
                    {
                        try
                        {
                            ClarionSourceText.AppendFile(target, text);
                            return "Text appended to " + target;
                        }
                        catch (Exception ex)
                        {
                            return "Error: " + ex.Message;
                        }
                    });
                }
            });

            Register(new McpTool
            {
                Name = "list_directory",
                Description = "List files in a directory with an optional search pattern (e.g., '*.inc'). " + PathScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "path", "Directory path to list" },
                        { "pattern", "Search pattern (optional, default: *)" }
                    },
                    new[] { "path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string path = McpJsonRpc.GetString(args, "path");
                    string pattern = McpJsonRpc.GetString(args, "pattern", "*");
                    if (string.IsNullOrEmpty(pattern)) pattern = "*";
                    // A pattern is a file NAME pattern: no separators, no "..", no drive - it must not reach outside path.
                    if (pattern.IndexOf('\\') >= 0 || pattern.IndexOf('/') >= 0 || pattern.Contains("..") || pattern.IndexOf(':') >= 0)
                        return "Error: list_directory pattern must be a file-name pattern such as '*.inc' (no path separators, '..' or ':').";
                    McpPathPolicy policy;
                    string refusal = McpPathGate.GatePath("list_directory", path, PathAccess.Read, _workspace, out path, out policy);
                    if (refusal != null) return refusal;
                    if (!Directory.Exists(path))
                        return "Error: directory not found: " + path;
                    // Entries a deny rule covers (e.g. settings.txt in CA's data folder) are left out of the listing.
                    var files = Directory.GetFiles(path, pattern)
                        .Where(f => policy.CheckLexical(f, PathAccess.Read).Allowed);
                    return string.Join("\n", files.Select(f => Path.GetFileName(f)));
                }
            });

            Register(new McpTool
            {
                Name = "get_project_source_files",
                Description = "List all source files (.clw, .inc) in the current solution with their absolute paths. " +
                    "Returns files grouped by project. Use this to resolve procedure module names (e.g. 'Main001.clw') " +
                    "to absolute paths for lsp_diagnostics, lsp_definition, and other LSP tools that require file_path.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string slnPath = _workspace?.CurrentSolutionPath;
                    if (string.IsNullOrEmpty(slnPath) || !File.Exists(slnPath))
                        return "Error: No solution loaded." + NoSolutionSuffix();

                    var slnParser = new ClarionCodeGraph.Parsing.SolutionParser();
                    var projParser = new ClarionCodeGraph.Parsing.ProjectParser();
                    var resolver = new ClarionCodeGraph.Parsing.SourceResolver();
                    var projects = slnParser.Parse(slnPath);

                    // Build RED search paths for external file resolution
                    var redSearchPaths = new List<string>();
                    var redFile = _workspace.RedFile;
                    if (redFile != null)
                    {
                        var clwPaths = redFile.GetSearchPaths(".clw");
                        if (clwPaths != null) redSearchPaths.AddRange(clwPaths);
                        var incPaths = redFile.GetSearchPaths(".inc");
                        if (incPaths != null)
                        {
                            foreach (var p in incPaths)
                                if (!redSearchPaths.Contains(p)) redSearchPaths.Add(p);
                        }
                    }

                    var result = new List<Dictionary<string, object>>();
                    foreach (var proj in projects)
                    {
                        if (!File.Exists(proj.CwprojPath)) continue;

                        string projectDir = Path.GetDirectoryName(proj.CwprojPath);
                        var projResult = projParser.Parse(proj.CwprojPath);
                        var resolved = resolver.Resolve(projectDir, projResult.SourceFiles);
                        var files = new List<Dictionary<string, string>>();

                        foreach (var rf in resolved)
                        {
                            string absPath = rf.FullPath;

                            // If SourceResolver didn't find it, try RED search paths
                            if (!rf.Found)
                            {
                                foreach (var searchDir in redSearchPaths)
                                {
                                    string candidate = Path.Combine(searchDir, rf.FileName);
                                    if (File.Exists(candidate))
                                    {
                                        absPath = Path.GetFullPath(candidate);
                                        break;
                                    }
                                }
                            }

                            files.Add(new Dictionary<string, string>
                            {
                                { "name", rf.FileName },
                                { "path", absPath ?? Path.Combine(projectDir, rf.FileName) },
                                { "exists", (absPath != null && File.Exists(absPath)).ToString().ToLower() }
                            });
                        }

                        result.Add(new Dictionary<string, object>
                        {
                            { "project", proj.Name },
                            { "cwproj", proj.CwprojPath },
                            { "files", files }
                        });
                    }

                    return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(result);
                }
            });

            // === Clarion Class Intelligence Tools ===

            Register(new McpTool
            {
                Name = "analyze_class",
                Description = "Parse CLASS definitions from a Clarion .inc file. Returns class names, methods (with signatures), data members, and module file references.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Path to the .inc file to analyze" }
                    },
                    new[] { "file_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    if (!File.Exists(filePath))
                        return "Error: file not found: " + filePath;

                    var classes = _parser.ParseIncFile(filePath);
                    if (classes.Count == 0)
                        return "No CLASS definitions found in " + filePath;

                    var results = new List<Dictionary<string, object>>();
                    foreach (var cls in classes)
                    {
                        results.Add(new Dictionary<string, object>
                        {
                            { "className", cls.ClassName },
                            { "parentClass", cls.ParentClass ?? "" },
                            { "moduleFile", cls.ModuleFile },
                            { "methodCount", cls.Methods.Count },
                            { "methods", cls.Methods.Select(m => new Dictionary<string, object>
                                {
                                    { "name", m.Name },
                                    { "signature", m.FullSignature },
                                    { "params", m.Params },
                                    { "returnType", m.ReturnType },
                                    { "attributes", m.Attributes },
                                    { "line", m.LineNumber }
                                }).ToList()
                            },
                            { "dataMembers", cls.DataMembers }
                        });
                    }
                    return results;
                }
            });

            Register(new McpTool
            {
                Name = "sync_check",
                Description = "Compare method declarations in a .inc file with implementations in the paired .clw file. Reports missing implementations and orphaned methods.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "inc_path", "Path to the .inc file" },
                        { "clw_path", "Path to the .clw file (optional — auto-detected from .inc if omitted)" },
                        { "class_name", "Specific class name to check (optional — checks first class if omitted)" }
                    },
                    new[] { "inc_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string incPath = McpJsonRpc.GetString(args, "inc_path");
                    string clwPath = McpJsonRpc.GetString(args, "clw_path");
                    string className = McpJsonRpc.GetString(args, "class_name");

                    if (!File.Exists(incPath))
                        return "Error: .inc file not found: " + incPath;

                    if (string.IsNullOrEmpty(clwPath))
                    {
                        var classes = _parser.ParseIncFile(incPath);
                        if (classes.Count > 0)
                            clwPath = _parser.ResolveClwPath(incPath, classes[0]);
                    }

                    if (string.IsNullOrEmpty(clwPath) || !File.Exists(clwPath))
                        return "Error: .clw file not found. Specify clw_path explicitly.";

                    var result = _parser.CompareIncWithClw(incPath, clwPath, className);

                    return new Dictionary<string, object>
                    {
                        { "className", result.ClassName },
                        { "isInSync", result.IsInSync },
                        { "implementedCount", result.ImplementedMethods.Count },
                        { "missingCount", result.MissingImplementations.Count },
                        { "orphanedCount", result.OrphanedImplementations.Count },
                        { "missing", result.MissingImplementations.Select(m => m.Name + " " + m.FullSignature).ToList() },
                        { "orphaned", result.OrphanedImplementations.Select(m => m.ClassName + "." + m.MethodName + " (line " + (m.LineNumber + 1) + ")").ToList() }
                    };
                }
            });

            Register(new McpTool
            {
                Name = "generate_stubs",
                Description = "Generate method implementation stubs for methods declared in .inc but missing from .clw. Returns the stub text (does NOT write to file — use write_file or append_to_file for that).",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "inc_path", "Path to the .inc file" },
                        { "clw_path", "Path to the .clw file (optional — auto-detected)" },
                        { "class_name", "Specific class name (optional)" }
                    },
                    new[] { "inc_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string incPath = McpJsonRpc.GetString(args, "inc_path");
                    string clwPath = McpJsonRpc.GetString(args, "clw_path");
                    string className = McpJsonRpc.GetString(args, "class_name");

                    if (!File.Exists(incPath))
                        return "Error: .inc file not found: " + incPath;

                    var classes = _parser.ParseIncFile(incPath);
                    if (classes.Count == 0)
                        return "Error: no CLASS found in " + incPath;

                    if (string.IsNullOrEmpty(clwPath))
                        clwPath = _parser.ResolveClwPath(incPath, classes[0]);

                    if (string.IsNullOrEmpty(clwPath))
                        return "Error: cannot resolve .clw path";

                    var syncResult = _parser.CompareIncWithClw(incPath, clwPath, className);
                    if (syncResult.MissingImplementations.Count == 0)
                        return "All methods are already implemented. Nothing to generate.";

                    string stubs = _parser.GenerateAllMissingStubs(syncResult);
                    return new Dictionary<string, object>
                    {
                        { "className", syncResult.ClassName },
                        { "missingCount", syncResult.MissingImplementations.Count },
                        { "clwPath", clwPath },
                        { "stubs", stubs }
                    };
                }
            });

            Register(new McpTool
            {
                Name = "generate_clw",
                Description = "Generate a complete .clw implementation file for a class defined in a .inc file. Returns the full file content with MEMBER, INCLUDE, MAP, and all method stubs.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "inc_path", "Path to the .inc file" },
                        { "class_name", "Specific class name (optional — uses first class if omitted)" }
                    },
                    new[] { "inc_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string incPath = McpJsonRpc.GetString(args, "inc_path");
                    string className = McpJsonRpc.GetString(args, "class_name");

                    if (!File.Exists(incPath))
                        return "Error: .inc file not found: " + incPath;

                    var classes = _parser.ParseIncFile(incPath);
                    if (classes.Count == 0)
                        return "Error: no CLASS found in " + incPath;

                    var classDef = string.IsNullOrEmpty(className)
                        ? classes[0]
                        : classes.FirstOrDefault(c => c.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase)) ?? classes[0];

                    string content = _parser.GenerateClwFile(classDef);
                    string suggestedPath = _parser.ResolveClwPath(incPath, classDef);

                    return new Dictionary<string, object>
                    {
                        { "className", classDef.ClassName },
                        { "suggestedPath", suggestedPath },
                        { "methodCount", classDef.Methods.Count },
                        { "content", content }
                    };
                }
            });

            // === CodeGraph Database Tools ===

            Register(new McpTool
            {
                Name = "index_codegraph",
                Description = "Index a Clarion solution into a CodeGraph database. Parses all .clw/.inc files and builds a symbol/relationship graph for cross-file queries, impact analysis, and dead code detection. Run this when you first open a solution or after code changes. Streams live progress (weighted % + current file) when the client supports progress notifications.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "sln_path?", "Path to .sln file (auto-detected from current solution if omitted)" },
                    { "incremental?", "Only re-index changed projects (default: true). A database built by an older indexer (below the current feature level) or a new one gets a full index instead, and the result's Mode line says so" }
                }),
                RequiresUiThread = false,
                Handler = args => ExecuteIndexCodeGraph(args, null),
                // With a progressToken the same run streams notifications/progress —
                // weighted % + current file — instead of being silent for the whole
                // index (ticket 0d788f8b).
                StreamingHandler = (args, onProgress) => ExecuteIndexCodeGraph(args, onProgress)
            });

            Register(new McpTool
            {
                Name = "query_codegraph",
                Description = @"Run a read-only SQL query against the Clarion CodeGraph database. The database indexes an entire Clarion solution with these tables:

SYMBOL IDs ARE NOT STABLE ACROSS A RE-INDEX. Do not cache an id, or any from_id/to_id, across an
index_solution or index_codegraph call. A re-index deletes every row and re-inserts; the id column
is AUTOINCREMENT, so ids never restart - a measured re-index of an unchanged solution produced
byte-identical rows whose ids had all shifted by exactly +16631. Resolve by NAME and file_path if
anything may re-index between your queries. (This is the safer of the two possible behaviours and
is deliberate: a stale id now matches NOTHING, which you can detect, instead of silently matching
whatever unrelated symbol inherited that number.)

TABLES:
- projects (id, name, guid, cwproj_path, output_type, sln_path)
  - CONTAINS A SYNTHETIC ROW: '__Libraries__' (output_type 'Library', empty cwproj_path) owns the
    headers pulled in through the .red redirection paths. index_solution reports the real project
    count and excludes it, so 'SELECT COUNT(*) FROM projects' will exceed that number by one, and
    any per-project aggregate silently includes it. Filter it out unless you mean to count library
    symbols as a project's own.
- symbols (id, name, type, file_path, line_number, project_id, params, return_type, parent_name, member_of, scope, source_preview, decl_kind)
  - type values: 'procedure', 'function', 'class', 'interface', 'routine', 'variable', 'include', 'module', 'program'
  - scope values: 'global' (PROGRAM-file data + MAP declarations), 'module', 'local', 'class', 'parameter'
  - decl_kind values: 'prototype' (MAP or CLASS-body declaration), 'implementation' (parsed body), 'external' (variable with EXTERNAL — declared here, owned elsewhere), NULL (unclassified/plain)
  - source_preview: the declaration/definition line itself — results self-explain without opening the file
- relationships (id, from_id, to_id, type, file_path, line_number, ambiguous)
  - type values: 'calls', 'do' (routine calls), 'inherits', 'implements', 'references', 'uses_type'
  - ambiguous=1: resolution had multiple equal-rank candidates (same-name call overloads, or a references edge re-pointed to one of several same-named global owners) and picked deterministically — treat the target as one of several
- project_dependencies (project_id, depends_on_id)
- indexed_files (project_id, file_name, resolved_path, outcome, symbol_count, pass) — per-file audit of the last index run
- index_metadata (key, value)

COMMON QUERIES:
- Find symbol: SELECT name, file_path, line_number, source_preview FROM symbols WHERE name LIKE '%search%' AND type IN ('procedure','function','class')
- Who calls X: SELECT s.name, r.file_path, r.line_number FROM relationships r JOIN symbols s ON r.from_id = s.id WHERE r.to_id = (SELECT id FROM symbols WHERE name = 'X' AND decl_kind = 'implementation') AND r.type = 'calls'
- What does X call: SELECT s.name FROM relationships r JOIN symbols s ON r.to_id = s.id WHERE r.from_id = (SELECT id FROM symbols WHERE name = 'X') AND r.type = 'calls'
- Owning declaration of a global (vs its EXTERNAL imports): SELECT file_path, line_number, source_preview FROM symbols WHERE name = 'PRE:Name' AND scope = 'global' AND (decl_kind IS NULL OR decl_kind <> 'external')
- Dead code (a REVIEW QUEUE, never a delete list): SELECT name, file_path FROM symbols WHERE type IN ('procedure','function') AND decl_kind = 'implementation' AND id NOT IN (SELECT to_id FROM relationships WHERE type IN ('calls','do'))
  (Four caveats, each measured on a 27-app production solution where the raw query returned 30,520 rows, at least a third of them live. DUPLICATE COPIES: template generation duplicates same-named implementations per app and calls resolve to the caller's own copy — group by name and drop names where ANY copy has edges (33% of raw rows). AMBIGUOUS CONTAMINATION: when any call edge targeting that NAME has ambiguous=1, a zero on one copy is not evidence — report as 'uncertain', not dead. ONE SOLUTION PER DB: code exported to other solutions (separate .codegraph.db files) shows zero incoming here with no warning. GENERATED .clw REGENERATES: deletion happens in the .app procedure tree, not the .clw. And NEVER filter dead code on scope='global' — those are MAP PROTOTYPES. A prototype WITH an implementation never receives call edges; calls land on the implementation. The exception is deliberate: a prototype with NO body in the solution — WinAPI/external DLL declarations like CloseHandle — receives its callers' edges directly, so those edges are correct, not a bug. The old scope='global' recipe returned 98.7% false positives.)
- Class hierarchy: SELECT name, parent_name, file_path FROM symbols WHERE type = 'class'",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "sql", "SQL SELECT query to run (read-only)" },
                        { "db_path", "Path to .codegraph.db file (optional - auto-detected from open solution if omitted)" }
                    },
                    new[] { "sql" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string sql = McpJsonRpc.GetString(args, "sql");
                    string dbPath = McpJsonRpc.GetString(args, "db_path");

                    if (string.IsNullOrEmpty(sql))
                        return "Error: sql parameter is required";

                    // Safety: only allow SELECT queries
                    string trimmed = sql.TrimStart();
                    if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                        && !trimmed.StartsWith("WITH", StringComparison.OrdinalIgnoreCase)
                        && !trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
                        return "Error: only SELECT/WITH/PRAGMA queries are allowed (read-only)";

                    // Find the database. A db_path the caller names is judged by the same path policy as read_file
                    // before File.Exists or SQLite touches it (on a UNC path that is already an SMB connection).
                    if (string.IsNullOrEmpty(dbPath))
                        dbPath = FindCodeGraphDb();
                    else
                    {
                        string refusal = McpPathGate.GatePath("query_codegraph", dbPath, PathAccess.Read, _workspace, out dbPath);
                        if (refusal != null) return refusal;
                    }

                    if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath))
                        return "Error: CodeGraph database not found. Specify db_path or ensure a .codegraph.db exists next to the open solution." + NoSolutionSuffix();

                    return ExecuteCodeGraphQuery(dbPath, sql);
                }
            });

            Register(new McpTool
            {
                Name = "list_codegraph_databases",
                Description = "List available CodeGraph databases (.codegraph.db files) that have been indexed, each with the indexer "
                    + "version and feature level that built it; one marked STALE predates the current indexer's features and should be re-indexed.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var results = new List<string>();
                    // Search from the current solution directory (if one is open)
                    if (_workspace != null)
                    {
                        string slnPath = _workspace.CurrentSolutionPath;
                        if (!string.IsNullOrEmpty(slnPath))
                        {
                            string slnDir = Path.GetDirectoryName(slnPath);
                            if (Directory.Exists(slnDir))
                            {
                                try
                                {
                                    foreach (string file in Directory.GetFiles(slnDir, "*.codegraph.db", SearchOption.AllDirectories))
                                        results.Add(file);
                                }
                                catch { }
                            }
                        }
                    }
                    string libDb = LibraryIndexer.GetDefaultDbPath();
                    if (File.Exists(libDb) && !results.Contains(libDb))
                        results.Insert(0, libDb);

                    if (results.Count == 0)
                        return "No CodeGraph databases found. Run the CodeGraph indexer on a Clarion solution first.";
                    // Which indexer built each one (read-only), so an index from before a feature level - e.g.
                    // without CLASS MODULE/LINK files or INCLUDEd global data - is visibly stale.
                    var lines = new List<string>();
                    foreach (string db in results)
                        lines.Add(db + "  [" + (string.Equals(db, libDb, StringComparison.OrdinalIgnoreCase)
                            ? "Clarion library index (built by LibraryIndexer, not the solution indexer)"
                            : ClarionCodeGraph.Graph.CodeGraphIndexer.DescribeDatabase(db)) + "]");
                    return string.Join("\n", lines);
                }
            });

            Register(new McpTool
            {
                Name = "get_solution_info",
                Description = "Get the currently selected Clarion solution, the Clarion version its BUILD uses (versionName, clarionRoot - "
                    + "Build > Set Clarion Version can make this a different Clarion from the IDE's own install), the active .red "
                    + "(activeRedFile), the IDE's active build configuration for it (buildConfiguration), its search paths for .clw, "
                    + ".inc and templates (clwSearchPaths, incSearchPaths, tplSearchPaths; tplAbsoluteSearchPaths anchors relative "
                    + "entries at baseDir), and CodeGraph database status. "
                    + "solutionSource says where the solution came from: 'ide-live' (the solution open in the IDE now - "
                    + "this tab follows it), 'launch-arg' (--solution; the IDE has published none) or 'none'; after a "
                    + "switch, switchedFrom names the solution it replaced. "
                    + "Take the Clarion root and .red from here, never from memory.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = true,
                Handler = args =>
                {
                    if (_workspace == null)
                        return "Error: chat control not initialized";

                    // 9e1bd280: WHERE THE SOLUTION CAME FROM. The standalone follows the IDE (ide-live), falls back to
                    // its --solution while the IDE has published nothing (launch-arg), and says none when the IDE
                    // closed it. One snapshot, so the path, its source and the switch are read together - and (run 1)
                    // the database, version and .red below come from that SAME snapshot, never a second read: a switch
                    // mid-call answered for two solutions at once.
                    var snap = SnapshotSolution(false);
                    SolutionSourceSnapshot source = snap.Source;
                    if (source != null && source.Source == SolutionSourceSnapshot.None)
                    {
                        var none = new Dictionary<string, object>
                        {
                            { "solutionPath", "(none open)" },
                            { "solutionSource", source.Source },
                            { "solutionSourceNote", source.Note },
                            { "isIndexed", false },
                            { "lastIndexed", "(never)" },
                            { "note", "No solution is open in the IDE, so the solution tools (CodeGraph, build, .red) have "
                                + "nothing to work on. Open one in the IDE; this tab follows it." }
                        };
                        AddSwitch(none, source);
                        return none;
                    }

                    // Check the live IDE state first — the cached path may be stale
                    string ideSlnPath = source != null ? source.Path : _workspace.GetHostOpenSolutionPath();
                    string slnPath = !string.IsNullOrEmpty(ideSlnPath) ? ideSlnPath : snap.SolutionPath;

                    // If nothing is open in the IDE and we only have a cached path, report no solution - with the
                    // same field names as the follower's "none" above (9e1bd280 run 1): switchedFrom, not a
                    // second name for the solution it had.
                    if (string.IsNullOrEmpty(ideSlnPath) && !string.IsNullOrEmpty(slnPath))
                    {
                        return new Dictionary<string, object>
                        {
                            { "solutionPath", "(none open)" },
                            { "solutionSource", SolutionSourceSnapshot.None },
                            { "switchedFrom", slnPath },
                            { "isIndexed", false },
                            { "lastIndexed", "(never)" },
                            { "note", "No solution is currently open in the IDE. switchedFrom is the most recently selected solution." }
                        };
                    }

                    string dbPath = snap.DbPath;
                    bool hasDb = !string.IsNullOrEmpty(dbPath) && File.Exists(dbPath);
                    var vConfig = snap.Version;

                    var result = new Dictionary<string, object>
                    {
                        { "solutionPath", slnPath ?? "(none selected)" },
                        { "databasePath", dbPath ?? "(none)" },
                        { "isIndexed", hasDb },
                        { "lastIndexed", hasDb ? File.GetLastWriteTime(dbPath).ToString("yyyy-MM-dd HH:mm:ss") : "(never)" }
                    };
                    // In the addin the solution IS the IDE's (ideSlnPath came from it): ide-live too.
                    result["solutionSource"] = source != null ? source.Source
                        : (!string.IsNullOrEmpty(ideSlnPath) ? SolutionSourceSnapshot.IdeLive : SolutionSourceSnapshot.None);
                    if (source != null)
                    {
                        result["solutionSourceNote"] = source.Note;
                        AddSwitch(result, source);
                    }

                    // Which tier chose the version, or why there is none (GH #247) — read after CurrentVersionConfig,
                    // which is what fills it in.
                    // 0ce0b5e2: the addin says it too - there the IDE's own Build > Set Clarion Version decides.
                    string versionNote = snap.VersionNote;
                    if (!string.IsNullOrEmpty(versionNote))
                        result["versionNote"] = versionNote;
                    string versionWarning = SolutionVersionResolver.ProjectVersionWarning(slnPath, vConfig);
                    if (versionWarning != null)
                        result["versionWarning"] = versionWarning;
                    // e1df6c2e (GH #244): WHICH ClarionProperties.xml the version's macros and paths came from, and
                    // why that settings folder (a /ConfigDir one, or the default). Every Clarion's file carries a copy
                    // of every version's entry, so the version name alone does not say what was read.
                    if (vConfig != null && !string.IsNullOrEmpty(vConfig.SourcePropertiesXml))
                        result["settingsFile"] = vConfig.SourcePropertiesXml;
                    if (!string.IsNullOrEmpty(snap.SettingsNote))
                        result["settingsChosenBy"] = snap.SettingsNote;
                    // ...and, under the plugin launcher, why THIS server (which Clarion's install) was started.
                    var launch = _workspace as IServerLaunchInfo;
                    string launchNote = launch != null ? launch.ServerChosenBy : null;
                    if (!string.IsNullOrEmpty(launchNote))
                        result["serverChosenBy"] = launchNote;

                    if (vConfig != null)
                    {
                        result["versionName"] = vConfig.Name ?? "";
                        result["clarionRoot"] = vConfig.RootPath ?? "";
                        result["binPath"] = vConfig.BinPath ?? "";
                        result["redFilePath"] = vConfig.RedFilePath ?? "";
                        result["redFileName"] = vConfig.RedFileName ?? "";
                        if (vConfig.Macros != null && vConfig.Macros.Count > 0)
                            result["macros"] = vConfig.Macros;
                    }

                    var red = snap.Red;
                    if (red != null && red.RedFilePath != null)
                    {
                        result["activeRedFile"] = red.RedFilePath;
                        result["redSections"] = red.Sections.Keys.ToArray();
                        // Include CLW and INC search paths so the AI knows where classes live
                        result["clwSearchPaths"] = red.GetSearchPaths(".clw");
                        result["incSearchPaths"] = red.GetSearchPaths(".inc");
                        // 5a5581e6: and where templates live. Without it the agent searched drives for a .tpl
                        // and found one of 60 stale copies. The same sections and folder resolve_red_path uses,
                        // anchored too, so the list can be Grepped as is.
                        var scope = RedScopeFor(new Dictionary<string, object>(), snap);
                        if (scope.Error == null && scope.Red != null)
                        {
                            var tplPaths = RedResolution.SearchPaths(scope.Red, TemplateExtensions, scope.Sections);
                            result["tplSearchPaths"] = tplPaths;
                            WithAbsolutePaths(result, tplPaths, scope.BaseDir, "tplAbsoluteSearchPaths", "tplUnresolvedEntries");
                            result["tplSections"] = scope.Sections;
                            scope.Describe(result);
                        }
                        // GH #261: the {include}d files followed, and any that could not be.
                        if (red.LoadedFiles.Count > 1)
                            result["redIncludes"] = red.LoadedFiles.Skip(1).ToArray();
                        if (red.SkippedIncludes.Count > 0)
                            result["redSkippedIncludes"] = red.SkippedIncludes.ToArray();
                    }

                    // GH #266 (adversary HIGH): when the file tools cannot use the solution's own folder (a network
                    // drive or share, or a folder holding the profile), say so here rather than let every read fail.
                    try
                    {
                        var policy = McpPathGate.BuildPolicy(_workspace);
                        if (policy.SolutionNote != null) result["pathPolicy"] = policy.SolutionNote;
                        if (policy.SkippedRoots.Count > 0) result["pathPolicySkippedRoots"] = policy.SkippedRoots.ToArray();
                    }
                    catch (Exception ex) { result["pathPolicy"] = "the path policy could not be evaluated: " + ex.Message; }

                    return result;
                }
            });

            Register(new McpTool
            {
                Name = "resolve_red_path",
                Description = "Resolve ANY file the Clarion compiler or template engine finds - templates (.tpl, .tpw), "
                    + ".inc, .clw, .equ, .trn, .lib, .dll, .ico, ... - to its full path through the active .red (redirection) file. "
                    + "Use this before any disk search: stale copies of Clarion files abound on disk, and the .red says which one "
                    + "the build is pointed at. Searches the sections of the build configuration the IDE has active for the solution "
                    + "('<config>32', '<config>', then 'Common'; only 'Common' when that is unknown), in .red order; a match under any "
                    + "OTHER section is listed in 'alsoFoundIn', never chosen. Relative entries are anchored at the project's folder "
                    + "(pass project_name in a multi-project solution; 'baseDir' says which folder was used). Takes a bare file name.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "filename", "The bare file name to resolve, no folder (e.g. 'UltimateSQL.tpl', 'ABUtil.tpw', 'MyClass.inc', 'StringClass.clw', 'equates.clw')" },
                        { "project_name", "The project whose .red and folder apply (its local version-named .red, and its folder for relative entries). Needed in a multi-project solution; a single-project solution uses its project." },
                        { "section", "Search only this .red section (e.g. 'Release32', 'Common') instead of the active configuration's." }
                    },
                    new[] { "filename" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_workspace == null)
                        return "Error: chat control not initialized";

                    string fileName = McpJsonRpc.GetString(args, "filename", "");
                    // 5a5581e6: a bare name only - a rooted or "..\" name would "match" outside the .red's folders.
                    string nameError = RedResolution.LeafNameError(fileName);
                    if (nameError != null)
                        return "Error: " + nameError;

                    var scope = RedScopeFor(args);
                    if (scope.Error != null)
                        return "Error: " + scope.Error;
                    var local = scope.Red != null && scope.Red.RedFilePath != null
                        ? RedResolution.Resolve(scope.Red, fileName, scope.BaseDir, scope.Sections) : null;

                    // The language server resolves as ONE configuration (LspService.LspConfiguration) for the solution
                    // folder. Asked unless a section or project was named; its answer is USED only when the IDE's
                    // configuration is KNOWN to be that one - otherwise it goes to alsoFoundIn (RedResolution.Decide).
                    string lspPath = null, lspSource = null;
                    if (!scope.ExplicitSection && !scope.ExplicitProject)
                    {
                        EnsureLspRunning();
                        if (_lspClient != null && _lspClient.IsRunning)
                        {
                            var hit = _lspClient.FindFile(fileName);
                            object p = null, src = null;
                            if (hit != null) { hit.TryGetValue("path", out p); hit.TryGetValue("source", out src); }
                            lspPath = p as string;
                            lspSource = src as string;
                            if (string.IsNullOrEmpty(lspPath)) lspPath = null;
                        }
                    }

                    if (local == null && lspPath == null)
                        return "Error: no .red file loaded and LSP unavailable. Select a version and solution first." + NoSolutionSuffix();

                    var decision = RedResolution.Decide(local, lspPath, LspService.LspConfiguration, scope.LspMatchesConfiguration);
                    var result = new Dictionary<string, object>
                    {
                        { "filename", fileName },
                        { "found", decision.Path != null },
                        { "searchedSections", scope.Sections },
                        { "resolver", decision.Resolver }
                    };
                    if (decision.Path != null)
                    {
                        result["resolvedPath"] = decision.Path;
                        result["section"] = decision.Section;
                        if (decision.Resolver == "lsp") result["source"] = lspSource ?? "lsp";
                    }
                    scope.Describe(result);
                    AddAlsoFoundIn(result, decision.AlsoFoundIn, decision.Path);
                    if (decision.Path == null && scope.Red != null)
                    {
                        // Not found - say where we looked.
                        var searchPaths = RedResolution.SearchPaths(scope.Red, new[] { Path.GetExtension(fileName) }, scope.Sections);
                        result["searchedPaths"] = searchPaths;
                        WithAbsolutePaths(result, searchPaths, scope.BaseDir, "searchedAbsolutePaths");
                    }
                    return WithVersion(result, decision.Resolver == "lsp", scope.Snap);
                }
            });

            Register(new McpTool
            {
                Name = "get_red_search_paths",
                Description = "Get all search directories for ANY file extension from the active .red file - templates "
                    + "('tpl', 'tpw'), 'inc', 'clw', 'equ', 'trn', 'lib', 'dll', 'ico', ... Use this before any disk search: to search "
                    + "INSIDE Clarion files (e.g. which template writes X), Grep only these directories. The list covers the same "
                    + ".red sections, in the same order, as resolve_red_path (the IDE's active build configuration, then Common; only "
                    + "Common when that is unknown), so the order is precedence. 'absoluteSearchPaths' is the same list with relative "
                    + "entries ('.', '.\\Source') anchored at the project's folder ('baseDir'); 'searchPaths' keeps them as the .red writes "
                    + "them; entries that cannot be anchored (an unexpanded %MACRO%, a drive-relative path) are in 'unresolvedEntries'. "
                    + "Pass project_name in a multi-project solution. When the language server is running and resolves as the same "
                    + "configuration, a project_name lookup returns its paths instead.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "extension", "File extension to look up (e.g. 'tpl', 'tpw', 'clw', 'inc', 'equ', 'lib', 'dll')" },
                        { "section", "Search only this .red section (e.g. 'Release32', 'Common') instead of the active configuration's. Skips the language server." },
                        { "project_name", "The project whose .red and folder apply. Needed in a multi-project solution; also scopes the language server lookup." }
                    },
                    new[] { "extension" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_workspace == null)
                        return "Error: chat control not initialized";

                    string ext = McpJsonRpc.GetString(args, "extension", "");
                    if (string.IsNullOrEmpty(ext))
                        return "Error: extension is required";

                    var scope = RedScopeFor(args);
                    if (scope.Error != null)
                        return "Error: " + scope.Error;
                    string projectName = McpJsonRpc.GetString(args, "project_name", "");

                    // The server's view, when it is the same configuration as the IDE's (or that is unknown).
                    if (!string.IsNullOrEmpty(projectName) && !scope.ExplicitSection && scope.LspMatchesConfiguration)
                    {
                        EnsureLspRunning();
                        if (_lspClient != null && _lspClient.IsRunning)
                        {
                            string normalizedExt = ext.StartsWith(".") ? ext : "." + ext;
                            var serverPaths = _lspClient.GetServerSearchPaths(projectName, normalizedExt);
                            if (serverPaths != null && serverPaths.Count > 0)
                            {
                                var fromLsp = new Dictionary<string, object>
                                {
                                    { "extension", ext },
                                    { "projectName", projectName },
                                    { "searchPaths", serverPaths },
                                    { "resolver", "lsp" },
                                    { "configurationNote", "the language server resolves as configuration '" + LspService.LspConfiguration + "'" }
                                };
                                return WithVersion(WithAbsolutePaths(fromLsp, serverPaths, scope.BaseDir), true);
                            }
                        }
                    }

                    // Local: the same sections, in the same order, as resolve_red_path.
                    if (scope.Red == null || scope.Red.RedFilePath == null)
                        return "Error: no .red file loaded and LSP unavailable. Select a version and solution first." + NoSolutionSuffix();

                    var paths = RedResolution.SearchPaths(scope.Red, new[] { ext }, scope.Sections);
                    var result = new Dictionary<string, object>
                    {
                        { "extension", ext },
                        { "sections", scope.Sections },
                        { "searchPaths", paths },
                        { "redFile", scope.Red.RedFilePath },
                        { "resolver", "redfile" }
                    };
                    scope.Describe(result);
                    return WithVersion(WithAbsolutePaths(result, paths, scope.BaseDir), false, scope.Snap);
                }
            });

            Register(new McpTool
            {
                Name = "index_solution",
                Description = "Index or re-index the currently selected Clarion solution. Creates/updates the CodeGraph database for cross-project code intelligence. With a progress-capable client this call streams live progress (weighted % + current file) and returns the completion stats — a full index of a large solution can run for many minutes, and in the IDE the progress window shows the same run. Without progress support the call returns as soon as the run is under way — in the IDE that is immediately, while a standalone host runs it to completion first so a following query cannot read a half-built database.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "incremental", "Set to 'true' for incremental update (only changed files), 'false' for full re-index (default: false). An incremental request on a database built by an older indexer runs full automatically" }
                    }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    if (_workspace == null)
                        return "Error: chat control not initialized";

                    string incremental = McpJsonRpc.GetString(args, "incremental", "false");
                    bool isIncremental = incremental.Equals("true", StringComparison.OrdinalIgnoreCase);

                    // Checked BEFORE claiming a run started. This branch used to fall through to
                    // RunIndex and then report "Full index started for: (none)" — a success
                    // message with the failure printed inside it. In the IDE a modal at least
                    // appeared; in a standalone host (ticket d051fbd1) there is no modal, so the
                    // caller was told a run had begun when nothing had. RunIndex makes the same
                    // check against the same value, so this cannot disagree with it.
                    string slnForIndex = _workspace.CurrentSolutionPath;
                    if (string.IsNullOrEmpty(slnForIndex) || !File.Exists(slnForIndex))
                        return "Error: no solution is selected, so there is nothing to index." + NoSolutionSuffix();

                    _workspace.RunIndex(isIncremental);
                    return isIncremental
                        ? "Incremental index started for: " + slnForIndex
                        : "Full index started for: " + slnForIndex;
                },
                // Streaming variant (ticket 0d788f8b): runs on a worker thread, marshals the
                // RunIndex START to the UI thread, then relays the run's structured events
                // until completion so the MCP caller gets live progress AND the final stats
                // (the fire-and-forget Handler above never learns when the run ends).
                StreamingHandler = (args, onProgress) =>
                {
                    if (_workspace == null)
                        return "Error: chat control not initialized";

                    string incremental = McpJsonRpc.GetString(args, "incremental", "false");
                    bool isIncremental = incremental.Equals("true", StringComparison.OrdinalIgnoreCase);

                    // Events cross from the UI thread (RunIndex's ProgressChanged) to this
                    // worker; the worker never touches UI and the UI never touches the
                    // network stream (a stalled client must not be able to wedge the IDE).
                    // BOUNDED + drop-when-full: progress is lossy by design, so when the
                    // consumer stalls behind a slow/stalled client the UI side drops frames
                    // instead of growing an unbounded backlog (Codex security finding, run 1).
                    var events = new BlockingCollection<ClarionCodeGraph.Graph.IndexProgressEvent>(
                        StreamEventQueueCapacity);
                    string summary = null;

                    _ui.BeginInvokeOnUi((Action)(() =>
                    {
                        try
                        {
                            _workspace.RunIndex(isIncremental,
                                // InvalidOperationException also covers ObjectDisposedException
                                // (its subclass) — thrown once the consumer abandons the queue.
                                ev => { try { events.TryAdd(ev); } catch (InvalidOperationException) { } },
                                s =>
                                {
                                    summary = s;
                                    try { events.CompleteAdding(); } catch (InvalidOperationException) { }
                                });
                        }
                        catch (Exception ex)
                        {
                            summary = "Error starting index: " + ex.Message;
                            try { events.CompleteAdding(); } catch (InvalidOperationException) { }
                        }
                    }));

                    // Two-stage watchdog: the START must signal quickly (same 30s contract as
                    // the registry's RequiresUiThread marshalling — a wedged UI thread should
                    // fail fast, not after 10 minutes); after the first signal, a healthy run
                    // is never silent for long (per-file events in every phase, heartbeats in
                    // the finishing tail), so a long gap means wedged/killed, not slow.
                    bool sawFirstSignal = false;
                    while (!events.IsCompleted)
                    {
                        ClarionCodeGraph.Graph.IndexProgressEvent ev;
                        TimeSpan wait = sawFirstSignal
                            ? TimeSpan.FromMinutes(StreamWatchdogMinutes)
                            : TimeSpan.FromSeconds(30);
                        if (events.TryTake(out ev, wait))
                        {
                            sawFirstSignal = true;
                            onProgress(
                                ClarionCodeGraph.Graph.IndexProgressEvent.WeightedPercent(ev),
                                DescribeIndexEvent(ev));
                        }
                        else if (!events.IsCompleted)
                        {
                            // Abandoning the stream: stop the producer growing the queue for
                            // the rest of the run (its TryAdd/CompleteAdding calls turn into
                            // swallowed InvalidOperationExceptions).
                            try { events.CompleteAdding(); } catch (InvalidOperationException) { }
                            if (!sawFirstSignal)
                                return "Error: the index run did not start within 30 seconds "
                                    + "(IDE UI thread busy or blocked). Check the IDE before retrying.";
                            return "Error: the index run reported no progress for "
                                + StreamWatchdogMinutes + " minutes. It may still be running — "
                                + "check the IDE progress window and the run log at "
                                + "%APPDATA%\\ClarionAssistant\\codegraph-index-<solution>.log "
                                + "before retrying (a retry while the run is alive would start "
                                + "a second concurrent index).";
                        }
                    }

                    return summary ?? "Index finished but returned no summary.";
                }
            });

            // === LSP Tools ===

            Register(new McpTool
            {
                Name = "lsp_start",
                Description = "Start the Clarion Language Server for advanced code intelligence. Must be called before using other lsp_ tools. Optionally name the solution with workspace_path (the .sln file, or the folder holding exactly one .sln); without it the current solution is used. On failure the error says why (no solution, no server.js, or a failed start).",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "workspace_path", "The .sln file, or the folder holding exactly one .sln, to start the server on. Optional - defaults to the current solution. A folder with several .sln files, or none, is refused rather than guessed." }
                    }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    // workspace_path, when given, is now actually USED for the start (77aceec5). It
                    // used to be resolved, checked for existence, and then dropped: EnsureRunning()
                    // took no argument and read only the host's hook, so a plain Chat tab with no
                    // solution selected got "failed to start ... client handshake" for a .sln
                    // directory it had been handed explicitly.
                    string explicitSln = null;
                    string wsArg = McpJsonRpc.GetString(args, "workspace_path");
                    if (!string.IsNullOrEmpty(wsArg) && wsArg.Trim().Length > 0)
                    {
                        string resolveError;
                        explicitSln = LspStartResult.ResolveSolutionArgument(wsArg, out resolveError);
                        if (explicitSln == null)
                            return "Error: " + resolveError;
                    }

                    // Delegate to the single owner — no second construct site / start race. It
                    // reports WHAT happened, so each branch below says why rather than guessing.
                    var start = LspService.EnsureRunning(explicitSln);
                    _lspClient = LspClient.Active;

                    switch (start.Outcome)
                    {
                        case LspStartOutcome.SharedActive:
                            return "LSP ready via the shared ClarionLsp addin (resolver=shared). "
                                + "The bundled server is not started while ClarionLsp is active.";

                        case LspStartOutcome.AlreadyRunning:
                        {
                            string running = start.SolutionPath;
                            if (explicitSln != null && running != null
                                && !string.Equals(Path.GetFullPath(running), explicitSln, StringComparison.OrdinalIgnoreCase))
                                return "LSP already running for a different solution: " + running
                                    + "\n  It was NOT restarted for " + explicitSln + " - lsp_* answers still come "
                                    + "from the solution above.";
                            return "LSP already running" + (running != null ? " for solution: " + running : ".");
                        }

                        case LspStartOutcome.Started:
                            return "LSP server started for solution: " + start.SolutionPath
                                + " (from " + start.SolutionSource + ")"
                                + "\n  Source: " + start.ServerSource + "\n  Server: " + start.ServerJs;

                        case LspStartOutcome.NoSolution:
                            return "Error: " + (start.Detail ?? LspStartResult.NoSolutionMessage);

                        case LspStartOutcome.NoServer:
                        {
                            // Detail may contain a descriptive error from the VS Code scan
                            // (e.g., "extension found but layout was X").
                            string extra = !string.IsNullOrEmpty(start.Detail) ? "\n  " + start.Detail : "";
                            return "Error: LSP server not found, so nothing was started for "
                                + (start.SolutionPath ?? "the solution") + ". Install the Clarion extension for VS Code, "
                                + "place server.js in the lsp-server subfolder next to the addin DLL, or set "
                                + "the 'Lsp.ServerPath' setting to the full path." + extra;
                        }

                        case LspStartOutcome.Error:
                            return "Error: LSP start failed before a server was spawned: " + start.Detail;

                        case LspStartOutcome.SpawnFailed:
                            return "Error: " + start.DescribeWhyNotRunning()
                                + "\n  server.js: " + start.ServerJs
                                + "\n  solution: " + start.SolutionPath;
                    }

                    // StartFailed: a solution and server.js were both in hand and the start was
                    // really attempted. This is the ONLY branch where the handshake can be to blame.
                    string serverJs = start.ServerJs;
                    string resolveSource = start.ServerSource;
                    string wsPath = Path.GetDirectoryName(start.SolutionPath);
                    string wsUri = "file:///" + wsPath.Replace("\\", "/");

                    // Ask the resolver what node it would ACTUALLY use, rather than re-deriving
                    // one candidate here. This line used to compute only the bundled path and
                    // print "(exists: False)" for it — on a machine with Node installed, which
                    // the resolver finds two fallbacks later. The diagnostic therefore blamed a
                    // missing node.exe for every LSP failure, whatever the real cause; it cost me
                    // several probes chasing a node problem that did not exist.
                    string nodeExe = LspClient.ResolveNodeExeForDiagnostics(serverJs)
                                     ?? "(no node.exe found: looked next to the LSP distribution, "
                                        + "Program Files\\nodejs, Program Files (x86)\\nodejs, "
                                        + "and %USERPROFILE%\\.claude\\local)";
                    string diag = "Error: LSP server failed to start.\n"
                        + "  source: " + resolveSource + "\n"
                        + "  server.js: " + serverJs + " (exists: " + File.Exists(serverJs) + ")\n"
                        + "  node.exe: " + nodeExe + "\n"
                        + "  workspace: " + wsUri + "\n"
                        + "  server.js and node above are BOTH resolved — if they look right, the\n"
                        + "  failure is in the client handshake, not in locating them.\n"
                        + "  Check the IDE Debug Output for [LSP] messages for more detail.";
                    return diag;
                }
            });

            Register(new McpTool
            {
                Name = "lsp_definition",
                Description = "Go to definition: find where a symbol is defined. Provide the file path and 0-based line/character position. Returns the definition location (file + line). Starts LSP automatically if needed.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Absolute path to the source file" },
                        { "line", "0-based line number" },
                        { "character", "0-based character offset in the line" }
                    },
                    new[] { "file_path", "line", "character" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var lspStart = EnsureLspRunning();
                    if (!SharedLspBridge.IsRunning)
                        return LspNotRunningError(lspStart);

                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    int line = McpJsonRpc.GetInt(args, "line");
                    int character = McpJsonRpc.GetInt(args, "character");

                    var result = SharedLspBridge.GetDefinition(filePath, line, character);
                    return FormatLspResult(result);
                }
            });

            Register(new McpTool
            {
                Name = "lsp_references",
                Description = "Find all references to a symbol at the given position. Returns a list of locations (file + line) where the symbol is used.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Absolute path to the source file" },
                        { "line", "0-based line number" },
                        { "character", "0-based character offset in the line" }
                    },
                    new[] { "file_path", "line", "character" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var lspStart = EnsureLspRunning();
                    if (!SharedLspBridge.IsRunning)
                        return LspNotRunningError(lspStart);

                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    int line = McpJsonRpc.GetInt(args, "line");
                    int character = McpJsonRpc.GetInt(args, "character");

                    var result = SharedLspBridge.GetReferences(filePath, line, character);
                    return FormatLspResult(result);
                }
            });

            Register(new McpTool
            {
                Name = "lsp_hover",
                Description = "Get hover information (type, signature, documentation) for a symbol at the given position.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Absolute path to the source file" },
                        { "line", "0-based line number" },
                        { "character", "0-based character offset in the line" }
                    },
                    new[] { "file_path", "line", "character" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var lspStart = EnsureLspRunning();
                    if (!SharedLspBridge.IsRunning)
                        return LspNotRunningError(lspStart);

                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    int line = McpJsonRpc.GetInt(args, "line");
                    int character = McpJsonRpc.GetInt(args, "character");

                    var result = SharedLspBridge.GetHover(filePath, line, character);
                    return FormatLspResult(result);
                }
            });

            Register(new McpTool
            {
                Name = "lsp_document_symbols",
                Description = "Get all symbols (procedures, classes, variables) defined in a file. Returns name, type, and line number for each symbol.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Absolute path to the source file" }
                    },
                    new[] { "file_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var lspStart = EnsureLspRunning();
                    if (!SharedLspBridge.IsRunning)
                        return LspNotRunningError(lspStart);

                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    var result = SharedLspBridge.GetDocumentSymbols(filePath);
                    return FormatLspResult(result);
                }
            });

            Register(new McpTool
            {
                Name = "lsp_find_symbol",
                Description = "Search for symbols across the entire workspace by name. Returns matching symbols with their file and line number.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "query", "Symbol name or partial name to search for" }
                    },
                    new[] { "query" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var lspStart = EnsureLspRunning();
                    if (!SharedLspBridge.IsRunning)
                        return LspNotRunningError(lspStart);

                    string query = McpJsonRpc.GetString(args, "query");
                    var result = SharedLspBridge.FindWorkspaceSymbol(query);
                    return FormatLspResult(result);
                }
            });

            Register(new McpTool
            {
                Name = "lsp_diagnostics",
                Description = "Get current errors and warnings for a Clarion source file from the language server. " +
                    "Call this after writing code to verify the edit is syntactically valid — it's Claude's feedback loop " +
                    "for self-correcting typos, missing imports, and other errors before save.\n" +
                    "WHICH TEXT: when the file is open in an editor, its CURRENT text is checked, unsaved edits included; " +
                    "otherwise the file on disk. For a generated module whose procedure is open in the embeditor, that is the " +
                    "embeditor's document, so write_embed_content edits can be checked BEFORE save_and_close_embeditor. " +
                    "'analysed' says which text was checked (disk | ca-editor-buffer | embeditor-file-buffer | " +
                    "embeditor-document) and 'lineBase' which line numbers are used (file | embeditor-document). With " +
                    "lineBase embeditor-document, lineNumber is the embeditor line: the same N as «E:N» and the line_number " +
                    "of get_embed_content/write_embed_content, NOT a line of the .clw file. 'source' forces the choice.\n" +
                    "Returns: { pending: false, partial: false, count: N, analysed, lineBase, diagnostics: [{severity, lineNumber (1-based), " +
                    "line (0-based), character, message, source, inEmbed?}] } " +
                    "when analysis finished (N may be 0 for a clean file). If the timeout runs out first, pending is true: " +
                    "treat that as 'still analyzing', NOT as 'no errors'. With pending: true, partial: true means the diagnostics " +
                    "are what the server has found SO FAR for the current text (real problems, but not all of them); " +
                    "partial: false (always with count 0) means nothing found yet. Very large generated modules (60k+ lines) can take 20-40 s to finish: " +
                    "pass timeout_ms (e.g. 45000) to wait for the complete answer. Severity: 1=error, 2=warning, 3=info, 4=hint.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Absolute path to the .clw or .inc file to check" },
                        { "timeout_ms", "Optional. How long to wait for the analysis to finish, in milliseconds. Default 3000, max " + LspDiagnosticsMaxTimeoutMs + "." },
                        { "source", "Optional. \"auto\" (default: the open editor's text if any, else disk), \"disk\" (the saved file), or \"buffer\" (the open editor's text; an error if none is open)." }
                    },
                    new[] { "file_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var lspStart = EnsureLspRunning();
                    if (!SharedLspBridge.IsRunning)
                        return LspNotRunningError(lspStart);

                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    if (string.IsNullOrEmpty(filePath))
                        return "Error: file_path is required.";
                    if (!File.Exists(filePath))
                        return "Error: File not found: " + filePath;

                    int timeoutMs = LspDiagnosticsTimeoutMs(args);
                    string source = McpJsonRpc.GetString(args, "source", "auto");
                    if (source != "auto" && source != "disk" && source != "buffer")
                        return "Error: source must be \"auto\", \"disk\" or \"buffer\".";

                    // 44a1b10c: the open editor's text when there is one, else the disk.
                    var tool = SharedLspBridge.GetDiagnosticsForTool(filePath, timeoutMs, source);
                    if (tool.Error != null) return "Error: " + tool.Error;
                    var result = tool.Result;

                    // Counted after CA's 'not declared' filter: a partial list it emptied is "nothing yet", not partial.
                    bool partial = result.Pending && result.Partial && result.Entries.Count > 0;
                    var response = new Dictionary<string, object>
                    {
                        { "pending", result.Pending },
                        { "partial", partial },
                        { "count", result.Entries.Count },
                        { "analysed", tool.Analysed },
                        { "lineBase", tool.LineBase }
                    };
                    if (tool.FallbackReason != null)
                        response["analysedReason"] = "No open editor's text was used (" + tool.FallbackReason
                            + "), so the file on DISK was checked: unsaved edits, if any, are not included.";
                    if (!string.IsNullOrEmpty(tool.Procedure)) response["procedure"] = tool.Procedure;
                    if (tool.LineBase == "embeditor-document")
                        response["lineNote"] = "lineNumber is the EMBEDITOR line (the N of «E:N», the line_number of "
                            + "get_embed_content/write_embed_content) of procedure " + (tool.Procedure ?? "(unknown)")
                            + ", NOT a line of the .clw module.";

                    if (result.Pending)
                    {
                        response["note"] = partial
                            ? "Analysis did not finish within " + timeoutMs + " ms. These are the problems found SO FAR "
                              + "for the current text: real, but not all of them. Call again with a larger timeout_ms "
                              + "(e.g. 45000 for a very large module) for the complete answer."
                            : "Server did not publish diagnostics within " + timeoutMs + " ms. "
                              + "The file may still be analyzing — retry shortly, or with a larger timeout_ms. Empty "
                              + "'diagnostics' here does NOT mean the file is clean.";
                    }

                    var diagList = new List<Dictionary<string, object>>();
                    for (int i = 0; i < result.Entries.Count; i++)
                    {
                        var e = result.Entries[i];
                        string sevLabel = e.Severity == 1 ? "error"
                                        : e.Severity == 2 ? "warning"
                                        : e.Severity == 3 ? "information"
                                        : e.Severity == 4 ? "hint"
                                        : "unknown";
                        var d = new Dictionary<string, object>
                        {
                            { "severity", e.Severity },
                            { "severityLabel", sevLabel },
                            { "lineNumber", e.Line + 1 },
                            { "line", e.Line },
                            { "character", e.Character },
                            { "message", e.Message ?? "" },
                            { "source", e.Source ?? "" }
                        };
                        if (tool.InEmbed != null && i < tool.InEmbed.Count && tool.InEmbed[i].HasValue)
                            d["inEmbed"] = tool.InEmbed[i].Value;
                        diagList.Add(d);
                    }
                    response["diagnostics"] = diagList;
                    WithVersion(response, true);   // 0ce0b5e2: which Clarion's paths the server resolves with

                    return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(response);
                }
            });

            // 44a1b10c: the IDE half of "lsp_diagnostics checks the open editor's text". lsp_diagnostics is served by the
            // standalone clarion-mcp-server (not IdeOnly), which has no editors, so it calls THIS over the pane's HTTP
            // endpoint (IdeLiveTextClient). IdeOnly: only the IDE can answer it. The UI read inside is bounded (Post +
            // 2 s wait, never Invoke), so this tool is not RequiresUiThread.
            Register(new McpTool
            {
                Name = "get_live_text",
                IdeOnly = true,
                Description = "Return the CURRENT text an open IDE editor holds for a file (unsaved edits included), for the " +
                    "standalone lsp_diagnostics. Returns { found, text, origin (ca-editor-buffer | embeditor-file-buffer | " +
                    "embeditor-document), lineOffset, procedure, reason }. found:false means no editor has it open (or the IDE " +
                    "could not be read in time; reason says which).",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string> { { "file_path", "Absolute path of the .clw/.inc file" } },
                    new[] { "file_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    if (string.IsNullOrEmpty(filePath)) return "Error: file_path is required.";
                    // GH #205 pipeline run 3 (security LOW): this returns buffer TEXT, so it is read-gated by the #266
                    // path policy like read_file. A refusal is returned as is; the standalone's lsp_diagnostics then
                    // checks the file on disk and says why (IdeLiveTextClient: "the IDE refused").
                    string liveChecked;
                    string liveRefused = McpPathGate.GatePath("get_live_text", filePath, PathAccess.Read, _workspace, out liveChecked);
                    if (liveRefused != null) return liveRefused;
                    var provider = SharedLspBridge.LiveTextProvider;
                    SharedLspBridge.LiveText live = null;
                    if (provider != null)
                    {
                        try { live = provider(filePath); }
                        catch (Exception ex) { live = new SharedLspBridge.LiveText { Reason = "the editor lookup failed: " + ex.Message }; }
                    }
                    var answer = new Dictionary<string, object>();
                    if (live == null || live.Text == null)
                    {
                        answer["found"] = false;
                        answer["reason"] = provider == null ? "the IDE's editor lookup is not registered"
                            : live != null && live.Reason != null ? live.Reason : "no editor has this file open";
                        return answer;
                    }
                    answer["found"] = true;
                    answer["text"] = live.Text;
                    answer["origin"] = live.Origin;
                    answer["lineOffset"] = live.LineOffset;
                    if (!string.IsNullOrEmpty(live.Procedure)) answer["procedure"] = live.Procedure;
                    return answer;
                }
            });

            // GH #205: the IDE half of write_file/append_to_file's open-tab guard (OpenTabGuard). Those two are served by
            // the standalone clarion-mcp-server, which has no editors, so it calls THIS over the pane's endpoint
            // (IdeTabClient) before writing, and again after, to reload a clean native tab. IdeOnly: only the IDE can
            // answer it. The UI work inside is bounded (Post + wait, never Invoke), so this tool is not RequiresUiThread.
            Register(new McpTool
            {
                Name = "editor_tab_sync",
                IdeOnly = true,
                Description = "Internal, for write_file/append_to_file (you do not normally call it). action 'check': is the file open " +
                    "in an IDE editor tab - { kind: none | native | ca-editor, dirty }. action 'reload': reload a NATIVE Clarion " +
                    "editor tab of the file from disk, keeping the caret line - { reloaded, line, reason }; refused when that tab has " +
                    "unsaved changes, so it never discards edits. action 'release': the write the check was for did not happen; give " +
                    "the IDE's file watcher of that tab back now.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Absolute path of the file" },
                        { OpenTabGuard.AlsoPathArg, "Optional: another spelling of the same file (the caller's, before link resolution); tabs are matched against both, by file identity" },
                        { "action", "'check', 'reload' or 'release'" },
                        { OpenTabGuard.HoldArg, "check only, set by write_file/append_to_file: hold the IDE's file watcher of a clean native tab until the reload (only for a path this IDE allows writing)" },
                        { OpenTabGuard.HoldIdArg, "The write's holder token (one per check; 8-64 of A-Z a-z 0-9 -): a holding check answers held: [{view, token}]; reload and release name it and drop only that holder" }
                    },
                    new[] { "file_path", "action" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    string action = (McpJsonRpc.GetString(args, "action") ?? "").Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(filePath)) return "Error: file_path is required.";
                    // GH #205 re-review (holder tokens): null = none sent (an older standalone); "" = malformed (no hold,
                    // matches no holder).
                    string holdId = OpenTabGuard.ParseHoldId(args);
                    var spellings = OpenTabGuard.Spellings(filePath, McpJsonRpc.GetString(args, OpenTabGuard.AlsoPathArg));
                    // GH #266 + GH #205 pipeline run 4: EVERY spelling (file_path and also_path - both are the caller's
                    // choice) goes through the read gate. Only an allowed spelling is looked up by file identity, which opens
                    // a handle; a refused one is compared as text only, so \\attacker\share\x can never make this IDE
                    // authenticate to that host (and FileIdentity never opens a network path anyway). This covers 'reload'
                    // too: a refused path can only reload a tab already open under that very name.
                    var gated = new List<OpenTabGuard.GatedSpelling>();
                    foreach (var sp in spellings)
                    {
                        string canonical;
                        McpPathPolicy unusedPolicy;
                        bool outsideRoots;
                        string refusal = McpPathGate.GatePath("editor_tab_sync", sp, PathAccess.Read, _workspace, out canonical, out unusedPolicy, out outsideRoots);
                        gated.Add(new OpenTabGuard.GatedSpelling { Path = refusal == null ? (canonical ?? sp) : sp, Refusal = refusal, OutsideRoots = outsideRoots });
                    }
                    if (action == "check")
                    {
                        // Pipeline run 3: the gate's verdict does NOT stop the tab lookup (the IDE's roots and the writer's
                        // differ). Refused spellings are looked up by name only; out of scope only with no matching tab, every
                        // refusal "outside every allowed root" and a workspace; else a failed check (OpenTabGuard.CheckGated).
                        bool hasSolution = false;
                        try
                        {
                            string sln = _workspace != null ? _workspace.CurrentSolutionPath : null;
                            hasSolution = !string.IsNullOrEmpty(sln) && File.Exists(sln);
                        }
                        catch { }
                        // GH #205 review (SEC MED): only the write path's check (hold: true) may hold the IDE's file watcher
                        // of a clean native tab, and only for a spelling that passes the #266 WRITE gate here: a path this
                        // IDE would not let a tool write can never have its tab's watcher switched off. The read gate above
                        // still decides the lookup itself. (Why a flag and not proof: see NativeTabSync's class comment.)
                        var holdable = new List<string>();
                        if (OpenTabGuard.ParseFlag(args, OpenTabGuard.HoldArg) && holdId != "")
                            foreach (var sp in spellings)
                            {
                                string writeCanonical;
                                McpPathPolicy unusedWritePolicy;
                                bool unusedOutside;
                                if (McpPathGate.GatePath("editor_tab_sync", sp, PathAccess.Write, _workspace, out writeCanonical, out unusedWritePolicy, out unusedOutside) == null)
                                    holdable.Add(writeCanonical ?? sp);
                            }
                        var holdCheck = OpenTabGuard.LocalCheckHold;
                        Func<IList<string>, TabProbe> fullCheck = holdable.Count > 0 && holdCheck != null
                            ? (Func<IList<string>, TabProbe>)(paths => holdCheck(paths, holdable, holdId))
                            : OpenTabGuard.LocalCheck;
                        var p = OpenTabGuard.CheckGated(gated, _workspace != null, hasSolution, fullCheck, OpenTabGuard.LocalCheckLexical,
                            note => McpPathAudit.Write("editor_tab_sync", "LOOKUP", filePath, note));
                        return OpenTabGuard.CheckToWire(p);
                    }
                    if (action == "release")
                    {
                        // GH #205 review F1-1 + re-review: the writer's write did not happen (or no reload follows); drop ITS
                        // watcher holder now - by its hold_id only (no tab lookup, so a busy UI thread cannot stop it; D2).
                        // An unknown hold_id is a silent no-op; none at all (an older standalone) releases nothing. Releasing
                        // only gives the IDE its watcher back.
                        var release = OpenTabGuard.LocalRelease;
                        TabReload r;
                        try
                        {
                            r = string.IsNullOrEmpty(holdId) ? new TabReload { Reason = "nothing to release (no hold_id)" }
                                : release != null ? release(holdId) : new TabReload { Reason = "the IDE's release is not registered" };
                        }
                        catch (Exception ex) { r = new TabReload { Reason = "the release failed: " + ex.Message }; }
                        var answer = new Dictionary<string, object>();
                        answer["released"] = true;
                        answer["detail"] = r != null ? r.Reason : null;
                        return answer;
                    }
                    if (action == "reload")
                    {
                        var byIdentity = new List<string>();
                        var byName = new List<string>();
                        foreach (var g in gated) (g.Refusal == null ? byIdentity : byName).Add(g.Path);
                        var reload = OpenTabGuard.LocalReload;
                        TabReload r;
                        try { r = reload != null ? reload(byIdentity, byName, holdId) : null; }
                        catch (Exception ex) { r = new TabReload { Reason = "the reload failed: " + ex.Message }; }
                        return OpenTabGuard.ReloadToWire(r);
                    }
                    return "Error: action must be 'check', 'reload' or 'release'.";
                }
            });

            Register(new McpTool
            {
                Name = "lsp_rename",
                Description = "Propose a rename of the symbol at the given file/line/character position. " +
                    "IMPORTANT: This tool returns a list of edits that WOULD be applied — it does NOT apply them. " +
                    "You MUST present the edit list to the developer for approval before " +
                    "applying any of the edits via write_embed_content, replace_range, or write_file.\n" +
                    "Returns: { edits: [{file, line, character, endLine, endCharacter, newText}, ...], count: N }. " +
                    "If the server doesn't support rename for this symbol (keyword, built-in, or unsupported scope) " +
                    "returns { error: 'description' } — do not retry blindly, explain to the user what failed.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "file_path", "Absolute path to the file containing the symbol" },
                        { "line", "Zero-based line number of the symbol occurrence" },
                        { "character", "Zero-based character offset within the line" },
                        { "new_name", "New name for the symbol" }
                    },
                    new[] { "file_path", "line", "character", "new_name" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var lspStart = EnsureLspRunning();
                    if (!SharedLspBridge.IsRunning)
                        return LspNotRunningError(lspStart);

                    string filePath = McpJsonRpc.GetString(args, "file_path");
                    int line = McpJsonRpc.GetInt(args, "line", -1);
                    int character = McpJsonRpc.GetInt(args, "character", -1);
                    string newName = McpJsonRpc.GetString(args, "new_name");

                    if (string.IsNullOrEmpty(filePath) || line < 0 || character < 0 || string.IsNullOrEmpty(newName))
                        return "Error: file_path, line, character, and new_name are all required.";
                    if (!File.Exists(filePath))
                        return "Error: File not found: " + filePath;

                    Dictionary<string, object> rawResult;
                    try
                    {
                        rawResult = SharedLspBridge.Rename(filePath, line, character, newName);
                    }
                    catch (Exception ex)
                    {
                        return "Error: rename request failed: " + ex.Message;
                    }

                    if (rawResult == null)
                        return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
                        {
                            { "error", "Server did not respond to rename request within timeout." }
                        });

                    // The LSP response is {jsonrpc, id, result: WorkspaceEdit | null}.
                    object resultObj;
                    if (!rawResult.TryGetValue("result", out resultObj) || resultObj == null)
                        return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
                        {
                            { "error", "Rename not supported for this symbol. It may be a language keyword, a built-in, or a position the server can't rename (e.g., whitespace)." }
                        });

                    // WorkspaceEdit has either `changes` (map<uri, TextEdit[]>) or `documentChanges` (array of TextDocumentEdit).
                    var edits = ExtractWorkspaceEditFlat(resultObj);
                    if (edits.Count == 0)
                        return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
                        {
                            { "error", "Rename returned an empty edit set. The symbol may have no references in the workspace." }
                        });

                    var response = new Dictionary<string, object>
                    {
                        { "count", edits.Count },
                        { "edits", edits },
                        { "note", "These edits are proposed, NOT applied. Present them to the developer for approval before writing." }
                    };

                    return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(response);
                }
            });

            Register(new McpTool
            {
                Name = "lsp_debug_status",
                Description = "Debug tool: reports LSP client state, received notification counts, diagnostics cache contents, " +
                    "open documents, and the last lines of server stderr. Use this when lsp_diagnostics returns {pending:true} " +
                    "unexpectedly to determine whether the server is publishing anything at all, or whether our cache is being " +
                    "populated but not retrieved correctly. Returns null if the LSP client has never been started.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (SharedLspBridge.IsSharedActive)
                        return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
                        {
                            { "mode", "shared" },
                            { "resolver", SharedLspBridge.Resolver },
                            { "note", "The shared ClarionLsp addin is the active server. Bundled-client debug "
                                + "telemetry (stderr, notification counts, open documents) is not available on the shared path." }
                        });

                    if (_lspClient == null)
                    {
                        // Carry the last start attempt's outcome, if there was one: "never
                        // started" alone does not say whether anything was ever TRIED (77aceec5).
                        var last = LspService.LastResult;
                        var notStarted = new Dictionary<string, object>
                        {
                            { "error", "LSP client has never been started. Call lsp_start first." }
                        };
                        if (last != null)
                        {
                            notStarted["lastStartOutcome"] = last.Outcome.ToString();
                            notStarted["lastStartReason"] = last.DescribeWhyNotRunning();
                        }
                        return new JavaScriptSerializer().Serialize(notStarted);
                    }

                    var status = _lspClient.GetDebugStatus();
                    return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(status);
                }
            });

            // === Diff Viewer Tools ===
            Register(new McpTool
            {
                Name = "show_diff",
IdeOnly = true,
                Description = "Open a diff viewer in the IDE editor panel. Two renderers, chosen with 'renderer': " +
                    "'monaco' is a Monaco diff editor with Clarion syntax in both panes and a side-by-side / inline toggle (it opens side-by-side); " +
                    "use it when the developer just wants to compare two versions. It has no review notes. " +
                    "'classic' (the DEFAULT when renderer is omitted) is a color-coded unified diff with a changes sidebar and inline code review notes: " +
                    "the developer can add severity-tagged notes (BLOCKER/SUGGESTION/NITPICK/QUESTION) on any line. It has NO side-by-side view; " +
                    "use it when you need those notes back from get_diff_result. Only one diff window is open at a time: a new show_diff closes the current one. " +
                    "You can provide text directly via original_text/modified_text, OR provide file paths via original_file/modified_file to load from disk (avoids encoding issues with large files), " +
                    "OR set modified_from_active_editor='true' to diff the IDE's current (possibly unsaved) editor buffer directly, in-process — no MCP text transport, so it works regardless of file size and costs no extra tokens. " +
                    "Use ignore_whitespace to suppress trivial whitespace-only differences. Use get_diff_result to check the outcome, " +
                    "or get_diff_content to retrieve the diff text itself (e.g. for summarizing large changes).",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "title", "Title for the diff tab (e.g. procedure name or file name)" },
                        { "original_text", "The original (before) text. Not needed if original_file is provided." },
                        { "modified_text", "The modified (after) text. Not needed if modified_file or modified_from_active_editor is provided." },
                        { "original_file", "Path to a file to load as the original (left) side. Overrides original_text." },
                        { "modified_file", "Path to a file to load as the modified (right) side. Overrides modified_text. Preferred for large files." },
                        { "modified_from_active_editor", "Set to 'true' to use the live content of the file currently open in the IDE editor as the modified (right) side — fetched directly in-process, bypassing MCP text transport entirely (no size limit, no extra tokens). Overrides modified_text/modified_file. If original_file is also omitted, defaults to the active document's own path, so a bare modified_from_active_editor='true' diffs \"what's on screen\" against \"what's on disk\" in one call." },
                        { "original_start_line", "First line to include from original_file (1-based, default: 1)" },
                        { "original_end_line", "Last line to include from original_file (1-based, default: end of file)" },
                        { "modified_start_line", "First line to include from modified_file (1-based, default: 1)" },
                        { "modified_end_line", "Last line to include from modified_file (1-based, default: end of file)" },
                        { "ignore_whitespace", "Set to 'true' to ignore leading/trailing whitespace differences (default: false; defaults to true when renderer='monaco')" },
                        { "language", "Syntax highlighting language (default: clarion). Options: clarion, csharp, javascript, html, css, xml, json, plaintext" },
                        { "renderer", "Diff renderer: 'classic' (default — unified diff + inline review notes) or 'monaco' (side-by-side/inline Monaco editor with Clarion syntax in both panes). Monaco has no notes workflow." }
                    },
                    new[] { "title" }),
                RequiresUiThread = true,
                Handler = args =>
                {
                    if (_diffService == null)
                        return "Error: Diff service not available.";

                    string title = McpJsonRpc.GetString(args, "title");
                    string language = McpJsonRpc.GetString(args, "language") ?? "clarion";
                    bool useMonaco = McpJsonRpc.GetString(args, "renderer") == "monaco";

                    // ignore_whitespace defaults false for the classic renderer, but ON for Monaco (John's
                    // standing preference for diff viewers) unless the caller explicitly passes it.
                    bool wsProvided = args.ContainsKey("ignore_whitespace");
                    bool ignoreWs = McpJsonRpc.GetString(args, "ignore_whitespace") == "true";
                    if (useMonaco && !wsProvided) ignoreWs = true;

                    string originalFile = McpJsonRpc.GetString(args, "original_file");
                    string modifiedFile = McpJsonRpc.GetString(args, "modified_file");
                    // b8f9431c H1: both caller-named files go through the #266 path policy, as read_file, before either is
                    // read (a UNC path is never touched). get_diff_content returns only what this loaded, so it is covered.
                    // The active editor's own path (modified_from_active_editor with no original_file) is the developer's.
                    if (!string.IsNullOrEmpty(originalFile))
                    {
                        string refusal = McpPathGate.GatePath("show_diff", originalFile, PathAccess.Read, _workspace, out originalFile);
                        if (refusal != null) return refusal;
                    }
                    if (!string.IsNullOrEmpty(modifiedFile))
                    {
                        string refusal = McpPathGate.GatePath("show_diff", modifiedFile, PathAccess.Read, _workspace, out modifiedFile);
                        if (refusal != null) return refusal;
                    }

                    // modified_from_active_editor — fetch the live editor buffer in-process (same source
                    // get_active_file uses) instead of requiring the caller to round-trip the content
                    // through MCP text transport. Avoids the token-limit dump-to-file dance entirely for
                    // large unsaved buffers. Defaults original_file to the active document's own disk path
                    // when the caller doesn't specify one, so callers can diff "what's on screen right now"
                    // against disk with just this one flag.
                    if (McpJsonRpc.GetString(args, "modified_from_active_editor") == "true")
                    {
                        string activeContent = _editorService.GetActiveDocumentContent();
                        if (activeContent == null)
                            return "Error: No active editor content available.";

                        if (string.IsNullOrEmpty(originalFile))
                            originalFile = _editorService.GetActiveDocumentPath();
                        if (string.IsNullOrEmpty(originalFile))
                            return "Error: Could not determine the active document's file path for comparison.";

                        int activeStart = McpJsonRpc.GetInt(args, "original_start_line", 1);
                        int activeEnd = McpJsonRpc.GetInt(args, "original_end_line", -1);
                        return _diffService.ShowDiffFromFile(title, originalFile, activeStart, activeEnd, activeContent, language, ignoreWs, useMonaco);
                    }

                    // Both files provided — load both from disk (best path, avoids MCP text encoding issues)
                    if (!string.IsNullOrEmpty(originalFile) && !string.IsNullOrEmpty(modifiedFile))
                    {
                        int origStart = McpJsonRpc.GetInt(args, "original_start_line", 1);
                        int origEnd = McpJsonRpc.GetInt(args, "original_end_line", -1);
                        int modStart = McpJsonRpc.GetInt(args, "modified_start_line", 1);
                        int modEnd = McpJsonRpc.GetInt(args, "modified_end_line", -1);
                        return _diffService.ShowDiffFromFiles(title, originalFile, origStart, origEnd,
                            modifiedFile, modStart, modEnd, language, ignoreWs, useMonaco);
                    }

                    // Original from file, modified from text parameter
                    if (!string.IsNullOrEmpty(originalFile))
                    {
                        string modified = McpJsonRpc.GetString(args, "modified_text") ?? "";
                        int startLine = McpJsonRpc.GetInt(args, "original_start_line", 1);
                        int endLine = McpJsonRpc.GetInt(args, "original_end_line", -1);
                        return _diffService.ShowDiffFromFile(title, originalFile, startLine, endLine, modified, language, ignoreWs, useMonaco);
                    }

                    // Both from text parameters
                    string original = McpJsonRpc.GetString(args, "original_text") ?? "";
                    string modifiedText = McpJsonRpc.GetString(args, "modified_text") ?? "";
                    return _diffService.ShowDiff(title, original, modifiedText, language, ignoreWs, useMonaco);
                }
            });

            Register(new McpTool
            {
                Name = "get_diff_result",
IdeOnly = true,
                Description = "Check the result of the diff viewer. Returns: 'pending' if the developer hasn't acted yet, " +
                    "'approved' with the modified text if they clicked Approve, " +
                    "'notes' with an array of review notes [{line, lineContent, severity, comment}] if they submitted feedback (classic renderer only), " +
                    "or 'cancelled' if they dismissed it.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>(),
                    new string[0]),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_diffService == null)
                        return "Error: Diff service not available.";

                    return _diffService.GetResult();
                }
            });

            Register(new McpTool
            {
                Name = "get_diff_content",
IdeOnly = true,
                Description = "Return the unified diff for the diff currently/most recently shown via show_diff, " +
                    "computed server-side (git diff --no-index, LCS fallback) from the exact text passed to show_diff — " +
                    "not read back from the Monaco/WebView2 buffer. Response size scales with the size of the changes, " +
                    "not the file size, so it's safe for very large files. For renderer='monaco', this diff is computed " +
                    "independently of what Monaco displays (Monaco computes its own diff client-side) — same underlying " +
                    "changed lines, but hunk grouping may not be pixel-identical to the on-screen view. " +
                    "ignore_whitespace is cached as the resolved value from that show_diff call (already accounting for " +
                    "the renderer-dependent default, e.g. Monaco's ignore-whitespace-on-by-default), not re-resolved here.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>(),
                    new string[0]),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_diffService == null)
                        return "Error: Diff service not available.";

                    return _diffService.GetContent();
                }
            });

            // === DocGraph Tools ===

            Register(new McpTool
            {
                Name = "query_docs",
                Description = @"Search third-party Clarion template documentation using full-text search.
Returns matching documentation chunks ranked by relevance, including method signatures, descriptions, parameters, and code examples.
Covers CapeSoft (StringTheory, NetTalk, FM3, etc.), Icetips, Noyantis, LANSRAD, Super templates, and other vendors.

EXAMPLES:
- query_docs(query='parse CSV') → finds StringTheory CSV parsing docs
- query_docs(query='Split', library='StringTheory') → StringTheory.Split method docs
- query_docs(query='email send', library='NetTalk') → NetTalk email sending docs
- query_docs(query='encryption', class_name='StringTheory') → all encryption-related methods",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "query", "Search text — method names, topics, or natural language questions" },
                        { "library", "Filter to a specific library name (e.g. 'StringTheory', 'NetTalk', 'fm3'). Optional." },
                        { "class_name", "Filter to a specific class name. Optional." },
                        { "limit", "Max results to return (default 10). Optional." }
                    },
                    new[] { "query" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string query = McpJsonRpc.GetString(args, "query");
                    string library = McpJsonRpc.GetString(args, "library");
                    string className = McpJsonRpc.GetString(args, "class_name");
                    int limit = 10;
                    object limitObj;
                    if (args.TryGetValue("limit", out limitObj) && limitObj != null)
                    {
                        int.TryParse(limitObj.ToString(), out limit);
                        if (limit <= 0) limit = 10;
                    }

                    string personalPath = DocGraphService.GetPersonalDbPath();
                    return _docGraph.QueryDocsMulti(personalPath, query, library, className, limit);
                }
            });

            Register(new McpTool
            {
                Name = "ingest_docs",
                Description = @"Ingest documentation files (HTM, HTML, CHM, PDF, MD) into the DocGraph search database.
Accepts ANY folder path — scans it recursively for doc files and ingests everything found.
Also works with a Clarion installation root (auto-discovers docs/, bin/, accessory/Documents/).
Markdown files are chunked at heading boundaries — great for project docs/ folders and GitHub READMEs.
If no path is given, auto-detects the Clarion installation.
Optional vendor parameter sets the vendor name (defaults to the folder name).",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "clarion_root", "Path to any folder containing doc files, or a Clarion installation root. Optional — auto-detects if omitted." },
                        { "vendor", "Vendor name for the ingested docs. Optional — defaults to the folder name." }
                    }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string input = McpJsonRpc.GetString(args, "clarion_root");
                    string vendor = McpJsonRpc.GetString(args, "vendor");

                    // If the path itself is a Clarion root, ingest everything
                    if (!string.IsNullOrEmpty(input) && DocGraphService.IsClarionRoot(input))
                        return _docGraph.IngestAll(input);

                    // If no path given, try auto-detect
                    if (string.IsNullOrEmpty(input))
                    {
                        string root = DocGraphService.ResolveClarionRoot(null);
                        if (root != null)
                            return _docGraph.IngestAll(root);
                    }

                    // Treat as a plain folder and scan it directly
                    if (!string.IsNullOrEmpty(input) && Directory.Exists(input))
                        return _docGraph.IngestFolder(input, vendor);

                    return string.IsNullOrEmpty(input)
                        ? "Error: Could not auto-detect a Clarion installation. Pass a folder path explicitly."
                        : "Error: Folder not found: " + input;
                }
            });

            Register(new McpTool
            {
                Name = "ingest_web_docs",
                Description = @"Ingest documentation from a web URL into the DocGraph search database.
Fetches the start page, discovers all linked HTM pages in the same directory, downloads and parses them.
Works great for CapeSoft online docs — just point it at the index page.

EXAMPLES:
- ingest_web_docs(url='https://capesoft.com/docs/NetTalk14/nettalkindex.htm') → ingests all NetTalk docs
- ingest_web_docs(url='https://capesoft.com/accessories/netsp.htm') → ingests from product page
- ingest_web_docs(url='...', vendor='Capesoft', library='FM3') → explicit vendor/library naming",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "url", "URL to the documentation index page. All linked HTM pages in the same directory will be fetched." },
                        { "vendor", "Vendor name (e.g. 'Capesoft'). Optional — auto-detected from the domain." },
                        { "library", "Library name (e.g. 'NetTalk'). Optional — auto-detected from the URL path." }
                    },
                    new[] { "url" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string url = McpJsonRpc.GetString(args, "url");
                    string vendor = McpJsonRpc.GetString(args, "vendor");
                    string library = McpJsonRpc.GetString(args, "library");

                    if (string.IsNullOrEmpty(url))
                        return "Error: url parameter is required.";

                    return _docGraph.IngestFromWeb(url, vendor, library);
                }
            });

            Register(new McpTool
            {
                Name = "list_doc_libraries",
                Description = "List all third-party libraries that have been ingested into the DocGraph documentation database, with chunk counts.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,
                Handler = args => _docGraph.ListLibraries()
            });

            Register(new McpTool
            {
                Name = "discover_docs",
                Description = "Preview what documentation sources would be ingested from a Clarion installation. Lists all discoverable HTM, CHM, PDF, and MD files without ingesting them. The clarion_root parameter is optional — auto-detects if omitted.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "clarion_root", "Path to Clarion installation root or any subfolder. Optional — auto-detects if omitted." }
                    }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string input = McpJsonRpc.GetString(args, "clarion_root");
                    string root = DocGraphService.ResolveClarionRoot(input);
                    if (root == null)
                        return string.IsNullOrEmpty(input)
                            ? "Error: Could not auto-detect a Clarion installation. Pass clarion_root explicitly."
                            : "Error: Could not find a Clarion installation at or above: " + input;

                    var sources = _docGraph.DiscoverDocSources(root);
                    if (sources.Count == 0)
                        return "No documentation sources found in " + root;

                    var sb = new StringBuilder();
                    sb.AppendLine(string.Format("Found {0} documentation sources in {1}:\n", sources.Count, root));
                    sb.AppendLine("Vendor\tLibrary\tFormat\tPath");
                    foreach (var s in sources)
                        sb.AppendLine(string.Format("{0}\t{1}\t{2}\t{3}", s.Vendor, s.Library, s.Format, s.FilePath));
                    return sb.ToString();
                }
            });

            Register(new McpTool
            {
                Name = "docgraph_stats",
                Description = "Get statistics about the DocGraph documentation database — library count, chunk count, breakdown by topic and vendor.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,
                Handler = args => _docGraph.GetStats()
            });

            Register(new McpTool
            {
                Name = "rebuild_docgraph_fts",
                Description = @"Rebuild the FTS5 search index for the DocGraph database(s) from the source doc_chunks table.
Use this when query_docs returns 'database disk image is malformed' — that error usually means the FTS shadow tables are inconsistent (e.g. inserts landed during a broken FTS5 load in a prior session). Underlying chunks are not affected.
Rebuilds both the bundled and the personal DocGraph DBs when both exist.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var sb = new StringBuilder();

                    try
                    {
                        int n = _docGraph.RebuildFtsIndex();
                        sb.AppendLine(string.Format("Bundled DocGraph rebuilt: {0} chunks indexed ({1})", n, _docGraph.DbPath));
                    }
                    catch (Exception ex)
                    {
                        sb.AppendLine("Bundled DocGraph rebuild failed: " + ex.Message);
                    }

                    string personalPath = DocGraphService.GetPersonalDbPath();
                    if (File.Exists(personalPath))
                    {
                        try
                        {
                            var personalSvc = new DocGraphService(personalPath);
                            int n = personalSvc.RebuildFtsIndex();
                            sb.AppendLine(string.Format("Personal DocGraph rebuilt: {0} chunks indexed ({1})", n, personalPath));
                        }
                        catch (Exception ex)
                        {
                            sb.AppendLine("Personal DocGraph rebuild failed: " + ex.Message);
                        }
                    }

                    return sb.ToString();
                }
            });

            // === Build Tools ===

            Register(new McpTool
            {
                Name = "build_solution",
                Description = "Run ClarionCL.exe template generation (/ag) over the loaded Clarion solution: every .app in the .sln is generated, NOT compiled. ClarionCL has no compile step, so no .exe/.dll is produced; compile in the IDE or with MSBuild. Hand-written source projects (no .app) are left alone by /ag and listed as such; a solution with no .app at all is refused. The result lists every project's kind (app-generated or source) with its evidence and its real OUTPUT file (from the .cwproj's OutputName/OutputType/OutputPath for the IDE's active configuration, else the .red) with whether it exists and when it was last written (existing output, not produced by this call). Use build_app for one target.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "solution_path", "Path to .sln file. Defaults to the currently loaded solution." },
                        { "timeout", "Timeout in seconds (default: 120)" }
                    }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string slnPath = McpJsonRpc.GetString(args, "solution_path", null);
                    int timeout = McpJsonRpc.GetInt(args, "timeout", 120);

                    if (string.IsNullOrEmpty(slnPath))
                        slnPath = _workspace.GetHostOpenSolutionPath();

                    if (string.IsNullOrEmpty(slnPath) || !File.Exists(slnPath))
                        return "Error: No solution path provided and no solution is currently loaded in the IDE." + NoSolutionSuffix();

                    string clarionRoot = _workspace.GetClarionInstallPath();
                    if (string.IsNullOrEmpty(clarionRoot))
                        return "Error: Could not detect Clarion installation path.";

                    string clarionCl = Path.Combine(clarionRoot, "bin", "ClarionCL.exe");
                    if (!File.Exists(clarionCl))
                        return "Error: ClarionCL.exe not found at " + clarionCl;

                    // /au suppresses the app/dct upgrade prompt — a modal dialog would
                    // otherwise sit invisibly (CreateNoWindow) until the timeout kills us.
                    string arguments = "/au /ag \"" + slnPath + "\"";

                    // GH #204: what each project is and where its binary goes, read from the .sln and .cwproj files.
                    var projects = SolutionProjectsFor(slnPath);
                    var solutionApps = ClarionBuildTarget.SolutionItemApps(slnPath);
                    bool anyApp = solutionApps.Count > 0;
                    foreach (var p in projects) if (p.Error == null && p.Kind == ClarionProjectKind.App) anyApp = true;
                    Func<string> describeAll = () =>
                    {
                        var sb = new StringBuilder();
                        foreach (var p in projects) sb.Append(ClarionBuildTarget.Describe(p));
                        return sb.ToString();
                    };
                    if (!anyApp && projects.Count > 0)
                        return "Error: " + Path.GetFileName(slnPath) + " has no .app-driven project (and no .app under Solution Items); nothing to generate.\n"
                             + "build_solution runs ClarionCL /ag, which only generates source from .app files and has no compile step. "
                             + "Compile these source projects in the IDE, or with MSBuild per .cwproj (e.g. through run_command):\n"
                             + string.Join("\n", projects.Where(p => p.Error == null)
                                   .Select(p => "  " + ClarionBuildTarget.MsBuildCommand(p, FindMSBuild(), clarionRoot)).ToArray())
                             + "\n\n" + describeAll();

                    return RunBuildProcess(clarionCl, arguments, Path.GetDirectoryName(slnPath), timeout, "build_solution", slnPath, exitCodeIsErrorCount: true,
                                           resultPreamble: describeAll);
                }
            });

            Register(new McpTool
            {
                Name = "build_app",
IdeOnly = true,
                Description = "Run ClarionCL.exe template generation (/ag) for ONE .app-driven project: generated, NOT compiled. ClarionCL has no compile step, so this produces .clw/.inc source, never the .exe/.dll; compile in the IDE or with MSBuild. Ideal for multi-DLL solutions where only one target changed. Defaults to the currently active app in the IDE. Accepts project_path (.cwproj): a hand-written source project (no .app) is refused with the MSBuild command that compiles it. Every result names the project kind (app-generated or source) with its evidence, and the real OUTPUT file (from the .cwproj's OutputName/OutputType/OutputPath for the IDE's active configuration, else the .red) with whether it exists and when it was last written; that file is existing output, not produced by this call. app_path / project_path need read access only: ClarionCL writes the app's own generated modules, in its folder.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "app_path", "Path to .app file. Defaults to the currently active app in the IDE. A .cwproj here is treated as project_path." },
                        { "project_path", "Path to a .cwproj instead of an .app: its .app is found beside it or in the .sln's Solution Items. A source project (no .app) is refused." },
                        { "timeout", "Timeout in seconds (default: 120)" }
                    }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    int timeout = CapBuildTimeout(McpJsonRpc.GetInt(args, "timeout", 120));

                    var target = ResolveClarionClTarget("build_app", args);
                    if (target.Error != null) return target.Error;
                    string refusal = ClarionClRefusal("build_app", target);
                    if (refusal != null) return refusal;
                    string appPath = target.AppPath;

                    string clarionRoot = _workspace.GetClarionInstallPath();
                    if (string.IsNullOrEmpty(clarionRoot))
                        return "Error: Could not detect Clarion installation path.";

                    string clarionCl = Path.Combine(clarionRoot, "bin", "ClarionCL.exe");
                    if (!File.Exists(clarionCl))
                        return "Error: ClarionCL.exe not found at " + clarionCl;

                    // /au suppresses the app/dct upgrade prompt (see build_solution).
                    string arguments = "/au /ag \"" + appPath + "\"";
                    return RunBuildProcess(clarionCl, arguments, Path.GetDirectoryName(appPath), timeout, "build_app", appPath, exitCodeIsErrorCount: true,
                                           resultPreamble: () => target.Describe());
                }
            });

            Register(new McpTool
            {
                Name = "generate_source",
IdeOnly = true,
                Description = "Generate Clarion source code (.clw/.inc files) from an .app file using ClarionCL.exe template generation (/ag): generated, NOT compiled. Defaults to the currently active app. Accepts project_path (.cwproj): a hand-written source project with no .app is refused (\"nothing to generate\") instead of running ClarionCL into a misleading \"no templates have been registered\" error. The result names the project kind with its evidence and the real OUTPUT file with whether it exists and when it was last written (existing output, not produced by this call). app_path / project_path need read access only: ClarionCL writes the app's own generated modules, in its folder.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "app_path", "Path to .app file. Defaults to the currently active app in the IDE. A .cwproj here is treated as project_path." },
                        { "project_path", "Path to a .cwproj instead of an .app: its .app is found beside it or in the .sln's Solution Items. A source project (no .app) is refused." },
                        { "conditional_generation", "on/off — toggle conditional code generation (default: use app setting)" },
                        { "debug_generation", "on/off — toggle #DEBUG generation (default: use app setting)" },
                        { "timeout", "Timeout in seconds (default: 120)" }
                    }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string condGen = McpJsonRpc.GetString(args, "conditional_generation", null);
                    string debugGen = McpJsonRpc.GetString(args, "debug_generation", null);
                    int timeout = CapBuildTimeout(McpJsonRpc.GetInt(args, "timeout", 120));
                    // b8f9431c L1: these are appended to ClarionCL's command line, so only on/off is accepted (never
                    // free text: a quote or a further switch would reach the command line as it came).
                    string onOffError = OnOffArgument("conditional_generation", ref condGen) ?? OnOffArgument("debug_generation", ref debugGen);
                    if (onOffError != null) return onOffError;

                    var target = ResolveClarionClTarget("generate_source", args);
                    if (target.Error != null) return target.Error;
                    string refusal = ClarionClRefusal("generate_source", target);
                    if (refusal != null) return refusal;
                    string appPath = target.AppPath;

                    string clarionRoot = _workspace.GetClarionInstallPath();
                    if (string.IsNullOrEmpty(clarionRoot))
                        return "Error: Could not detect Clarion installation path.";

                    string clarionCl = Path.Combine(clarionRoot, "bin", "ClarionCL.exe");
                    if (!File.Exists(clarionCl))
                        return "Error: ClarionCL.exe not found at " + clarionCl;

                    var argBuilder = new StringBuilder();
                    // /au suppresses the app/dct upgrade prompt (see build_solution).
                    argBuilder.Append("/au /ag \"" + appPath + "\"");
                    if (!string.IsNullOrEmpty(condGen))
                        argBuilder.Append(" /agc " + condGen);
                    if (!string.IsNullOrEmpty(debugGen))
                        argBuilder.Append(" /agd " + debugGen);

                    return RunBuildProcess(clarionCl, argBuilder.ToString(), Path.GetDirectoryName(appPath), timeout, "generate_source", appPath, exitCodeIsErrorCount: true,
                                           resultPreamble: () => target.Describe());
                }
            });

            Register(new McpTool
            {
                Name = "build_com_project",
                Description = "Build a C# COM control project (.csproj) using MSBuild. Auto-detects VS2022 MSBuild. Use for building Clarion COM controls written in C#.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "project_path", "Path to .csproj file (required)" },
                        { "configuration", "Build configuration: Debug or Release (default: Debug)" },
                        { "timeout", "Timeout in seconds (default: 120)" }
                    },
                    new[] { "project_path" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string projectPath = McpJsonRpc.GetString(args, "project_path");
                    string config = McpJsonRpc.GetString(args, "configuration", "Debug");
                    int timeout = McpJsonRpc.GetInt(args, "timeout", 120);

                    if (string.IsNullOrEmpty(projectPath) || !File.Exists(projectPath))
                        return "Error: Project file not found: " + (projectPath ?? "(null)");

                    string msbuild = FindMSBuild();
                    if (msbuild == null)
                        return "Error: MSBuild.exe not found. Searched VS2022, VS2019, and BuildTools paths.";

                    string arguments = string.Format("\"{0}\" /p:Configuration={1} /p:Platform=x86 /t:Build /v:minimal /nologo", projectPath, config);
                    return RunBuildProcess(msbuild, arguments, Path.GetDirectoryName(projectPath), timeout, "build_com_project", projectPath);
                }
            });

            Register(new McpTool
            {
                Name = "run_command",
                Description = "Execute a command-line process and capture its output. Use for general-purpose build tasks, scripts, or tools not covered by the dedicated build tools.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "command", "The executable to run (required)" },
                        { "arguments", "Command-line arguments" },
                        { "working_directory", "Working directory for the process" },
                        { "timeout", "Timeout in seconds (default: 60)" }
                    },
                    new[] { "command" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string command = McpJsonRpc.GetString(args, "command");
                    string arguments = McpJsonRpc.GetString(args, "arguments", "");
                    string workDir = McpJsonRpc.GetString(args, "working_directory", "");
                    int timeout = McpJsonRpc.GetInt(args, "timeout", 60);

                    if (string.IsNullOrEmpty(command))
                        return "Error: command is required";

                    return RunBuildProcess(command, arguments, workDir, timeout);
                }
            });

            // === Trace Tools (Recursive Self-Improvement) ===

            Register(new McpTool
            {
                Name = "query_traces",
                Description = "Query the Clarion code generation trace database. Use SQL to analyze build failures, find recurring error patterns, and identify areas where code generation needs improvement. Table: clarion_traces (id, timestamp, trace_type, target_file, code_snippet, build_result, error_count, warning_count, errors, tool_name, agent).",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "sql", "SQL query to run against the clarion_traces table (required)" }
                    },
                    new[] { "sql" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string sql = McpJsonRpc.GetString(args, "sql");
                    if (string.IsNullOrEmpty(sql))
                        return "Error: sql is required";
                    return _traceService.QueryTraces(sql);
                }
            });

            Register(new McpTool
            {
                Name = "trace_stats",
                Description = "Get summary statistics from the Clarion code generation trace database — total traces, build failures, error counts by type.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                RequiresUiThread = false,
                Handler = args => _traceService.GetStats()
            });

            Register(new McpTool
            {
                Name = "log_skill_update",
                Description = "Log a modification to the /clarion skill for changelog tracking. Call this after adding or modifying a pattern in the skill file. Records what was changed and why, enabling rollback analysis.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "pattern_name", "Short name of the pattern added/modified (required)" },
                        { "action", "What was done: 'added', 'strengthened', 'removed', 'modified' (required)" },
                        { "reason", "Why this change was made — reference trace evidence (required)" },
                        { "occurrence_count", "How many times this pattern was seen in traces" }
                    },
                    new[] { "pattern_name", "action", "reason" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string patternName = McpJsonRpc.GetString(args, "pattern_name");
                    string action = McpJsonRpc.GetString(args, "action");
                    string reason = McpJsonRpc.GetString(args, "reason");
                    int count = McpJsonRpc.GetInt(args, "occurrence_count", 0);

                    string entry = string.Format("[{0}] {1}: {2} (seen {3}x) — {4}",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm"), action, patternName, count, reason);

                    _traceService.LogCodeGeneration("skill_update", "clarion/SKILL.md", entry);
                    return "Logged skill update: " + entry;
                }
            });

            // === Knowledge & Memory Tools ===

            Register(new McpTool
            {
                Name = "add_knowledge",
                Description = "Save a reusable insight to the Clarion Assistant's knowledge base. Categories: decision, pattern, gotcha, anti_pattern, debug_insight, preference. Knowledge persists across sessions and is auto-injected at startup ranked by usage. Returns the new entry's id; if this entry corrects an earlier one, pass that id to supersede_knowledge so the wrong one stops being injected.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "title", "Short title summarizing the knowledge entry (required)" },
                        { "content", "Full content of the knowledge entry (required)" },
                        { "category", "Category: decision, pattern, gotcha, anti_pattern, debug_insight, preference (required)" },
                        { "tags", "Comma-separated tags for categorization (optional)" },
                        { "confidence", "Confidence level: confirmed, likely, uncertain (default: confirmed)" }
                    },
                    new[] { "title", "content", "category" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_knowledgeService == null) return "Knowledge service not initialized.";
                    string title = McpJsonRpc.GetString(args, "title");
                    string content = McpJsonRpc.GetString(args, "content");
                    string category = McpJsonRpc.GetString(args, "category");
                    string tags = McpJsonRpc.GetString(args, "tags");
                    string confidence = McpJsonRpc.GetString(args, "confidence") ?? "confirmed";

                    int id = _knowledgeService.AddEntry(title, content, category, tags, confidence);
                    return string.Format("Knowledge entry saved (id: {0}): [{1}] {2}", id, category, title);
                }
            });

            Register(new McpTool
            {
                Name = "query_knowledge",
                Description = "Search the Clarion Assistant's knowledge base for decisions, patterns, gotchas, and insights. " +
                              "Uses full-text search. Returns matching entries ranked by relevance, each prefixed with its " +
                              "id — pass that id to supersede_knowledge or remove_knowledge when an entry turns out to be wrong.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "query", "Search text to find within knowledge entries (required)" },
                        { "limit", "Max results to return (default: 20)" }
                    },
                    new[] { "query" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_knowledgeService == null) return "Knowledge service not initialized.";
                    string query = McpJsonRpc.GetString(args, "query");
                    int limit = McpJsonRpc.GetInt(args, "limit", 20);

                    var results = _knowledgeService.Search(query, limit);
                    if (results.Count == 0)
                        return string.Format("No knowledge entries found matching \"{0}\".", query);

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine(string.Format("Knowledge Search: \"{0}\" — {1} result(s)", query, results.Count));
                    sb.AppendLine();
                    foreach (var e in results)
                    {
                        string preview = e.Content != null && e.Content.Length > 300
                            ? e.Content.Substring(0, 300) + "..." : e.Content ?? "";
                        // The id leads the line because it is the only handle the retract/supersede
                        // tools accept — without it a caller can read that an entry is wrong and
                        // still have no way to name it.
                        sb.AppendLine(string.Format("- #{0} [{1}] {2}", e.Id, e.Category, e.Title));
                        sb.AppendLine("  " + preview);
                        if (e.Tags != null) sb.AppendLine("  Tags: " + e.Tags);
                        sb.AppendLine();
                    }
                    return sb.ToString().TrimEnd();
                }
            });

            Register(new McpTool
            {
                Name = "supersede_knowledge",
                Description = "Retire a knowledge entry that turned out to be WRONG so it stops surfacing in " +
                              "query_knowledge and in the startup injection. Get the id from query_knowledge. " +
                              "Pass superseded_by with the id of the entry that replaces it (add_knowledge returns " +
                              "the new id) to record the correction, or omit it for a plain retraction. The row is " +
                              "kept, not deleted, so the record of what was once believed survives — prefer this " +
                              "over remove_knowledge. Without it a wrong entry can only be contradicted by a newer " +
                              "one and both keep being injected, leaving the reader to work out which is current.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "id", "Id of the entry to retire, as shown by query_knowledge (required)" },
                        { "superseded_by", "Id of the entry that replaces it (optional; omit for a plain retraction)" }
                    },
                    new[] { "id" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_knowledgeService == null) return "Knowledge service not initialized.";
                    int id = McpJsonRpc.GetInt(args, "id", 0);
                    if (id <= 0) return "Error: id is required and must be > 0.";

                    var entry = _knowledgeService.GetEntry(id);
                    if (entry == null) return string.Format("No knowledge entry with id {0}.", id);

                    int by = McpJsonRpc.GetInt(args, "superseded_by", KnowledgeService.RetractedNoReplacement);
                    if (by == id)
                        return "Error: an entry cannot supersede itself. Omit superseded_by to retract it outright.";
                    if (by != KnowledgeService.RetractedNoReplacement)
                    {
                        // Validate the replacement exists: pointing at a missing id would hide the old
                        // entry behind a reference that leads nowhere, which is worse than leaving it.
                        var replacement = _knowledgeService.GetEntry(by);
                        if (replacement == null)
                            return string.Format(
                                "No knowledge entry with id {0} to supersede #{1} with. Add the corrected entry " +
                                "first, then pass its id.", by, id);
                    }

                    if (!_knowledgeService.SupersedeEntry(id, by))
                        return string.Format("Could not retire entry #{0}.", id);

                    return by == KnowledgeService.RetractedNoReplacement
                        ? string.Format("Retired #{0} [{1}] {2} — it will no longer be returned or injected.",
                            id, entry.Category, entry.Title)
                        : string.Format("Retired #{0} [{1}] {2}, superseded by #{3}.",
                            id, entry.Category, entry.Title, by);
                }
            });

            Register(new McpTool
            {
                Name = "remove_knowledge",
                Description = "PERMANENTLY delete a knowledge entry and its search-index row. Get the id from " +
                              "query_knowledge. Use this only for entries that should leave no trace (a duplicate, " +
                              "something saved by mistake, anything that shouldn't have been recorded); to retire an " +
                              "entry that was simply wrong, use supersede_knowledge instead so the correction stays " +
                              "on the record. Cannot be undone.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "id", "Id of the entry to delete, as shown by query_knowledge (required)" }
                    },
                    new[] { "id" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_knowledgeService == null) return "Knowledge service not initialized.";
                    int id = McpJsonRpc.GetInt(args, "id", 0);
                    if (id <= 0) return "Error: id is required and must be > 0.";

                    // Read it first so the response can name what was destroyed — a deletion the caller
                    // can't see the title of is a deletion they can't tell was the wrong one.
                    var entry = _knowledgeService.GetEntry(id);
                    if (entry == null) return string.Format("No knowledge entry with id {0}.", id);

                    if (!_knowledgeService.DeleteEntry(id))
                        return string.Format("Could not delete entry #{0}.", id);

                    return string.Format("Deleted #{0} [{1}] {2}.", id, entry.Category, entry.Title);
                }
            });

            Register(new McpTool
            {
                Name = "save_session_summary",
                Description = "Save a summary of the current session's work for continuity. This summary will be injected at the start of the next session so you can pick up where you left off. Call this before the session ends.",
                InputSchema = McpJsonRpc.BuildSchema(
                    new Dictionary<string, string>
                    {
                        { "summary", "Concise summary of what was accomplished, current state, and what to do next (required)" }
                    },
                    new[] { "summary" }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (_knowledgeService == null) return "Knowledge service not initialized.";
                    string summary = McpJsonRpc.GetString(args, "summary");
                    if (string.IsNullOrWhiteSpace(summary)) return "Summary cannot be empty.";

                    // Save as a new session with summary
                    int sessionId = _knowledgeService.StartSession(null);
                    _knowledgeService.EndSession(sessionId, summary);
                    return "Session summary saved. It will be injected at the start of your next session.";
                }
            });

            // === Instance Coordination Tools ===

            Register(new McpTool
            {
                Name = "list_instances",
                // "Clarion Assistant instances", not "Clarion IDE instances": since d051fbd1 a
                // standalone clarion-mcp-server registers here too, and a developer told these
                // are all IDEs will go looking for a window that does not exist.
                Description = "List all running Clarion Assistant instances - Clarion IDEs and standalone MCP servers - with the solution they are on, their open apps, active files, and what they're working on. Use this to see the full picture across a multi-app solution.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                Handler = args =>
                {
                    if (_instanceCoord == null) return "Instance coordination not initialized.";
                    var instances = _instanceCoord.GetAllInstances();
                    if (instances.Count == 0) return "No instances registered.";

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("Running Clarion Assistant instances:");
                    sb.AppendLine();
                    foreach (var inst in instances)
                    {
                        string label = inst.IsSelf ? " (this instance)" : "";
                        sb.AppendLine(string.Format("PID {0}{1}", inst.Pid, label));
                        // The solution was recorded from the start and read back into InstanceInfo,
                        // but no caller ever showed it — so "who else is on this solution?", the
                        // question the whole feature exists to answer, came back without the
                        // solution in it. Printed first because it is what decides whether a peer
                        // is relevant to you at all (d051fbd1 item 1).
                        if (!string.IsNullOrEmpty(inst.SolutionPath))
                            sb.AppendLine("  Solution: " + inst.SolutionPath);
                        if (!string.IsNullOrEmpty(inst.AppFile))
                            sb.AppendLine("  App: " + Path.GetFileName(inst.AppFile));
                        if (!string.IsNullOrEmpty(inst.ActiveFile))
                            sb.AppendLine("  File: " + inst.ActiveFile);
                        if (!string.IsNullOrEmpty(inst.ActiveProcedure))
                            sb.AppendLine("  Procedure: " + inst.ActiveProcedure);
                        if (!string.IsNullOrEmpty(inst.WorkingOn))
                            sb.AppendLine("  Working on: " + inst.WorkingOn);
                        sb.AppendLine("  Since: " + inst.StartedAt);
                        sb.AppendLine();
                    }
                    return sb.ToString();
                }
            });

            Register(new McpTool
            {
                Name = "check_conflicts",
                Description = "Check if any other Clarion IDE instance is editing the same procedure. Call before opening a procedure in the embeditor to avoid conflicts.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "app_file", "App file path (defaults to current app)" },
                    { "procedure_name", "Name of the procedure to check" }
                }, new[] { "procedure_name" }),
                Handler = args =>
                {
                    if (_instanceCoord == null) return "Instance coordination not initialized.";
                    string appFile = args.ContainsKey("app_file") ? args["app_file"]?.ToString() : _instanceCoord.AppFile;
                    string proc = args.ContainsKey("procedure_name") ? args["procedure_name"]?.ToString() : null;
                    if (string.IsNullOrEmpty(proc)) return "procedure_name is required.";

                    var conflict = _instanceCoord.CheckProcedureConflict(appFile, proc);
                    if (conflict == null)
                        return "No conflict. No other instance has " + proc + " open.";

                    return string.Format(
                        "CONFLICT: Instance PID {0} has procedure '{1}' open in {2}. " +
                        "Editing it here may cause save conflicts. Consider coordinating with the other instance first.",
                        conflict.Pid, proc, Path.GetFileName(conflict.AppFile ?? ""));
                }
            });

            Register(new McpTool
            {
                Name = "send_to_instances",
                Description = "Send a message to other Clarion IDE instances. Use to coordinate work across a multi-app solution (e.g., 'I changed the API in ProcX, you may need to update callers').",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "message", "Message text to send" },
                    { "to_pid", "Target instance PID (omit to broadcast to all)" },
                    { "type", "Message type: info, warning, question, conflict" }
                }, new[] { "message" }),
                Handler = args =>
                {
                    if (_instanceCoord == null) return "Instance coordination not initialized.";
                    string message = args.ContainsKey("message") ? args["message"]?.ToString() : null;
                    if (string.IsNullOrEmpty(message)) return "message is required.";

                    int? toPid = null;
                    if (args.ContainsKey("to_pid"))
                    {
                        int pid;
                        if (int.TryParse(args["to_pid"]?.ToString(), out pid))
                            toPid = pid;
                    }
                    string type = args.ContainsKey("type") ? args["type"]?.ToString() : "info";

                    _instanceCoord.SendMessage(toPid, type, null, message);
                    return toPid.HasValue
                        ? "Message sent to instance PID " + toPid.Value + "."
                        : "Message broadcast to all instances.";
                }
            });

            Register(new McpTool
            {
                Name = "get_instance_messages",
                Description = "Get unread messages from other Clarion IDE instances. Check this when starting work or periodically to stay coordinated.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>()),
                Handler = args =>
                {
                    if (_instanceCoord == null) return "Instance coordination not initialized.";
                    var messages = _instanceCoord.GetMessages();
                    if (messages.Count == 0) return "No unread messages from other instances.";

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine(messages.Count + " message(s) from other instances:");
                    sb.AppendLine();
                    foreach (var msg in messages)
                    {
                        sb.AppendLine(string.Format("[{0}] From PID {1} at {2}:",
                            msg.Type.ToUpper(), msg.FromPid, msg.CreatedAt));
                        sb.AppendLine("  " + msg.Payload);
                        sb.AppendLine();
                    }
                    return sb.ToString();
                }
            });

            // ── Everything Search Tools ──────────────────────────────────────
            //
            // GH #266: these used to search the WHOLE Everything index - every drive, every profile - and Claude
            // Code's permission rules never see an MCP tool. Every query now goes through McpPathGate.Search: it is
            // scoped server-side to the path policy's roots and every result is filtered again before it is
            // returned. max_results is clamped (1..1000), queries that name nothing are refused, and
            // search_content (file CONTENTS) is off unless Mcp.EverythingContentSearch=true.

            Register(new McpTool
            {
                Name = "search_files",
                Description = "Instant file search using Everything (voidtools). Searches file/folder names within the allowed roots only " +
                              "(the solution and project folders, the Clarion root, the .red search folders, Mcp.AllowedRoots). " + SearchScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "query", "Search query for file names (must name something: bare '*' or '*.*' is refused)" },
                    { "max_results?", "Maximum results to return (default: 100, max: 1000, enforced)" },
                    { "match_case?", "Enable case-sensitive search (true/false)" },
                    { "match_whole_word?", "Match whole words only (true/false)" },
                    { "regex?", "Enable regular expression search (true/false)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string query = args.ContainsKey("query") ? args["query"]?.ToString() : null;
                    if (string.IsNullOrEmpty(query)) return "Error: query is required.";
                    if (McpPathGate.IsBareWildcard(query))
                        return BareWildcardRefusal("search_files", query);

                    int max = McpPathGate.ClampMax(GetIntArg(args, "max_results", 100), 100);
                    var opts = new SearchOptions
                    {
                        MatchCase = GetBoolArg(args, "match_case"),
                        MatchWholeWord = GetBoolArg(args, "match_whole_word"),
                        Regex = GetBoolArg(args, "regex")
                    };

                    var result = McpPathGate.Search("search_files", _workspace, query, null, null, opts, max);
                    if (result.Error != null) return "Error: " + result.Error;
                    if (result.Items.Count == 0) return "No files found matching \"" + query + "\" within the allowed roots." + ScanNote(result);

                    var sb = new StringBuilder();
                    sb.AppendLine("Found " + result.Items.Count + " results within the allowed roots:" + ScanNote(result));
                    sb.AppendLine();
                    foreach (var item in result.Items)
                        sb.AppendLine("[" + item.Type + "] " + item.FullPath);
                    return sb.ToString();
                }
            });

            Register(new McpTool
            {
                Name = "search_files_advanced",
                Description = "Advanced file search with path, extension, size, and date filters using Everything, within the allowed roots only. " + SearchScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "query", "Search query for file names ('*' is accepted only together with path or extension)" },
                    { "path?", "Limit search to a folder inside the allowed roots (a folder outside them is refused)" },
                    { "extension?", "Filter by file extension (e.g., 'txt', 'pdf', 'clw')" },
                    { "size?", "Filter by file size (e.g., '>1mb', '<100kb', '1gb..2gb')" },
                    { "date_modified?", "Filter by date modified (e.g., 'today', 'yesterday', 'thisweek', '2024')" },
                    { "max_results?", "Maximum results to return (default: 100, max: 1000, enforced)" },
                    { "match_case?", "Enable case-sensitive search (true/false)" },
                    { "match_whole_word?", "Match whole words only (true/false)" },
                    { "regex?", "Enable regular expression search (true/false)" },
                    { "sort_by?", "Sort results: name_asc, name_desc, path_asc, path_desc, size_asc, size_desc, date_asc, date_desc" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string query = args.ContainsKey("query") ? args["query"]?.ToString() : null;
                    if (string.IsNullOrEmpty(query)) return "Error: query is required.";

                    string path = GetStringArg(args, "path");
                    string ext = GetStringArg(args, "extension");
                    string size = GetStringArg(args, "size");
                    string dateMod = GetStringArg(args, "date_modified");

                    // A bare query is fine once a folder or an extension says what is being listed (still in scope).
                    if (McpPathGate.IsBareWildcard(query) && string.IsNullOrEmpty(path) && McpPathGate.IsBareWildcard(ext))
                        return BareWildcardRefusal("search_files_advanced", query);

                    var filters = new StringBuilder();
                    if (!string.IsNullOrEmpty(ext)) filters.Append("ext:" + ext + " ");
                    if (!string.IsNullOrEmpty(size)) filters.Append("size:" + size + " ");
                    if (!string.IsNullOrEmpty(dateMod)) filters.Append("dm:" + dateMod + " ");

                    int max = McpPathGate.ClampMax(GetIntArg(args, "max_results", 100), 100);
                    var opts = new SearchOptions
                    {
                        MatchCase = GetBoolArg(args, "match_case"),
                        MatchWholeWord = GetBoolArg(args, "match_whole_word"),
                        Regex = GetBoolArg(args, "regex"),
                        SortBy = GetStringArg(args, "sort_by")
                    };

                    var result = McpPathGate.Search("search_files_advanced", _workspace, McpPathGate.IsBareWildcard(query) ? "" : query,
                                                    filters.ToString(), path, opts, max);
                    if (result.Error != null) return "Error: " + result.Error;
                    if (result.Items.Count == 0) return "No files found matching \"" + query + "\" within the allowed roots." + ScanNote(result);

                    var filterNames = new List<string>();
                    if (!string.IsNullOrEmpty(path)) filterNames.Add("path: \"" + path + "\"");
                    if (!string.IsNullOrEmpty(ext)) filterNames.Add("extension: " + ext);
                    if (!string.IsNullOrEmpty(size)) filterNames.Add("size: " + size);
                    if (!string.IsNullOrEmpty(dateMod)) filterNames.Add("date modified: " + dateMod);

                    var output = new StringBuilder();
                    output.Append("Found " + result.Items.Count + " results within the allowed roots");
                    if (filterNames.Count > 0) output.Append(" (filtered by " + string.Join(", ", filterNames) + ")");
                    output.AppendLine(":" + ScanNote(result));
                    output.AppendLine();
                    foreach (var item in result.Items)
                        output.AppendLine("[" + item.Type + "] " + item.FullPath);
                    return output.ToString();
                }
            });

            Register(new McpTool
            {
                Name = "find_duplicates",
                Description = "Find duplicate files by filename using Everything, within the allowed roots only. " + SearchScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "filename", "Filename to search for duplicates" },
                    { "path?", "Limit search to a folder inside the allowed roots" },
                    { "max_results?", "Maximum results to return (default: 50, max: 1000, enforced)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string filename = args.ContainsKey("filename") ? args["filename"]?.ToString() : null;
                    if (string.IsNullOrEmpty(filename)) return "Error: filename is required.";
                    if (McpPathGate.IsBareWildcard(filename))
                        return BareWildcardRefusal("find_duplicates", filename);

                    int max = McpPathGate.ClampMax(GetIntArg(args, "max_results", 50), 50);
                    var opts = new SearchOptions { MatchWholeWord = true };

                    var result = McpPathGate.Search("find_duplicates", _workspace, filename, null, GetStringArg(args, "path"), opts, max);
                    if (result.Error != null) return "Error: " + result.Error;
                    if (result.Items.Count == 0) return "No files found with name \"" + filename + "\" within the allowed roots." + ScanNote(result);

                    if (result.Items.Count == 1)
                        return "Found only 1 instance of \"" + filename + "\" within the allowed roots:\n\n[" + result.Items[0].Type + "] " + result.Items[0].FullPath;

                    var sb = new StringBuilder();
                    sb.AppendLine("Found " + result.Items.Count + " instances of \"" + filename + "\" within the allowed roots:" + ScanNote(result));
                    sb.AppendLine();
                    foreach (var item in result.Items)
                        sb.AppendLine("[" + item.Type + "] " + item.FullPath);
                    return sb.ToString();
                }
            });

            Register(new McpTool
            {
                Name = "search_content",
                Description = "Search for text content within files using Everything, within the allowed roots only. Requires Everything content " +
                              "indexing, AND is off by default: the developer must set " + McpPathPolicy.ContentSearchSetting + "=true in " +
                              "%APPDATA%\\ClarionAssistant\\settings.txt. Until then every call returns an error saying so. " + SearchScopeNote,
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "content", "Text content to search for within files" },
                    { "file_types?", "Limit to specific file types, semicolon-separated (e.g., 'clw;inc;txt')" },
                    { "path?", "Limit search to a folder inside the allowed roots" },
                    { "max_results?", "Maximum results to return (default: 50, max: 1000, enforced)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    if (!McpPathGate.ContentSearchEnabled())
                    {
                        McpPathAudit.Write("search_content", "DENY", GetStringArg(args, "content"), "content search disabled");
                        return "Error: search_content is disabled. It searches file CONTENTS, so it is off by default (GH #266). " +
                               "The developer can enable it by adding " + McpPathPolicy.ContentSearchSetting + "=true to " +
                               "%APPDATA%\\ClarionAssistant\\settings.txt. Use read_file or the LSP/CodeGraph tools meanwhile.";
                    }

                    string content = args.ContainsKey("content") ? args["content"]?.ToString() : null;
                    if (string.IsNullOrEmpty(content)) return "Error: content is required.";
                    if (McpPathGate.IsBareWildcard(content))
                        return BareWildcardRefusal("search_content", content);
                    if (content.IndexOf('"') >= 0)
                        return "Error: search_content: the text cannot contain a double quote (\"); it is sent as content:\"...\".";

                    var filters = new StringBuilder();
                    string fileTypes = GetStringArg(args, "file_types");
                    if (!string.IsNullOrEmpty(fileTypes))
                    {
                        var parts = new List<string>();
                        foreach (var t in fileTypes.Split(';'))
                        {
                            string trimmed = t.Trim();
                            if (!string.IsNullOrEmpty(trimmed)) parts.Add("ext:" + trimmed);
                        }
                        if (parts.Count > 0) filters.Append("<" + string.Join("|", parts) + "> ");
                    }

                    int max = McpPathGate.ClampMax(GetIntArg(args, "max_results", 50), 50);
                    var result = McpPathGate.Search("search_content", _workspace, "content:\"" + content + "\"", filters.ToString(),
                                                    GetStringArg(args, "path"), new SearchOptions(), max);
                    if (result.Error != null) return "Error: " + result.Error + " Note: Content search requires Everything to have content indexing enabled.";
                    if (result.Items.Count == 0) return "No files found containing \"" + content + "\" within the allowed roots. Note: Content search requires Everything to have content indexing enabled." + ScanNote(result);

                    var output = new StringBuilder();
                    output.AppendLine("Found " + result.Items.Count + " files containing \"" + content + "\" within the allowed roots:" + ScanNote(result));
                    output.AppendLine();
                    foreach (var item in result.Items)
                        output.AppendLine("[" + item.Type + "] " + item.FullPath);
                    return output.ToString();
                }
            });

            // ── SchemaGraph Tools ─────────────────────────────────────────
            RegisterSchemaGraphTools();
        }

        // ── SchemaGraph Tools ─────────────────────────────────────────

        /// <summary>
        /// A resolved schema database: the service plus WHERE it came from. GitHub #210: the
        /// assistant answered from a stale dictionary of another project and nothing in the response
        /// said so - tiers 2/3 of FindSchemaGraphDb are "first file the filesystem lists", and a
        /// silent lottery is indistinguishable from a right answer. Every schema read stamps the
        /// path and the tier on its output.
        ///
        /// Path and tier travel with the CALL, never through instance fields. FindSchemaGraphDb is
        /// also invoked by SharedLspBridge.SchemaGraphDbPathProvider on every completion keystroke,
        /// off-thread, and McpServer runs each request on a ThreadPool thread with no lock - the
        /// first cut kept these in instance fields read after the SQLite call returned, and typing
        /// in the embeditor during a search_tables re-stamped a tier-3 lottery result as "open
        /// app's dictionary" (pipeline run 1: debugger, code-reviewer and verifier all traced it).
        /// A provenance line that can lie is worse than none.
        /// </summary>
        private sealed class SchemaDb
        {
            public SchemaGraphService Service;
            public string Path;
            public string Tier;
            /// <summary>Set when the path policy refused the caller's db_path; Service is then null.</summary>
            public string Refusal;
            public string Stamp(string result)
            {
                return "SchemaGraph db: " + Path + "  [chosen by: " + Tier + "]\n" + result;
            }
            /// <summary>The not-found reply. Service is null; Tier then carries the miss note (which
            /// .dctx to ingest), if FindSchemaGraphDb had one. A path-policy refusal is returned as is.</summary>
            public string NotFoundMessage()
            {
                if (Refusal != null) return Refusal;
                return "Error: SchemaGraph database not found"
                     + (string.IsNullOrEmpty(Tier) ? "" : " - " + Tier)
                     + ". Run ingest_schema first or provide db_path.";
            }
        }

        // Never null: when no database is found, Service is null and Tier carries the reason (Refusal, when the path
        // policy refused it; NotFoundMessage returns either). A db_path the caller names is judged by the same path policy as read_file before SQLite opens it.
        private SchemaDb GetSchemaGraph(string tool, Dictionary<string, object> args)
        {
            string tier;
            string dbPath = McpJsonRpc.GetString(args, "db_path");
            if (!string.IsNullOrEmpty(dbPath))
            {
                string refusal = McpPathGate.GatePath(tool, dbPath, PathAccess.Read, _workspace, out dbPath);
                if (refusal != null) return new SchemaDb { Service = null, Path = null, Refusal = refusal };
                tier = "db_path argument";
            }
            else
                dbPath = FindSchemaGraphDb(out tier);
            if (string.IsNullOrEmpty(dbPath))
                return new SchemaDb { Service = null, Path = null, Tier = tier };
            return new SchemaDb { Service = new SchemaGraphService(dbPath), Path = dbPath, Tier = tier };
        }

        /// <summary>
        /// The dictionary path most recently read off the LIVE app by a UI-thread tool (get_app_info,
        /// get_app_dictionary), for readers that are NOT on the UI thread. FindSchemaGraphDb is one:
        /// it is reached from SharedLspBridge.SchemaGraphDbPathProvider on worker threads, and
        /// IUiDispatcher offers only a fire-and-forget BeginInvoke - a synchronous hop to the UI
        /// thread from there has stalled the IDE for 57 seconds before (SharedLspBridge
        /// sync-over-async). So the live object is never touched off-thread: UI-thread tools refresh
        /// this, off-thread code reads it. Lives here rather than on AppTreeService because this file
        /// is compiled into the standalone server too, and that build has no AppTreeService.
        ///
        /// Bound to the .app it was read from (LastKnownDictionaryApp), CLEARED when a UI-thread
        /// tool finds no app or a dictionary-less app, and never written while the open app is
        /// ambiguous. Off-thread readers still cannot know whether that app is STILL open, so tier 0
        /// labels its pick "last inspected app's dictionary" and names the app - it does not claim
        /// "open app". Pipeline run 1: the first cut wrote only on a non-empty path, never cleared,
        /// and stamped "open app's dictionary" - close app A, open B, and B's schema questions were
        /// answered from A with a confident provenance line. The exact class of lie this ticket exists to remove.
        /// </summary>
        // ONE immutable snapshot behind ONE reference. Path and app were two statics assigned one
        // after the other; an off-thread reader between the two writes paired A's dictionary with
        // B's app name in the label - a binding that never existed, and "call get_app_info to
        // confirm" would then confirm B (pipeline run 2, adversary + debugger). A reference write
        // is atomic; readers take the snapshot once.
        private sealed class KnownDictionary
        {
            public readonly string Path;
            public readonly string App;
            public readonly string Detail;   // extra provenance for the label, e.g. "inspected 10:50 by IDE pid 100800"
            public KnownDictionary(string path, string app, string detail) { Path = path; App = app; Detail = detail; }
        }
        private static KnownDictionary _knownDictionary;

        public static string LastKnownDictionaryPath { get { var k = _knownDictionary; return k == null ? null : k.Path; } }
        public static string LastKnownDictionaryApp  { get { var k = _knownDictionary; return k == null ? null : k.App; } }

        private void RememberDictionaryPath(Dictionary<string, object> appInfo)
        {
            object p, a;
            string path = appInfo != null && appInfo.TryGetValue("dictionaryPath", out p) ? p as string : null;
            string app = appInfo != null && appInfo.TryGetValue("fileName", out a) ? a as string : null;
            // A dictionary-less app clears the snapshot rather than preserving its predecessor's.
            _knownDictionary = string.IsNullOrEmpty(path) ? null
                : new KnownDictionary(path, string.IsNullOrEmpty(app) ? null : app, null);
            OpenAppRecord.Write(_workspace == null ? null : _workspace.CurrentSolutionPath, path, app);
        }

        private void ForgetDictionaryPath()
        {
            _knownDictionary = null;
            OpenAppRecord.Write(_workspace == null ? null : _workspace.CurrentSolutionPath, null, null);
        }

        /// <summary>
        /// THE CACHE CROSSES A PROCESS BOUNDARY. After the d051fbd1 split, get_app_info and
        /// get_app_dictionary run IN the IDE (clarion-assistant) while every schema tool runs in
        /// the standalone clarion-tools PROCESS - so a static set in the addin is never seen by
        /// the process that needs it. Found live by CA-demoleg-CC (5.9.0.1190): a valid
        /// invoice.schemagraph.db beside the open app's .dct was found by nothing; all ten
        /// pipeline gates had reasoned in-process. The addin therefore also writes a tiny record
        /// keyed on the SOLUTION PATH - the one thing both processes know (the IDE injects
        /// --solution per pane) - and the standalone's tier 0 reads it. The record names the
        /// writing IDE's pid so a reader can drop it once that IDE is gone, and the inspection
        /// time so the label can say how old "last inspected" is.
        /// </summary>
        /// <summary>
        /// The Clarion IDE process that launched THIS standalone server (--ide-pid, passed by the
        /// addin's McpServer.GenerateMcpConfig). Null in the addin itself and in a terminal-launched
        /// server. With it set, the open-app record is read by IDE pid - a key that cannot drift.
        /// </summary>
        public static int? IdeProcessId;

        private static class OpenAppRecord
        {
            private static string Dir()
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                    "ClarionAssistant", "open-app");
            }

            // The IDE-pid-keyed file: the primary handover. The solution-keyed file below was the
            // first cut, and the two processes disagreed about "the solution" as soon as the
            // developer loaded a different one in the IDE (this pane's --solution is fixed at
            // launch, the addin's workspace follows the IDE) - the addin wrote positive.dct into
            // one slot while the standalone read invoice.dct from another (CA-demoleg-CC, build of
            // 11:26). A process id is the same number on both sides for as long as it matters.
            private static string PathForPid(int pid) { return Path.Combine(Dir(), "ide-" + pid + ".json"); }

            private static string PathFor(string solution)
            {
                // Canonicalise BEFORE hashing, on both sides. The writer (addin) and the reader
                // (standalone) receive the solution path through different routes, and
                // Path.GetFullPath expands 8.3 names ("JOHNHI~1") to their long form - the
                // cross-process test hashed the short form on one side and the long on the other,
                // and the record was never found. Same key derivation, same file, or no handover.
                string key = "no-solution";
                if (!string.IsNullOrEmpty(solution))
                {
                    try { key = Path.GetFullPath(solution); } catch { key = solution; }
                    key = key.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
                }
                string hash;
                using (var sha = System.Security.Cryptography.SHA1.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "").Substring(0, 16).ToLowerInvariant();
                return Path.Combine(Dir(), hash + ".json");
            }

            // The solution-keyed file this process last wrote. The addin's solution key DRIFTS (its
            // workspace follows the IDE), so a later write or a close-all lands under a different
            // key and the earlier file is orphaned - CA-POSitiveAnywhere-CC watched a 13:09 record
            // for POSitiveAnywhere.sln outlive a demoleg inspection AND a close-all, then get served
            // as current by a standalone whose pid file had (correctly) been deleted. Track it and
            // remove it whenever the key moves or the app goes away.
            private static string _lastSolutionFile;

            /// <summary>Writer side (the addin): the IDE-pid file always, the solution file too so a
            /// terminal-launched server on the same solution can still benefit.</summary>
            public static void Write(string solution, string dictionaryPath, string appFile)
            {
                int ownPid = System.Diagnostics.Process.GetCurrentProcess().Id;
                WriteOne(PathForPid(ownPid), solution, dictionaryPath, appFile, ownPid);

                string solFile = PathFor(solution);
                string previous = _lastSolutionFile;
                if (previous != null && !string.Equals(previous, solFile, StringComparison.OrdinalIgnoreCase))
                {
                    try { if (File.Exists(previous)) File.Delete(previous); } catch { }
                }
                WriteOne(solFile, solution, dictionaryPath, appFile, ownPid);
                _lastSolutionFile = string.IsNullOrEmpty(dictionaryPath) ? null : solFile;
            }

            private static void WriteOne(string file, string solution, string dictionaryPath, string appFile, int pid)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    if (string.IsNullOrEmpty(dictionaryPath))
                    {
                        if (File.Exists(file)) File.Delete(file);   // no app / dictionary-less app: nothing to hand over
                        return;
                    }
                    var rec = new Dictionary<string, object>
                    {
                        { "solution", solution },
                        { "dictionaryPath", dictionaryPath },
                        { "app", appFile },
                        { "pid", pid },
                        { "inspectedAt", DateTime.Now.ToString("o") }
                    };
                    string tmp = file + ".tmp";
                    File.WriteAllText(tmp, new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(rec), new UTF8Encoding(false));
                    File.Copy(tmp, file, true);
                    File.Delete(tmp);
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[McpToolRegistry] OpenAppRecord.Write: " + ex.Message); }
            }

            /// <summary>Reader side (the standalone): the launching IDE's pid file when --ide-pid was
            /// given - and ONLY that file; its absence means "that IDE has nothing to hand over"
            /// (no app, or a dictionary-less one), never "try the solution file instead". The
            /// solution file is for a server launched with no IDE at all. Falling through from a
            /// deleted pid file to a solution file is how a closed app's dictionary came back
            /// from the dead with a fresh-looking timestamp (round 4, test 4c).</summary>
            public static KnownDictionary Read(string solution)
            {
                if (IdeProcessId.HasValue)
                    return ReadOne(PathForPid(IdeProcessId.Value));
                return ReadOne(PathFor(solution));
            }

            private static KnownDictionary ReadOne(string file)
            {
                try
                {
                    if (!File.Exists(file)) return null;
                    var rec = new System.Web.Script.Serialization.JavaScriptSerializer()
                        .Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                    object v;
                    string dict = rec.TryGetValue("dictionaryPath", out v) ? v as string : null;
                    if (string.IsNullOrEmpty(dict)) return null;
                    string app = rec.TryGetValue("app", out v) ? v as string : null;
                    int pid = rec.TryGetValue("pid", out v) ? Convert.ToInt32(v) : 0;
                    string when = rec.TryGetValue("inspectedAt", out v) ? v as string : null;

                    // The IDE that wrote it must still be running - otherwise this is a record of a
                    // session that is over, and "last inspected" would describe a closed IDE.
                    if (pid > 0)
                    {
                        try { System.Diagnostics.Process.GetProcessById(pid); }
                        catch { return null; }
                    }
                    string detail = "inspected ";
                    DateTime t;
                    detail += (when != null && DateTime.TryParse(when, null, System.Globalization.DateTimeStyles.RoundtripKind, out t))
                        ? t.ToString("HH:mm") : "earlier";
                    if (pid > 0) detail += " by IDE pid " + pid;
                    return new KnownDictionary(dict, app, detail);
                }
                catch { return null; }
            }
        }

        // "The open app" has no answer when two or more apps are open and the focused tab is not an
        // app view: FindAppViewContent then returns the FIRST app-bearing item of whichever workbench
        // collection it tries, and AppTreeService already fails closed on exactly this for tree
        // selections (CountOpenAppViews, see GetAppTreeSelectedProcedureName). get_app_dictionary
        // fails closed the same way; get_app_info (pre-existing, callers expect an answer) annotates
        // instead, and neither seeds the dictionary cache from a guess. (Pipeline run 1, adversary +
        // debugger.)
        private string AppAmbiguityError()
        {
            try
            {
                if (_appTree.CountOpenAppViews() <= 1 || _appTree.IsActiveWindowAppView()) return null;
                var names = _appTree.GetOpenAppFileNames();
                return "Error: " + names.Count + " apps are open and none of them has focus, so \"the open app\" is ambiguous: "
                     + string.Join(" | ", names) + ". Click the tab of the app you mean and call again.";
            }
            catch { return null; }
        }

        private bool AnnotateAppAmbiguity(Dictionary<string, object> info)
        {
            try
            {
                int n = _appTree.CountOpenAppViews();
                info["openAppCount"] = n;
                if (n <= 1 || _appTree.IsActiveWindowAppView()) return false;
                info["ambiguous"] = true;
                info["openApps"] = _appTree.GetOpenAppFileNames();
                info["warning"] = "More than one app is open and none has focus; this answer is whichever app the IDE listed first. "
                                + "Click the tab of the app you mean and call again before relying on it.";
                return true;
            }
            catch { return false; }
        }

        // --- get_app_dictionary response shaping (GitHub #210) ---
        // The live TableDef DTOs carry the Modern Data pad's full column-detail-panel payload (validity
        // summaries, flag chips, row pictures...). Shaping to plain dictionaries keeps a 217-table
        // dictionary readable in a tool response and pins the JSON field names independently of the DTOs.
        // KNOW THAT A SIBLING EXISTS: the Modern Data pad shapes the same DTOs differently in
        // ModernEmbeditorViewContent.ColToDict / KeysToDicts / RelationsToDicts / BuildTableAttributes.
        // That file is addin-only; this one compiles into both builds, which is why the shaper is not shared.

        // The names-only index: what a big dictionary answers by default (see the handler).
        private static Dictionary<string, object> ShapeLiveTableName(ClarionAppDataReader.TableDef t)
        {
            return new Dictionary<string, object>
            {
                { "name", t.Name },
                { "prefix", t.Prefix },
                { "driver", t.Driver }
            };
        }

        private static Dictionary<string, object> ShapeLiveTable(ClarionAppDataReader.TableDef t, bool full)
        {
            var row = new Dictionary<string, object>
            {
                { "name", t.Name },
                { "prefix", t.Prefix },
                { "driver", t.Driver },
                { "file", t.FullName },
                { "description", string.IsNullOrEmpty(t.Description) ? null : t.Description },
                { "fieldCount", t.Fields.Count },
                { "keyCount", t.KeyDefs.Count },
                { "relationCount", t.Relations.Count }
            };
            if (!full) return row;

            var fields = new List<Dictionary<string, object>>();
            foreach (var f in t.Fields) fields.Add(ShapeLiveField(f));
            row["fields"] = fields;

            var keys = new List<Dictionary<string, object>>();
            foreach (var k in t.KeyDefs)
            {
                var comps = new List<string>();
                foreach (var c in k.Components) comps.Add(c.Name);
                keys.Add(new Dictionary<string, object>
                {
                    { "name", k.Name },
                    { "type", k.KeyType },
                    { "primary", k.Primary },
                    { "unique", k.Unique },
                    { "autoNumber", k.AutoNumber },
                    { "components", comps }
                });
            }
            row["keys"] = keys;

            var rels = new List<Dictionary<string, object>>();
            foreach (var r in t.Relations)
            {
                var maps = new List<string>();
                foreach (var m in r.Mappings) maps.Add(m.From + " -> " + m.To);
                rels.Add(new Dictionary<string, object>
                {
                    { "table", r.Name },
                    { "type", r.Type },
                    { "primaryKey", r.PrimaryKey },
                    { "foreignKey", r.ForeignKey },
                    { "mappings", maps }
                });
            }
            row["relations"] = rels;
            return row;
        }

        private static Dictionary<string, object> ShapeLiveField(ClarionAppDataReader.FieldDef f)
        {
            var row = new Dictionary<string, object>
            {
                { "name", f.Name },
                { "type", f.Type }
            };
            // Only the attributes a schema comparison cares about; nulls are omitted so a plain
            // "Name LONG" field is two keys, not twelve.
            if (!string.IsNullOrEmpty(f.Picture)) row["picture"] = f.Picture;
            if (!string.IsNullOrEmpty(f.ExternalName)) row["externalName"] = f.ExternalName;
            if (!string.IsNullOrEmpty(f.Description)) row["description"] = f.Description;
            if (!string.IsNullOrEmpty(f.Dimensions)) row["dim"] = f.Dimensions;
            if (!string.IsNullOrEmpty(f.InitialValue)) row["initialValue"] = f.InitialValue;
            if (f.Flags != null && f.Flags.Count > 0) row["flags"] = f.Flags;
            if (f.Children != null && f.Children.Count > 0)
            {
                var kids = new List<Dictionary<string, object>>();
                foreach (var c in f.Children) kids.Add(ShapeLiveField(c));
                row["children"] = kids;   // GROUP members
            }
            return row;
        }

        // Path-only form for SharedLspBridge.SchemaGraphDbPathProvider, which has no use for the tier.
        private string FindSchemaGraphDb() { string t; return FindSchemaGraphDb(out t); }

        private string FindSchemaGraphDb(out string tier)
        {
            tier = null;
            // 0. The dictionary of the app a UI-thread tool LAST INSPECTED (GitHub #210). Read from
            //    the cache, never from the live object - this runs on worker threads too (see
            //    LastKnownDictionaryPath). ingest_schema writes <dict>.schemagraph.db beside the
            //    .dctx, and a .dctx exported from Global Properties sits beside its .dct under the
            //    same base name, so the app's .dct path resolves to the same file. The label names
            //    the app and says "last inspected": from here nobody can tell whether that app is
            //    still the open one, so it does not claim to be. A .dctx exported elsewhere is NOT
            //    found by this tier - it falls through, and the later tiers' labels say so.
            string noDbNote = null;
            try
            {
                // One read: path and app from the same snapshot. In the IDE host (the addin, where
                // _appTree exists) the in-process snapshot is THE authority - it is what the UI-thread
                // tools just set or cleared - and the on-disk record is never consulted: it exists
                // for OTHER processes, and reading our own copy back would only ever be staler
                // (round 4, 4c). A host with no IDE reads the record the IDE wrote for it.
                var known = _knownDictionary
                         ?? (_appTree != null ? null
                             : OpenAppRecord.Read(_workspace == null ? null : _workspace.CurrentSolutionPath));
                string dict = known == null ? null : known.Path;
                if (!string.IsNullOrEmpty(dict))
                {
                    string dbPath = SchemaGraphService.GetDbPathForDictionary(dict);
                    if (File.Exists(dbPath))
                    {
                        // RIGHT DICTIONARY, WRONG VINTAGE. The db is built from a .dctx EXPORT; the
                        // app binds the .dct. On CC's machine the export was three months older than
                        // the .dct and 9 tables adrift, and this label named the correct dictionary
                        // with full confidence. The vintage that matters is the .dctx's write time
                        // (the db's own time is merely when it was ingested - a db built today from
                        // an April export would look fresh). Compare the .dct against the .dctx
                        // beside it when there is one, else against the db. A stat, not a query.
                        string vintage = "";
                        try
                        {
                            DateTime dctTime = File.GetLastWriteTime(dict);
                            string dctx = Path.ChangeExtension(dict, ".dctx");
                            bool haveDctx = File.Exists(dctx);
                            DateTime sourceTime = haveDctx ? File.GetLastWriteTime(dctx) : File.GetLastWriteTime(dbPath);
                            if (dctTime > sourceTime.AddMinutes(1))
                                vintage = " - WARNING: " + Path.GetFileName(dict) + " changed " + dctTime.ToString("yyyy-MM-dd")
                                        + " but " + (haveDctx ? "the .dctx it was ingested from is " : "this db was built ")
                                        + sourceTime.ToString("yyyy-MM-dd")
                                        + "; export a fresh .dctx and re-run ingest_schema, or the answer may be out of date";
                        }
                        catch { }
                        tier = "last inspected app's dictionary " + Path.GetFileName(dict)
                             + " (app " + Path.GetFileName(known.App ?? "?")
                             + (known.Detail != null ? ", " + known.Detail : "")
                             + " - call get_app_info to confirm it is still the open app)" + vintage;
                        return dbPath;
                    }
                    noDbNote = "; NOTE the last inspected app's dictionary " + Path.GetFileName(dict)
                             + " has no .schemagraph.db beside it - ingest_schema its .dctx to bind it, or this may be the wrong dictionary";
                }
            }
            catch { }

            // 1. Check Schema Sources registry for the current solution
            if (_workspace != null)
            {
                // Try both the .sln path and the working directory — source may be linked with either
                var pathsToTry = new List<string>();
                string slnPath = _workspace.CurrentSolutionPath;
                if (!string.IsNullOrEmpty(slnPath)) pathsToTry.Add(slnPath);
                // Also try the solution directory (in case source was linked with folder path)
                if (!string.IsNullOrEmpty(slnPath))
                {
                    string slnDir = Path.GetDirectoryName(slnPath);
                    if (!string.IsNullOrEmpty(slnDir) && !pathsToTry.Contains(slnDir))
                        pathsToTry.Add(slnDir);
                }

                foreach (string tryPath in pathsToTry)
                {
                    try
                    {
                        var sources = SchemaGraphService.GetSourcesForSolution(tryPath);
                        foreach (var src in sources)
                        {
                            string id = (string)src["id"];
                            string type = (string)src["type"];
                            string connInfo = (string)src["connectionInfo"];
                            string dbPath = SchemaGraphService.GetDbPathForSource(id, type, connInfo);
                            if (File.Exists(dbPath))
                            {
                                tier = "Schema Source '" + (src.ContainsKey("name") ? src["name"] : id) + "' linked to the solution" + (noDbNote ?? "");
                                return dbPath;
                            }
                        }
                    }
                    catch { }
                }
            }

            // 2. Check near the currently open file or solution (legacy .dctx path)
            try
            {
                // Explicit null check, not a swallowed NullReferenceException. This fallback
                // only exists to walk up from the OPEN DOCUMENT, which a host with no editor
                // does not have (ticket d051fbd1). It used to RETURN here - which also skipped
                // tier 3 and the miss note for every editor-less host, i.e. the standalone
                // process where all the schema tools now live. CA-demoleg-CC planted a valid
                // .schemagraph.db in the solution folder and nothing found it. Skip the walk,
                // do not leave (GitHub #210).
                string activePath = _editorService == null ? null : _editorService.GetActiveDocumentPath();
                if (!string.IsNullOrEmpty(activePath))
                {
                    string dir = Path.GetDirectoryName(activePath);
                    while (!string.IsNullOrEmpty(dir))
                    {
                        var dbFiles = Directory.GetFiles(dir, "*.schemagraph.db");
                        if (dbFiles.Length > 0)
                        {
                            tier = "first .schemagraph.db found walking up from the active document"
                                + (dbFiles.Length > 1 ? " (" + dbFiles.Length + " candidates in " + dir + ", unordered)" : "") + (noDbNote ?? "");
                            return dbFiles[0];
                        }
                        var parent = Directory.GetParent(dir);
                        if (parent == null) break;
                        dir = parent.FullName;
                    }
                }
            }
            catch { }

            // 3. Try solution directory
            if (_workspace != null)
            {
                string slnPath = _workspace.CurrentSolutionPath;
                if (!string.IsNullOrEmpty(slnPath))
                {
                    string slnDir = Path.GetDirectoryName(slnPath);
                    try
                    {
                        var dbFiles = Directory.GetFiles(slnDir, "*.schemagraph.db", SearchOption.AllDirectories);
                        if (dbFiles.Length > 0)
                        {
                            tier = "first .schemagraph.db found scanning the solution tree"
                                + (dbFiles.Length > 1 ? " (" + dbFiles.Length + " candidates, unordered - may be the wrong dictionary; call get_app_info for the app's own)" : "") + (noDbNote ?? "");
                            return dbFiles[0];
                        }
                    }
                    catch { }
                }
            }

            // Every tier missed. The one thing the caller can act on is WHICH .dctx to ingest - carry
            // the note out on the tier so the not-found message can name it (pipeline run 2, debugger).
            tier = noDbNote == null ? null : noDbNote.TrimStart(';', ' ');
            return null;
        }

        private void RegisterSchemaGraphTools()
        {
            Register(new McpTool
            {
                Name = "ingest_schema",
                Description = "Ingest a Clarion dictionary (.dctx file) into a SchemaGraph database for fast schema queries. Creates a .schemagraph.db alongside the dictionary.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "dctx_path", "Path to the .dctx file to ingest" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string dctxPath = McpJsonRpc.GetString(args, "dctx_path");
                    if (string.IsNullOrEmpty(dctxPath))
                        return "Error: dctx_path is required";
                    // The same path policy as index_codegraph: the dictionary is judged for READ before File.Exists or
                    // any other I/O touches it (on a UNC path that is already an SMB connection), and the database
                    // written beside it for WRITE.
                    string dctxRefusal = McpPathGate.GatePath("ingest_schema", dctxPath, PathAccess.Read, _workspace, out dctxPath);
                    if (dctxRefusal != null) return dctxRefusal;
                    string dbPath = SchemaGraphService.GetDbPathForDictionary(dctxPath);
                    string dbRefusal = McpPathGate.GatePath("ingest_schema", dbPath, PathAccess.Write, _workspace, out dbPath);
                    if (dbRefusal != null) return dbRefusal;

                    if (!File.Exists(dctxPath))
                        return "Error: File not found: " + dctxPath;

                    var service = new SchemaGraphService(dbPath);
                    service.EnsureDatabase();
                    return service.IngestDctx(dctxPath);
                }
            });

            Register(new McpTool
            {
                Name = "ingest_sql_database",
                Description = "Ingest schema from a SQL Server database into the SchemaGraph. Extracts tables, columns, keys, relationships, stored procedures, functions, and views. Merges with existing .dctx data by default.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "connection_string", "SQL Server connection string (e.g. 'Server=localhost;Database=MyDB;Trusted_Connection=True;')" },
                    { "db_path?", "Path to .schemagraph.db to merge into (auto-detected if omitted)" },
                    { "merge?", "Merge with existing dctx data (default: true). Set to false to replace all data." }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string connStr = McpJsonRpc.GetString(args, "connection_string");
                    if (string.IsNullOrEmpty(connStr))
                        return "Error: connection_string is required";

                    // A db_path the caller names is created or rewritten here, so it is judged by the same path
                    // policy as write_file before anything touches it.
                    string dbPath = McpJsonRpc.GetString(args, "db_path");
                    if (!string.IsNullOrEmpty(dbPath))
                    {
                        string refusal = McpPathGate.GatePath("ingest_sql_database", dbPath, PathAccess.Write, _workspace, out dbPath);
                        if (refusal != null) return refusal;
                    }
                    if (string.IsNullOrEmpty(dbPath))
                        dbPath = FindSchemaGraphDb();
                    if (string.IsNullOrEmpty(dbPath))
                    {
                        // Create in appdata if no existing DB found
                        string appData = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "ClarionAssistant");
                        Directory.CreateDirectory(appData);
                        dbPath = Path.Combine(appData, "schemagraph.db");
                    }

                    bool merge = McpJsonRpc.GetString(args, "merge") != "false";

                    var service = new SchemaGraphService(dbPath);
                    service.EnsureDatabase();
                    return service.IngestSqlDatabase(connStr, merge);
                }
            });

            Register(new McpTool
            {
                Name = "query_schema",
                Description = "Run a read-only SQL query against a SchemaGraph database. Tables: tables, columns, keys, key_columns, relationships, relationship_mappings, procedures, procedure_params, views, view_references, schema_fts, schema_metadata. " +
                              "Dictionary attributes from a .dctx ingest: tables.path (external file name, may be a memory file like !MEM:Name); " +
                              "columns.default_value (InitialValue verbatim, a leading ! marks an expression), columns.derived_from (DerivedFrom), columns.base_type (BaseType), columns.external_name, columns.is_binary/is_password/is_read_only (0/1); " +
                              "keys.is_primary/is_unique/is_auto_increment (AutoNumber)/is_exclude/is_case_sensitive (0/1; 0 = NOCASE), keys.external_name. " +
                              "Optional text attributes are NULL when the dictionary does not set them. A database ingested before these were captured has them empty until ingest_schema is re-run (schema_metadata key 'dctx_attributes_version' >= 2 once it has been).",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "sql", "SQL SELECT query to run (read-only)" },
                    { "db_path?", "Path to .schemagraph.db (auto-detected if omitted)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string sql = McpJsonRpc.GetString(args, "sql");
                    if (string.IsNullOrEmpty(sql))
                        return "Error: sql parameter is required";

                    var db = GetSchemaGraph("query_schema", args);
                    var service = db.Service;
                    if (service == null)
                        return db.NotFoundMessage();

                    return db.Stamp(service.ExecuteQuery(sql));
                }
            });

            Register(new McpTool
            {
                Name = "search_tables",
                Description = "Search for database tables by name pattern in the SchemaGraph. Returns table name, prefix, driver, column count, key count.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "pattern", "Table name search pattern (FTS or LIKE with %)" },
                    { "limit?", "Maximum results (default 50)" },
                    { "db_path?", "Path to .schemagraph.db (auto-detected if omitted)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string pattern = McpJsonRpc.GetString(args, "pattern");
                    if (string.IsNullOrEmpty(pattern))
                        return "Error: pattern is required";

                    var db = GetSchemaGraph("search_tables", args);
                    var service = db.Service;
                    if (service == null)
                        return db.NotFoundMessage();

                    int limit = McpJsonRpc.GetInt(args, "limit", 50);
                    return db.Stamp(service.SearchTables(pattern, limit));
                }
            });

            Register(new McpTool
            {
                Name = "get_table",
                Description = "Get full detail for a database table: path, all columns (name, type, size, picture, plus dictionary attributes: initial value, derived_from, base_type, external_name, BINARY/PASSWORD/READONLY), keys with their fields and flags (PRIMARY, UNIQUE, AUTO, EXCLUDE, CASE/NOCASE, external_name), and relationships to other tables.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "name", "Exact table name (case-insensitive)" },
                    { "db_path?", "Path to .schemagraph.db (auto-detected if omitted)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string name = McpJsonRpc.GetString(args, "name");
                    if (string.IsNullOrEmpty(name))
                        return "Error: name is required";

                    var db = GetSchemaGraph("get_table", args);
                    var service = db.Service;
                    if (service == null)
                        return db.NotFoundMessage();

                    return db.Stamp(service.GetTable(name));
                }
            });

            Register(new McpTool
            {
                Name = "search_columns",
                Description = "Search for columns across all tables by name pattern. Returns table name, column name, data type, size, picture.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "pattern", "Column name search pattern (FTS or LIKE with %)" },
                    { "limit?", "Maximum results (default 100)" },
                    { "db_path?", "Path to .schemagraph.db (auto-detected if omitted)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string pattern = McpJsonRpc.GetString(args, "pattern");
                    if (string.IsNullOrEmpty(pattern))
                        return "Error: pattern is required";

                    var db = GetSchemaGraph("search_columns", args);
                    var service = db.Service;
                    if (service == null)
                        return db.NotFoundMessage();

                    int limit = McpJsonRpc.GetInt(args, "limit", 100);
                    return db.Stamp(service.SearchColumns(pattern, limit));
                }
            });

            Register(new McpTool
            {
                Name = "get_relationships",
                Description = "Get all relationships for a table — both tables it references (parents) and tables that reference it (children).",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "table", "Table name to get relationships for" },
                    { "db_path?", "Path to .schemagraph.db (auto-detected if omitted)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string table = McpJsonRpc.GetString(args, "table");
                    if (string.IsNullOrEmpty(table))
                        return "Error: table is required";

                    var db = GetSchemaGraph("get_relationships", args);
                    var service = db.Service;
                    if (service == null)
                        return db.NotFoundMessage();

                    return db.Stamp(service.GetRelationships(table));
                }
            });

            Register(new McpTool
            {
                Name = "validate_names",
                Description = "Validate table and column names exist in the schema. Supports plain names and Prefix:Column format. Suggests corrections for misspelled names.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "names", "Comma-separated table/column names to validate (e.g. 'Customers, ORD:OrderDate, Products')" },
                    { "db_path?", "Path to .schemagraph.db (auto-detected if omitted)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string names = McpJsonRpc.GetString(args, "names");
                    if (string.IsNullOrEmpty(names))
                        return "Error: names is required";

                    var db = GetSchemaGraph("validate_names", args);
                    var service = db.Service;
                    if (service == null)
                        return db.NotFoundMessage();

                    return db.Stamp(service.ValidateNames(names));
                }
            });

            Register(new McpTool
            {
                Name = "schema_stats",
                Description = "Get SchemaGraph database statistics: table count, column count, relationships, driver breakdown, database size.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "db_path?", "Path to .schemagraph.db (auto-detected if omitted)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    var db = GetSchemaGraph("schema_stats", args);
                    var service = db.Service;
                    if (service == null)
                        return db.NotFoundMessage();

                    return db.Stamp(service.GetStats());
                }
            });

            // === Project Info Tool ===

            Register(new McpTool
            {
                Name = "get_ca_project_info",
                Description = "Get ClarionAssistant project info for a folder, including linked GitHub account and repository name. Use this to auto-populate marketplace submissions and GitHub operations instead of asking the user.",
                InputSchema = McpJsonRpc.BuildSchema(new Dictionary<string, string>
                {
                    { "folder", "Project folder path to look up (e.g. C:\\Projects\\MyComControl)" }
                }),
                RequiresUiThread = false,
                Handler = args =>
                {
                    string folder = GetStringArg(args, "folder");
                    if (string.IsNullOrEmpty(folder))
                        return "Error: folder is required";

                    // Normalize path for comparison
                    folder = folder.TrimEnd('\\', '/');

                    // Load projects from %APPDATA%\ClarionAssistant\projects.json
                    string projectsPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "ClarionAssistant", "projects.json");

                    if (!File.Exists(projectsPath))
                        return "Error: No projects file found at " + projectsPath;

                    string json = File.ReadAllText(projectsPath);

                    // Find matching project by folder (case-insensitive)
                    string matchedName = null;
                    string matchedType = null;
                    string matchedGhAccountId = null;
                    string matchedRepoName = null;
                    string matchedId = null;

                    int idx = json.IndexOf('[');
                    if (idx < 0)
                        return "Error: Invalid projects.json format";
                    idx++;
                    while (idx < json.Length)
                    {
                        int objStart = json.IndexOf('{', idx);
                        if (objStart < 0) break;
                        int objEnd = FindJsonClosingBrace(json, objStart);
                        if (objEnd < 0) break;
                        string obj = json.Substring(objStart, objEnd - objStart + 1);

                        string projFolder = ExtractJsonField(obj, "folder");
                        if (!string.IsNullOrEmpty(projFolder) &&
                            string.Equals(projFolder.TrimEnd('\\', '/'), folder, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedId = ExtractJsonField(obj, "id");
                            matchedName = ExtractJsonField(obj, "name");
                            matchedType = ExtractJsonField(obj, "type");
                            matchedGhAccountId = ExtractJsonField(obj, "githubAccountId");
                            matchedRepoName = ExtractJsonField(obj, "repoName");
                            break;
                        }
                        idx = objEnd + 1;
                    }

                    if (matchedName == null)
                        return "Error: No project found for folder: " + folder;

                    // Resolve GitHub account details (without exposing the token)
                    string ghUsername = "";
                    string ghDisplayName = "";
                    string ghProvider = "github";
                    string repoUrl = "";

                    if (!string.IsNullOrEmpty(matchedGhAccountId))
                    {
                        try
                        {
                            var acct = SchemaGraphService.GetGitHubAccount(matchedGhAccountId);
                            if (acct != null)
                            {
                                ghUsername = acct.ContainsKey("username") ? (string)acct["username"] : "";
                                ghDisplayName = acct.ContainsKey("displayName") ? (string)acct["displayName"] : "";
                                ghProvider = acct.ContainsKey("provider") ? (string)acct["provider"] : "github";
                            }
                        }
                        catch { }
                    }

                    if (!string.IsNullOrEmpty(ghUsername) && !string.IsNullOrEmpty(matchedRepoName))
                        repoUrl = "https://github.com/" + ghUsername + "/" + matchedRepoName;

                    var result = new Dictionary<string, object>
                    {
                        { "projectId", matchedId ?? "" },
                        { "name", matchedName ?? "" },
                        { "type", matchedType ?? "" },
                        { "folder", folder },
                        { "repoName", matchedRepoName ?? "" },
                        { "githubUsername", ghUsername },
                        { "githubDisplayName", ghDisplayName },
                        { "githubProvider", ghProvider },
                        { "repoUrl", repoUrl }
                    };

                    return result;
                }
            });
        }

        /// <summary>
        /// Find matching closing brace in JSON, handling quoted strings.
        /// </summary>
        private static int FindJsonClosingBrace(string json, int openPos)
        {
            int depth = 0;
            bool inString = false;
            for (int i = openPos; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inString = false;
                }
                else
                {
                    if (c == '"') inString = true;
                    else if (c == '{') depth++;
                    else if (c == '}') { depth--; if (depth == 0) return i; }
                }
            }
            return -1;
        }

        /// <summary>
        /// Extract a JSON string field value by key (simple parser, no dependencies).
        /// </summary>
        private static string ExtractJsonField(string json, string key)
        {
            string pattern = "\"" + key + "\"";
            int idx = json.IndexOf(pattern);
            if (idx < 0) return null;
            idx += pattern.Length;
            // Skip whitespace and colon
            while (idx < json.Length && (json[idx] == ' ' || json[idx] == ':')) idx++;
            if (idx >= json.Length || json[idx] != '"') return null;
            idx++; // skip opening quote
            var sb = new StringBuilder();
            while (idx < json.Length && json[idx] != '"')
            {
                if (json[idx] == '\\' && idx + 1 < json.Length)
                {
                    idx++;
                    sb.Append(json[idx]);
                }
                else
                {
                    sb.Append(json[idx]);
                }
                idx++;
            }
            return sb.ToString();
        }

        #region LSP Helpers

        /// <summary>
        /// Flattens an LSP WorkspaceEdit (from textDocument/rename response) into a
        /// simple list of per-file edits that Claude can present to the developer.
        /// Handles both the `changes` form (map of uri → TextEdit[]) and the
        /// `documentChanges` form (array of TextDocumentEdit).
        /// </summary>
        private List<Dictionary<string, object>> ExtractWorkspaceEditFlat(object workspaceEdit)
        {
            var result = new List<Dictionary<string, object>>();
            var we = workspaceEdit as Dictionary<string, object>;
            if (we == null) return result;

            // Form 1: changes = { "file:///...": [TextEdit, ...], ... }
            if (we.TryGetValue("changes", out object changesObj))
            {
                var changes = changesObj as Dictionary<string, object>;
                if (changes != null)
                {
                    foreach (var kv in changes)
                    {
                        string uri = kv.Key;
                        string filePath = LspClient.UriToFilePath(uri);
                        var editArray = kv.Value as System.Collections.ArrayList;
                        if (editArray == null) continue;
                        foreach (var editObj in editArray)
                        {
                            var flat = FlattenTextEdit(editObj as Dictionary<string, object>, filePath);
                            if (flat != null) result.Add(flat);
                        }
                    }
                }
            }

            // Form 2: documentChanges = [ { textDocument: {uri,version}, edits: [TextEdit,...] }, ... ]
            if (we.TryGetValue("documentChanges", out object docChangesObj))
            {
                var docChanges = docChangesObj as System.Collections.ArrayList;
                if (docChanges != null)
                {
                    foreach (var dcObj in docChanges)
                    {
                        var dc = dcObj as Dictionary<string, object>;
                        if (dc == null) continue;
                        var textDoc = dc.ContainsKey("textDocument") ? dc["textDocument"] as Dictionary<string, object> : null;
                        string uri = textDoc != null && textDoc.ContainsKey("uri") ? textDoc["uri"] as string : null;
                        string filePath = uri != null ? LspClient.UriToFilePath(uri) : null;
                        var editArray = dc.ContainsKey("edits") ? dc["edits"] as System.Collections.ArrayList : null;
                        if (editArray == null) continue;
                        foreach (var editObj in editArray)
                        {
                            var flat = FlattenTextEdit(editObj as Dictionary<string, object>, filePath);
                            if (flat != null) result.Add(flat);
                        }
                    }
                }
            }

            return result;
        }

        private Dictionary<string, object> FlattenTextEdit(Dictionary<string, object> edit, string filePath)
        {
            if (edit == null) return null;
            var range = edit.ContainsKey("range") ? edit["range"] as Dictionary<string, object> : null;
            var start = range != null && range.ContainsKey("start") ? range["start"] as Dictionary<string, object> : null;
            var end = range != null && range.ContainsKey("end") ? range["end"] as Dictionary<string, object> : null;
            if (start == null || end == null) return null;

            return new Dictionary<string, object>
            {
                { "file", filePath ?? "" },
                { "line", start.ContainsKey("line") ? Convert.ToInt32(start["line"]) : 0 },
                { "character", start.ContainsKey("character") ? Convert.ToInt32(start["character"]) : 0 },
                { "endLine", end.ContainsKey("line") ? Convert.ToInt32(end["line"]) : 0 },
                { "endCharacter", end.ContainsKey("character") ? Convert.ToInt32(end["character"]) : 0 },
                { "newText", edit.ContainsKey("newText") ? edit["newText"] as string ?? "" : "" }
            };
        }

        /// <summary>
        /// Starts the LSP in the background if not already running. Safe to call from the
        /// UI thread — the start (process spawn + initialize, which can block several
        /// seconds) runs on a thread-pool thread. Used to eager-start the server on
        /// solution-select so embeditor completion is fully populated without the user
        /// first invoking an LSP feature. No-op if already running.
        /// </summary>
        public void EnsureLspRunningInBackground()
        {
            // Delegate to the process-wide owner (LspService has its own CAS guard).
            LspService.EnsureRunningInBackground();
        }

        private LspStartResult EnsureLspRunning()
        {
            // LspService is the single owner of the one LspClient. After this returns,
            // _lspClient == LspClient.Active == the one running client (when startable).
            var result = LspService.EnsureRunning();
            _lspClient = LspClient.Active;
            return result;
        }

        // 92d06c29: lsp_diagnostics' optional timeout_ms. 3 s stays the default (a normal module finishes well
        // inside it); a 62k-line generated module needs ~17 s after an edit and ~40 s on the first call.
        internal const int LspDiagnosticsDefaultTimeoutMs = 3000;
        internal const int LspDiagnosticsMaxTimeoutMs = 120000;

        /// <summary>timeout_ms from the arguments: absent, unparsable or below 1 gives the default; above the
        /// maximum is capped.</summary>
        internal static int LspDiagnosticsTimeoutMs(Dictionary<string, object> args)
        {
            int ms = McpJsonRpc.GetInt(args, "timeout_ms", LspDiagnosticsDefaultTimeoutMs);
            if (ms < 1) return LspDiagnosticsDefaultTimeoutMs;
            return Math.Min(ms, LspDiagnosticsMaxTimeoutMs);
        }

        /// <summary>5a5581e6: the template extensions get_solution_info's tplSearchPaths covers (.red: *.tp?, *.tpl, *.tpw).</summary>
        internal static readonly string[] TemplateExtensions = { ".tpl", ".tpw" };

        /// <summary>
        /// 9e1bd280: appended to a solution tool's "no solution" error. When the workspace follows the IDE and the
        /// IDE has no solution open, says so (and which solution it had), rather than leaving the agent to guess
        /// whether this tab is broken. Empty otherwise.
        /// </summary>
        private string NoSolutionSuffix()
        {
            try
            {
                var info = _workspace as ISolutionSourceInfo;
                var src = info != null ? info.SolutionSource : null;
                if (src == null || src.Source != SolutionSourceSnapshot.None) return "";
                return " No solution is open in the IDE"
                    + (string.IsNullOrEmpty(src.SwitchedFrom) ? "" : " (it had " + src.SwitchedFrom + " open)")
                    + ". This tab follows the IDE: open a solution there.";
            }
            catch { return ""; }
        }

        /// <summary>
        /// 9e1bd280 run 1: ONE read of the solution and everything keyed on it, for one call. A workspace that can switch
        /// under a call (the standalone follows the IDE: ISolutionScopedWorkspace) builds it from one record read; the
        /// addin's members answer for its own current solution, as they always did, so its scope is just those members.
        /// <paramref name="withLibraryPaths"/>: the addin computes the index library paths only when asked.
        /// </summary>
        private SolutionScope SnapshotSolution(bool withLibraryPaths)
        {
            var scoped = _workspace as ISolutionScopedWorkspace;
            if (scoped != null) return scoped.Snapshot();
            var cfg = _workspace.CurrentVersionConfig;
            var info = _workspace as ISolutionSourceInfo;
            var noteSource = _workspace as IVersionNoteSource;
            return new SolutionScope
            {
                Source = info != null ? info.SolutionSource : null,
                SolutionPath = _workspace.CurrentSolutionPath,
                Version = cfg,
                VersionNote = noteSource != null ? noteSource.VersionNote : VersionNoteForAddin(cfg),
                Red = _workspace.RedFile,
                DbPath = _workspace.CurrentDbPath,
                IndexLibraryPaths = withLibraryPaths ? _workspace.BuildIndexLibraryPaths() : null
            };
        }

        /// <summary>9e1bd280: after the followed solution switched, say from which and when.</summary>
        private static void AddSwitch(Dictionary<string, object> result, SolutionSourceSnapshot source)
        {
            if (source == null || string.IsNullOrEmpty(source.SwitchedFrom)) return;
            result["switchedFrom"] = source.SwitchedFrom;
            if (source.SwitchedAt.HasValue)
                result["switchedAt"] = source.SwitchedAt.Value.ToString("yyyy-MM-dd HH:mm:ss");
        }

        /// <summary>
        /// 5a5581e6: add <paramref name="key"/> ('absoluteSearchPaths') - <paramref name="paths"/> anchored at
        /// <paramref name="baseDir"/> by RedFileService.AnchorAt, the rule resolution uses - leaving 'searchPaths' as the
        /// .red writes it, and list the entries that cannot be anchored (unexpanded %MACRO%, drive-relative on another
        /// drive) under <paramref name="unresolvedKey"/>. Omitted with no base folder.
        /// </summary>
        internal static Dictionary<string, object> WithAbsolutePaths(Dictionary<string, object> result, IEnumerable<string> paths, string baseDir,
                                                                     string key = "absoluteSearchPaths", string unresolvedKey = "unresolvedEntries")
        {
            var absolute = RedFileService.AnchorAll(paths, baseDir);
            if (absolute != null)
            {
                result[key] = absolute;
                result["baseDir"] = baseDir;
            }
            var unresolved = RedFileService.Unanchorable(paths, baseDir);
            if (unresolved.Count > 0)
                result[unresolvedKey] = unresolved;
            return result;
        }

        /// <summary>5a5581e6: 'alsoFoundIn' - the matches at a path other than <paramref name="chosen"/>, with their section.</summary>
        private static void AddAlsoFoundIn(Dictionary<string, object> result, IEnumerable<RedFileService.RedHit> hits, string chosen)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var h in hits)
                if (!string.Equals(h.Path, chosen, StringComparison.OrdinalIgnoreCase))
                    list.Add(new Dictionary<string, object> { { "section", h.Section }, { "path", h.Path } });
            if (list.Count > 0)
            {
                result["alsoFoundIn"] = list;
                result["alsoFoundInNote"] = "the same file name resolves elsewhere under another .red section or resolver - "
                    + "check which one the build you mean uses";
            }
        }

        /// <summary>5a5581e6: which .red, which folder and which sections a resolve_red_path / get_red_search_paths call means.</summary>
        private sealed class RedScope
        {
            public RedFileService Red;
            /// <summary>The solution snapshot this scope was built from: one read per call (9e1bd280 run 1).</summary>
            public SolutionScope Snap;
            public string BaseDir;
            public string[] Sections;
            public string Configuration;
            public string ConfigurationNote;
            public string ProjectNote;
            public string Error;
            public bool ExplicitSection;
            public bool ExplicitProject;

            /// <summary>The language server resolves as one configuration; its answer fits only when the IDE's is KNOWN to be that one.</summary>
            public bool LspMatchesConfiguration
            {
                get { return Configuration != null && string.Equals(Configuration, LspService.LspConfiguration, StringComparison.OrdinalIgnoreCase); }
            }

            public void Describe(Dictionary<string, object> result)
            {
                result["buildConfiguration"] = Configuration ?? "(unknown)";
                if (ConfigurationNote != null) result["configurationNote"] = ConfigurationNote;
                if (BaseDir != null) result["baseDir"] = BaseDir;
                if (ProjectNote != null) result["projectNote"] = ProjectNote;
            }
        }

        /// <summary>
        /// 5a5581e6: the scope of a .red lookup. Folder: the project's (project_name, or the solution's only project),
        /// else the solution's with a note. .red: that folder's own version-named one when it has one. Sections: the
        /// 'section' argument, else the IDE's active build configuration's, else Common only.
        /// </summary>
        private RedScope RedScopeFor(Dictionary<string, object> args)
        {
            return RedScopeFor(args, SnapshotSolution(false));
        }

        /// <summary>
        /// As above for a solution the caller already snapshotted (9e1bd280 run 1): the folder, .red, version and
        /// configuration all come from <paramref name="snap"/>, read once - never from a second read of the followed
        /// solution.
        /// </summary>
        private RedScope RedScopeFor(Dictionary<string, object> args, SolutionScope snap)
        {
            string sln = snap.SolutionPath;
            var scope = new RedScope { Snap = snap };
            string project = McpJsonRpc.GetString(args, "project_name", "");
            scope.ExplicitProject = !string.IsNullOrEmpty(project);
            string projectNote, projectError;
            scope.BaseDir = RedResolution.ProjectDirectory(sln, project, out projectNote, out projectError);
            if (projectError != null) { scope.Error = projectError; return scope; }
            scope.ProjectNote = projectNote;

            scope.Red = snap.Red;
            if (scope.Red != null && scope.BaseDir != null)
                scope.Red = RedFileService.ForProjectDirectory(scope.BaseDir, scope.Red);

            scope.Configuration = ActiveBuildConfiguration(sln, out scope.ConfigurationNote);
            string section = McpJsonRpc.GetString(args, "section", "");
            scope.ExplicitSection = !string.IsNullOrEmpty(section);
            scope.Sections = scope.ExplicitSection ? new[] { section } : RedResolution.SectionsFor(scope.Configuration);
            return scope;
        }

        /// <summary>
        /// 5a5581e6: the build configuration ("Debug", "Release", ...) the IDE has for <paramref name="slnPath"/>, most
        /// live first (IdeSolutionPreferences.ResolveBuildConfiguration): the IDE in this process (the addin), the
        /// record the IDE publishes (the standalone), then its saved preferences\&lt;sln&gt;.&lt;hash&gt;.xml. Null, with a
        /// note, when none establishes it - the caller then searches Common only.
        /// </summary>
        /// <summary>
        /// The build configuration a CodeGraph index run resolves through (GH #245), the one resolve_red_path uses:
        /// the IDE's active configuration for <paramref name="slnPath"/>, or null when unknown (the indexer then
        /// keeps its old fixed section order). Never throws.
        /// </summary>
        internal static string BuildConfigurationForIndex(string slnPath)
        {
            try { string note; return ActiveBuildConfiguration(slnPath, out note); }
            catch { return null; }
        }

        private static string ActiveBuildConfiguration(string slnPath, out string note)
        {
            IdeSolutionRecord.BuildConfiguration inProcess = null;
            try { var p = IdeSolutionRecord.BuildConfigurationProvider; if (p != null) inProcess = p(); } catch { }
            IdeSolutionRecord.Details rec = null;
            var configDirs = new List<string>();
            try
            {
                if (IdeProcessId.HasValue)
                {
                    string recNote;
                    rec = IdeSolutionRecord.ReadDetailsCached(IdeProcessId.Value, out recNote);
                    if (rec != null && !string.IsNullOrEmpty(rec.ConfigDir) && SolutionVersionResolver.SamePath(rec.Solution, slnPath))
                        configDirs.Add(rec.ConfigDir);
                }
            }
            catch { }
            try
            {
                string ide = ClarionConfigDirectory.Resolve();
                if (!string.IsNullOrEmpty(ide) && !configDirs.Contains(ide)) configDirs.Add(ide);
            }
            catch { }

            string platform;
            string config = IdeSolutionPreferences.ResolveBuildConfiguration(slnPath, inProcess, rec, configDirs, out platform, out note);
            if (config == null)
                note += ", so only [Common] is searched; a match under any other section, or the language server's "
                      + LspService.LspConfiguration + " answer, is listed in alsoFoundIn";
            return config;
        }
        /// <summary>
        /// 0ce0b5e2: every answer that depends on the Clarion version says which one and what chose it - an INCLUDE
        /// "not found" means nothing until you know which Clarion's paths were searched. <paramref name="fromLsp"/>:
        /// the language server's version (what it was started with); else this host's version for the solution.
        /// </summary>
        private Dictionary<string, object> WithVersion(Dictionary<string, object> result, bool fromLsp)
        {
            return WithVersion(result, fromLsp, null);
        }

        /// <summary>As above; with <paramref name="snap"/>, the version of the solution the call snapshotted (9e1bd280
        /// run 1), not a re-read one.</summary>
        private Dictionary<string, object> WithVersion(Dictionary<string, object> result, bool fromLsp, SolutionScope snap)
        {
            try
            {
                string name, note, warning;
                if (fromLsp)
                {
                    name = LspService.RunningVersionName;
                    note = LspService.RunningVersionNote;
                    warning = LspService.RunningVersionWarning;
                }
                else if (snap != null)
                {
                    name = snap.Version != null ? snap.Version.Name : null;
                    note = snap.VersionNote;
                    warning = null;   // get_solution_info carries it; not re-read on every lookup
                }
                else
                {
                    var cfg = _workspace != null ? _workspace.CurrentVersionConfig : null;
                    var noteSource = _workspace as IVersionNoteSource;
                    name = cfg != null ? cfg.Name : null;
                    note = noteSource != null ? noteSource.VersionNote : VersionNoteForAddin(cfg);
                    warning = null;   // get_solution_info carries it; not re-read on every lookup
                }
                if (name == null && note == null) return result;
                result["clarionVersion"] = name ?? "(none)";
                if (!string.IsNullOrEmpty(note)) result["clarionVersionChosenBy"] = note;
                if (!string.IsNullOrEmpty(warning)) result["clarionVersionWarning"] = warning;
            }
            catch { }
            return result;
        }

        /// <summary>The addin's account of its version: the IDE's own Build &gt; Set Clarion Version, which the IDE
        /// restores from the solution's saved choice when it opens it (0ce0b5e2).</summary>
        private static string VersionNoteForAddin(ClarionVersionConfig shown)
        {
            try
            {
                var sel = EffectiveClarionVersion.Resolve();
                string line = sel.Describe();
                if (shown != null && sel.Config != null && !string.Equals(shown.Name, sel.Config.Name, StringComparison.Ordinal))
                    line += " (NOTE: this pane shows " + shown.Name + ")";
                return line;
            }
            catch { return null; }
        }

        /// <summary>
        /// The "not running" error for the lsp_* tools that auto-start, carrying the REASON the
        /// start did not happen (77aceec5). It used to be a bare "LSP not running", which sent the
        /// caller to lsp_start - which then blamed the handshake - when the answer was simply that
        /// no solution was known.
        /// </summary>
        private static string LspNotRunningError(LspStartResult start)
        {
            if (start == null || start.IsRunning)
                return "Error: LSP not running. Call lsp_start for a diagnostic.";
            return "Error: LSP not running - " + start.DescribeWhyNotRunning();
        }

        private string FormatLspResult(Dictionary<string, object> response)
        {
            if (response == null) return "Error: no response from LSP (timeout)";

            if (response.ContainsKey("error"))
            {
                var error = response["error"];
                return "LSP Error: " + McpJsonRpc.Serialize(error);
            }

            if (response.ContainsKey("result"))
            {
                var result = response["result"];
                if (result == null) return "(no result)";
                return McpJsonRpc.Serialize(result);
            }

            return McpJsonRpc.Serialize(response);
        }

        #endregion

        #region Dictionary Helpers

        /// <summary>
        /// Find an open DDDataDictionary object by iterating open ViewContents.
        /// Returns the DCT property of the first DataDictionaryViewContent found.
        /// </summary>
        /// <summary>
        /// The dictionary open in the IDE, or null. The reflection walk that used to live here
        /// (WorkbenchSingleton -> ViewContentCollection -> DataDictionaryViewContent -> private
        /// "DCT") moved to IIdeProbeService (ticket d051fbd1) so this file names no IDE type.
        /// Returns null in a host without an IDE, which every caller already handles - it is the
        /// same answer they got when no dictionary was open.
        /// </summary>
        private object FindOpenDictionary()
        {
            return _ideProbe != null ? _ideProbe.FindOpenDictionary() : null;
        }

        #endregion

        #region CodeGraph Helpers

        /// <summary>
        /// Shared body for index_codegraph. onProgress is null on the plain (buffered)
        /// path; when the client sent a progressToken it receives (weighted %, message)
        /// per structured indexer event. Both paths write the always-on per-solution run
        /// transcript (%APPDATA%\ClarionAssistant\codegraph-index-&lt;solution&gt;.log)
        /// for parity with the in-IDE RunIndex path.
        /// </summary>
        private object ExecuteIndexCodeGraph(Dictionary<string, object> args, Action<double, string> onProgress)
        {
            string slnPath = McpJsonRpc.GetString(args, "sln_path");
            // 583abdec review M1 (security): an EXPLICIT sln_path is caller input, so the path policy (GH #266) judges it
            // FIRST - before File.Exists, the run gate, the solution scope or any other I/O on it. File.Exists on a UNC
            // path is an SMB connection, which hands the share this user's NTLM credentials; a path outside every
            // allowed root is refused like read_file refuses it. The database it would write is gated for WRITE.
            bool explicitSln = !string.IsNullOrEmpty(slnPath);
            if (explicitSln)
            {
                string slnRefusal = McpPathGate.GatePath("index_codegraph", slnPath, PathAccess.Read, _workspace, out slnPath);
                if (slnRefusal != null) return slnRefusal;
            }
            // 9e1bd280 run 1: ONE read of the solution, its .red and its library paths, taken here - a switch between
            // this and the set-up below indexed A's db with B's .red and library paths.
            SolutionScope snap = _workspace != null ? SnapshotSolution(true) : null;
            if (string.IsNullOrEmpty(slnPath) && snap != null)
                slnPath = snap.SolutionPath;
            if (string.IsNullOrEmpty(slnPath))
                return "Error: no solution path provided and no solution is open in the IDE.";

            string dbPath = Path.Combine(
                Path.GetDirectoryName(slnPath),
                Path.GetFileNameWithoutExtension(slnPath) + ".codegraph.db");
            if (explicitSln)
            {
                string dbRefusal = McpPathGate.GatePath("index_codegraph", dbPath, PathAccess.Write, _workspace, out dbPath);
                if (dbRefusal != null) return dbRefusal;
            }

            if (!File.Exists(slnPath))
                return "Error: solution file not found: " + slnPath;

            bool incremental = McpJsonRpc.GetString(args, "incremental") != "false";

            // Cross-entry-point gate: RunIndex (header buttons / index_solution) may already
            // be writing this database. Refuse BEFORE opening the run log so this call can't
            // rotate the active run's transcript out from under it.
            string indexHolder;
            if (!IndexRunGate.TryEnter(dbPath, out indexHolder))
                return "Error: an index run is already in progress for this solution's database ("
                    + dbPath + ") — held by " + indexHolder
                    + ". Wait for it to finish before starting another.";

            var runLog = new IndexRunLog(Path.GetFileNameWithoutExtension(slnPath));
            try
            {
                SymbolIndex.Release(dbPath);   // completion's read-only handle (1c685f2e) - never across a write open
                {
                    // 583abdec: the index runs in clarion-indexer.exe (64-bit), never inside this host - in the IDE
                    // pane that host is the 32-bit Clarion.exe, which ran out of memory on a large solution.
                    var indexer = new OutOfProcessIndexer();
                    // PARITY with RunIndex/index_solution: same active .red, same library
                    // paths. This handler used to pass neither, so the same db was more or
                    // less complete depending on which tool indexed last (ticket d1a0aea6).
                    // 9e1bd280 run 1: from the snapshot taken at the top of this call. Run 2: an explicit sln_path that
                    // is not the followed solution gets ITS OWN scope (version, .red, library paths) in the standalone,
                    // never the followed one's. The addin keeps its per-project ActiveRedFileService.
                    IndexRunGate.PauseBeforeSetUpForTest();
                    RedFileService red = null;
                    List<string> libPaths = null;
                    if (snap != null)
                    {
                        var scopedWs = _workspace as ISolutionScopedWorkspace;
                        if (scopedWs != null)
                        {
                            var own = SolutionVersionResolver.SamePath(slnPath, snap.SolutionPath) ? snap : scopedWs.ScopeFor(slnPath);
                            red = own.Red;
                            libPaths = own.IndexLibraryPaths;
                        }
                        else
                        {
                            red = _workspace.ActiveRedFileService;
                            libPaths = snap.IndexLibraryPaths;
                        }
                    }
                    runLog.WriteLine("Redirection file: " + (red != null && red.RedFilePath != null ? red.RedFilePath : "(none)")
                        + " (for " + slnPath + ")");
                    runLog.WriteLine("Indexer process: " + (indexer.ExePath ?? "(addin folder unknown)"));
                    indexer.OnProgress += msg => runLog.WriteLine(msg);
                    if (onProgress != null)
                    {
                        indexer.OnProgressEvent += ev => onProgress(
                            ClarionCodeGraph.Graph.IndexProgressEvent.WeightedPercent(ev),
                            DescribeIndexEvent(ev));
                    }

                    string buildConfiguration = BuildConfigurationForIndex(slnPath);
                    var result = indexer.Run(new IndexRunRequest
                    {
                        SlnPath = slnPath,
                        DbPath = dbPath,
                        Incremental = incremental,
                        Red = red,
                        BuildConfiguration = buildConfiguration,
                        LibraryPaths = libPaths
                    });

                    // #244 item 3: the headline and the coverage block say when most of the solution did
                    // not resolve, instead of "indexed successfully" over a near-empty graph.
                    return result.Headline + "\n" + string.Format(
                        "  Solution: {0}\n" +
                        "  Projects: {1}\n" +
                        "  Files: {2}\n" +
                        "  Symbols: {3}\n" +
                        "  Relationships: {4}\n" +
                        "  Duration: {5}ms\n" +
                        "  Database: {6}\n" +
                        "  Mode: {7}\n" +
                        "  Redirection: {9}\n" +
                        "  Log: {8}",
                        Path.GetFileName(slnPath), result.ProjectCount, result.FileCount,
                        result.SymbolCount, result.RelationshipCount, result.DurationMs, dbPath,
                        result.ModeText,
                        // LogPath is null when the log could not be opened (e.g. another index
                        // run holds the per-solution file) — say so instead of a bare "Log: ".
                        runLog.LogPath ?? "(no log written — another index run may hold the log file)",
                        red != null && red.RedFilePath != null ? red.RedFilePath : "(none)")
                        + "\n  Build configuration: " + (buildConfiguration ?? "(unknown - .red sections Common, Debug, Release)")
                        + "\n" + result.CoverageText()
                        + (indexer.FallbackWarning != null ? "\n  " + indexer.FallbackWarning : "");
                }
            }
            catch (Exception ex)
            {
                // 583abdec review L3: the whole message (the child's full stderr tail) goes to the run log; the caller
                // gets the headline, the last few lines, each cut short, and where the rest is.
                runLog.WriteLine("FAILED: " + ex.Message);
                return OutOfProcessIndexer.McpFailureReply(ex, runLog.LogPath);
            }
            finally
            {
                runLog.Dispose();
                IndexRunGate.Exit(dbPath);
            }
        }

        /// <summary>One-line human description of a structured indexer event for MCP progress messages.</summary>
        private static string DescribeIndexEvent(ClarionCodeGraph.Graph.IndexProgressEvent ev)
        {
            // Message-carrying events (start latency, finishing-tail heartbeats) are
            // already display text — pass them through so the activity isn't discarded.
            if (!string.IsNullOrEmpty(ev.Message)) return ev.Message;

            string file = string.IsNullOrEmpty(ev.CurrentFile) ? "" : ev.CurrentFile + " ";
            string proj = string.IsNullOrEmpty(ev.ProjectName) ? "" : " [" + ev.ProjectName + "]";
            switch (ev.Phase)
            {
                case ClarionCodeGraph.Graph.IndexProgressEvent.PhaseParsing:
                    return "Parsing " + file + "(" + ev.FilesDone + "/" + ev.FilesTotal + ")" + proj;
                case ClarionCodeGraph.Graph.IndexProgressEvent.PhaseResolving:
                    return "Resolving relationships: " + file + "(" + ev.FilesDone + "/" + ev.FilesTotal + ")" + proj;
                default:
                    return "Finalizing (inheritance/uses_type/includes)";
            }
        }

        private string FindCodeGraphDb()
        {
            // First: check the solution selected in the solution bar
            if (_workspace != null)
            {
                string dbPath = _workspace.CurrentDbPath;
                if (!string.IsNullOrEmpty(dbPath) && File.Exists(dbPath))
                    return dbPath;
            }

            // Fallback: find .codegraph.db near the currently open file
            try
            {
                // Explicit null check, not a swallowed NullReferenceException. This fallback
                // only exists to walk up from the OPEN DOCUMENT, which a host with no editor
                // does not have; the _workspace path above is the one that answers there.
                // It worked by accident before - the catch below ate the NRE - and an
                // accident is not a contract (ticket d051fbd1).
                if (_editorService == null) return null;
                string activePath = _editorService.GetActiveDocumentPath();
                if (!string.IsNullOrEmpty(activePath))
                {
                    string dir = Path.GetDirectoryName(activePath);
                    while (!string.IsNullOrEmpty(dir))
                    {
                        var dbFiles = Directory.GetFiles(dir, "*.codegraph.db");
                        if (dbFiles.Length > 0) return dbFiles[0];

                        // Check for .sln in this dir
                        var slnFiles = Directory.GetFiles(dir, "*.sln");
                        if (slnFiles.Length > 0)
                        {
                            string slnName = Path.GetFileNameWithoutExtension(slnFiles[0]);
                            string dbPath = Path.Combine(dir, slnName + ".codegraph.db");
                            if (File.Exists(dbPath)) return dbPath;
                        }

                        dir = Path.GetDirectoryName(dir);
                    }
                }
            }
            catch { }

            return null;
        }

        private object ExecuteCodeGraphQuery(string dbPath, string sql)
        {
            try
            {
                string connStr = "Data Source=" + dbPath + ";Version=3;Read Only=True;Journal Mode=WAL;";
                using (var conn = new SQLiteConnection(connStr))
                {
                    conn.Open();
                    CallerSqlGuard.Apply(conn);   // no ATTACH / VACUUM INTO / directory pragmas from the caller's SQL
                    using (var cmd = new SQLiteCommand(sql, conn))
                    {
                        using (var reader = cmd.ExecuteReader())
                        {
                            var sb = new StringBuilder();
                            int colCount = reader.FieldCount;

                            // Header
                            for (int i = 0; i < colCount; i++)
                            {
                                if (i > 0) sb.Append("\t");
                                sb.Append(reader.GetName(i));
                            }
                            sb.AppendLine();

                            // Rows
                            int rowCount = 0;
                            while (reader.Read() && rowCount < 500)
                            {
                                for (int i = 0; i < colCount; i++)
                                {
                                    if (i > 0) sb.Append("\t");
                                    sb.Append(reader.IsDBNull(i) ? "" : reader.GetValue(i).ToString());
                                }
                                sb.AppendLine();
                                rowCount++;
                            }

                            if (rowCount == 0)
                                return "Query returned 0 rows.";

                            sb.AppendLine("(" + rowCount + " rows)");
                            return sb.ToString();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                return "SQL Error: " + ex.Message;
            }
        }

        #endregion

        #region Build Helpers

        // Build tools that compile CLARION SOURCE, and therefore must see unsaved CA Editor edits.
        // Deliberately excludes build_com_project (compiles a C# project — Clarion source is irrelevant
        // to it) and the bare run_command passthrough, where toolName is null: flushing editors as a side
        // effect of an arbitrary command the user asked to run would be a surprising write.
        private static readonly HashSet<string> ClarionSourceBuildTools =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "build_solution", "build_app", "generate_source" };

        /// <summary>GH #204: what build_app / generate_source run ClarionCL on, and the project it generates.</summary>
        private sealed class ClarionClTarget
        {
            /// <summary>The .app ClarionCL is given; null when the project has none (it is then refused).</summary>
            public string AppPath;
            /// <summary>The .cwproj read for kind and output; null when there is none beside the .app.</summary>
            public ClarionProjectInfo Project;
            public string Error;

            public string Describe()
            {
                if (Project != null) return ClarionBuildTarget.Describe(Project);
                return "PROJECT: no " + Path.GetFileNameWithoutExtension(AppPath ?? "") + ".cwproj beside " + AppPath
                     + "; project kind and OUTPUT path not resolved\n";
            }
        }

        /// <summary>
        /// GH #204: resolve 'project_path' (a .cwproj; also accepted in 'app_path') or 'app_path' (default: the IDE's
        /// active app) to the .app ClarionCL generates and the .cwproj that describes the output. Configuration: the
        /// IDE's active one for the followed solution; .red: that solution's, superseded by the project folder's own.
        /// </summary>
        private ClarionClTarget ResolveClarionClTarget(string toolName, Dictionary<string, object> args)
        {
            string appPath = McpJsonRpc.GetString(args, "app_path", null);
            string projectPath = McpJsonRpc.GetString(args, "project_path", null);
            // b8f9431c H1: both caller-named paths go through the #266 path policy, as read_file, BEFORE any File.Exists
            // or parse (a UNC path is never touched). The default (the IDE's active app) is the developer's own.
            // N3: DELIBERATELY the READ gate, not Write. ClarionCL /ag generates into the developer's own app folder, as the
            // IDE's own Generate does, and an app outside the solution folder (a read-only project folder) must still
            // generate. What is written is the template engine's output for that app's own modules; no caller-chosen file
            // is written. What WE write before the run - dirty CA Editor tabs - goes through the Write gate (RunBuildProcess).
            if (!string.IsNullOrEmpty(appPath))
            {
                string refusal = McpPathGate.GatePath(toolName, appPath, PathAccess.Read, _workspace, out appPath);
                if (refusal != null) return new ClarionClTarget { Error = refusal };
            }
            if (!string.IsNullOrEmpty(projectPath))
            {
                string refusal = McpPathGate.GatePath(toolName, projectPath, PathAccess.Read, _workspace, out projectPath);
                if (refusal != null) return new ClarionClTarget { Error = refusal };
            }
            if (string.IsNullOrEmpty(projectPath) && !string.IsNullOrEmpty(appPath)
                && appPath.EndsWith(".cwproj", StringComparison.OrdinalIgnoreCase))
            {
                projectPath = appPath;
                appPath = null;
            }

            var t = new ClarionClTarget();
            var snap = SnapshotSolution(false);
            string configNote;
            string configuration = ActiveBuildConfiguration(snap.SolutionPath, out configNote);
            var solutionApps = ClarionBuildTarget.SolutionItemApps(snap.SolutionPath);

            if (!string.IsNullOrEmpty(appPath) && !File.Exists(appPath))
            {
                t.Error = "Error: .app file not found: " + appPath;
                return t;
            }

            if (!string.IsNullOrEmpty(projectPath))
            {
                if (!File.Exists(projectPath)) { t.Error = "Error: project file not found: " + projectPath; return t; }
                t.Project = ClarionBuildTarget.Inspect(projectPath, configuration, snap.Red, solutionApps);
                if (t.Project.Error != null) { t.Error = "Error: " + t.Project.Error; return t; }
                // An explicit app_path names the .app that generates this project wherever it lives.
                t.AppPath = !string.IsNullOrEmpty(appPath) ? appPath : t.Project.AppPath;
                return t;
            }

            if (string.IsNullOrEmpty(appPath))
            {
                var appInfo = _appTree.GetAppInfo();
                if (appInfo != null && appInfo.ContainsKey("fileName"))
                    appPath = appInfo["fileName"]?.ToString();
            }
            if (string.IsNullOrEmpty(appPath) || !File.Exists(appPath))
            {
                t.Error = "Error: No app_path or project_path provided and no .app file is currently open in the IDE.";
                return t;
            }

            t.AppPath = appPath;
            string cwproj = ClarionBuildTarget.CwprojForApp(appPath);
            if (cwproj != null)
            {
                var info = ClarionBuildTarget.Inspect(cwproj, configuration, snap.Red, solutionApps);
                if (info.Error == null) t.Project = info;
            }
            return t;
        }

        /// <summary>
        /// b8f9431c L6: a ClarionCL run's timeout, 1 s to <see cref="McpUiTimeoutPolicy.MaxForwardedSeconds"/> (3600) - the
        /// longest the plugin's server lets a forwarded call run (it waits that plus its margin), so the IDE never runs on
        /// after that client has given up on it.
        /// </summary>
        internal static int CapBuildTimeout(int seconds)
        {
            if (seconds < 1) return 1;
            return seconds > McpUiTimeoutPolicy.MaxForwardedSeconds ? McpUiTimeoutPolicy.MaxForwardedSeconds : seconds;
        }

        /// <summary>b8f9431c L1: an optional on/off switch value: null/empty stays null, "on"/"off" (any case) is
        /// normalised to lower case, anything else is the refusal text.</summary>
        internal static string OnOffArgument(string name, ref string value)
        {
            if (string.IsNullOrEmpty(value)) { value = null; return null; }
            string v = value.Trim();
            if (string.Equals(v, "on", StringComparison.OrdinalIgnoreCase)) { value = "on"; return null; }
            if (string.Equals(v, "off", StringComparison.OrdinalIgnoreCase)) { value = "off"; return null; }
            return "Error: " + name + " must be 'on' or 'off' (or omitted to use the app's setting); nothing was run.";
        }

        /// <summary>GH #204: every .cwproj of <paramref name="slnPath"/>, read for kind and output (empty when the .sln can't be parsed).</summary>
        private List<ClarionProjectInfo> SolutionProjectsFor(string slnPath)
        {
            var result = new List<ClarionProjectInfo>();
            List<ClarionCodeGraph.Parsing.Models.SolutionProject> projects;
            try { projects = new ClarionCodeGraph.Parsing.SolutionParser().Parse(slnPath); }
            catch { return result; }
            var snap = SnapshotSolution(false);
            string configNote;
            string configuration = ActiveBuildConfiguration(slnPath, out configNote);
            var solutionApps = ClarionBuildTarget.SolutionItemApps(slnPath);
            foreach (var p in projects)
            {
                if (!File.Exists(p.CwprojPath))
                {
                    result.Add(new ClarionProjectInfo { CwprojPath = p.CwprojPath, ProjectName = p.Name, Error = "project file not found: " + p.CwprojPath });
                    continue;
                }
                result.Add(ClarionBuildTarget.Inspect(p.CwprojPath, configuration, snap.Red, solutionApps));
            }
            return result;
        }

        /// <summary>GH #204: the refusal for a target with no .app to generate from, or null when ClarionCL can run.</summary>
        private string ClarionClRefusal(string toolName, ClarionClTarget target)
        {
            if (target.AppPath != null || target.Project == null) return null;
            return ClarionBuildTarget.Refusal(toolName, target.Project, FindMSBuild(), _workspace.GetClarionInstallPath());
        }

        /// <summary>b8f9431c N1: the result line naming the dirty CA Editor tabs the save-before-build did NOT save (the
        /// path policy refuses to write them). Empty when there are none.</summary>
        internal static string SaveBeforeBuildSkippedNote(IList<string> skipped)
        {
            if (skipped == null || skipped.Count == 0) return "";
            return "NOT SAVED before the run (the Clarion Assistant path policy refuses to write "
                + (skipped.Count == 1 ? "this file" : "these files") + "; the tab keeps its unsaved edits, and ClarionCL read the "
                + "file as it is on disk - save it yourself if you mean to): " + string.Join("; ", skipped) + "\n";
        }

        private string RunBuildProcess(string fileName, string arguments, string workingDirectory, int timeoutSeconds, string toolName = null, string targetFile = null, bool exitCodeIsErrorCount = false,
                                       Func<string> resultPreamble = null)
        {
            // GH #204: ClarionCL /ag only generates. Its tools say so in the headline, never "BUILD SUCCEEDED".
            bool generateOnly = toolName != null && ClarionSourceBuildTools.Contains(toolName);
            // Evaluated AFTER the process ends, so the PROJECT/OUTPUT lines show the file as it is now.
            Func<string> preamble = () =>
            {
                if (resultPreamble == null) return "";
                try { return resultPreamble() ?? ""; }
                catch (Exception ex) { return "PROJECT: could not be described: " + ex.Message + "\n"; }
            };

            // Flush unsaved CA Editor tabs before ClarionCL reads the files off disk.
            //
            // The IDE's own toolbar build is covered by SaveSourceEditorsBeforeBuildCommand, which hangs off
            // ProjectService.StartBuild. These tools never go near that: they shell straight out to
            // ClarionCL.exe, so StartBuild is never raised and that hook never runs. The result was that
            // asking the assistant to build compiled the last SAVED version of a file still being edited in
            // the CA Editor — silently, and indistinguishably from a real compile error or its absence.
            //
            // Racy by nature (the mirror is written on the UI thread, we read it here on the MCP thread),
            // but benignly so: the page pushes fileState on every edit and is explicitly not debounced, so
            // the worst case is text from moments ago rather than stale-since-last-save. Best-effort — a
            // failure here must never block the build the user actually asked for.
            //
            // b8f9431c N1: through the #266 WRITE gate, per tab. A dirty tab on a file the policy refuses to write
            // (.vscode\tasks.json, CLAUDE.md, a template under the Clarion root) is NOT saved: it stays dirty and the
            // result names it, so the developer saves it themselves if they mean to.
            string skippedNote = "";
            if (toolName != null && ClarionSourceBuildTools.Contains(toolName))
            {
                try
                {
                    if (_ideProbe != null)
                    {
                        string gateTool = toolName + " (save before build)";
                        var skipped = _ideProbe.SaveAllDirtyEditors(p =>
                        {
                            string canonical;
                            return McpPathGate.GatePath(gateTool, p, PathAccess.Write, _workspace, out canonical);
                        });
                        skippedNote = SaveBeforeBuildSkippedNote(skipped);
                    }
                }
                catch (Exception ex) { if (DiagnosticLog != null) DiagnosticLog("[save-before-build] " + toolName + " pre-flush failed: " + ex.Message); }
            }
            if (skippedNote.Length > 0)
            {
                var inner = resultPreamble;
                resultPreamble = () => skippedNote + (inner != null ? inner() ?? "" : "");
            }

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                if (!string.IsNullOrEmpty(workingDirectory) && Directory.Exists(workingDirectory))
                    startInfo.WorkingDirectory = workingDirectory;

                var output = new StringBuilder();
                var errors = new StringBuilder();
                int errorCount = 0;
                int warningCount = 0;

                using (var process = new Process { StartInfo = startInfo })
                {
                    process.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data == null) return;
                        output.AppendLine(e.Data);
                        string line = e.Data;
                        // Count errors and warnings from build output
                        if (line.IndexOf(": error ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            line.IndexOf(": error(", StringComparison.OrdinalIgnoreCase) >= 0)
                            errorCount++;
                        else if (line.IndexOf(": warning ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 line.IndexOf(": warning(", StringComparison.OrdinalIgnoreCase) >= 0)
                            warningCount++;
                    };

                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data != null)
                            errors.AppendLine(e.Data);
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    bool exited = process.WaitForExit(timeoutSeconds * 1000);

                    if (!exited)
                    {
                        try { process.Kill(); } catch { }
                        return string.Format("Error: Build timed out after {0} seconds.\n{2}\nPartial output:\n{1}", timeoutSeconds, output.ToString(), preamble());
                    }

                    var result = new StringBuilder();
                    bool success = process.ExitCode == 0;

                    // ClarionCL doesn't emit MSBuild-shaped ": error " lines, so the pattern
                    // counter above sees nothing and a failed run would report "Errors: 0".
                    // Its exit code is the error count instead (observed: 1 error -> exit 1,
                    // 3 template parse errors -> exit 3, success -> 0; consistent with the
                    // behaviour documented in the C7-era Advanced Topics guide). Errors only —
                    // one integer can't also carry warnings, so those still rely on patterns.
                    if (exitCodeIsErrorCount && !success)
                        errorCount = process.ExitCode;

                    result.AppendLine(generateOnly ? ClarionBuildTarget.GenerationHeadline(success) : (success ? "BUILD SUCCEEDED" : "BUILD FAILED"));
                    result.AppendLine(string.Format("Exit code: {0} | Errors: {1} | Warnings: {2}", process.ExitCode, errorCount, warningCount));
                    result.AppendLine(string.Format("Command: {0} {1}", fileName, arguments));
                    // A locked .app (GH #204) fails exactly like a real generation error; say which it is
                    // up front, where a caller reads first, rather than leaving it buried in the output.
                    // Deliberately NOT gated on the exit code: nobody has confirmed ClarionCL exits
                    // non-zero on GENE000 "(status 32)", and the signature only ever appears on a
                    // failure anyway, so gating it could only hide the message.
                    string lockDiagnosis = ClarionClDiagnosis.DescribeAppLock(output.ToString() + errors.ToString());
                    if (lockDiagnosis != null) result.AppendLine(lockDiagnosis);
                    if (generateOnly) result.AppendLine(ClarionBuildTarget.GenerateOnlyNote);
                    result.Append(preamble());
                    result.AppendLine();

                    if (output.Length > 0)
                        result.Append(output.ToString());

                    if (errors.Length > 0)
                    {
                        result.AppendLine("\n--- STDERR ---");
                        result.Append(errors.ToString());
                    }

                    // Log trace for recursive self-improvement
                    if (_traceService != null && !string.IsNullOrEmpty(toolName))
                        _traceService.LogBuildResult(toolName, targetFile ?? workingDirectory, result.ToString(), success, errorCount, warningCount);

                    return result.ToString();
                }
            }
            catch (Exception ex)
            {
                return "Error launching build process: " + ex.Message;
            }
        }

        private static string FindMSBuild()
        {
            // Search common MSBuild locations in priority order
            string[] searchPaths = new[]
            {
                @"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
                @"C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe",
                @"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe",
                @"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe",
                @"C:\Program Files\Microsoft Visual Studio\2019\Community\MSBuild\Current\Bin\MSBuild.exe",
                @"C:\Program Files\Microsoft Visual Studio\2019\Professional\MSBuild\Current\Bin\MSBuild.exe",
                @"C:\Program Files\Microsoft Visual Studio\2019\Enterprise\MSBuild\Current\Bin\MSBuild.exe",
                @"C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
            };

            foreach (var path in searchPaths)
            {
                if (File.Exists(path))
                    return path;
            }

            // Fallback: try vswhere.exe to find MSBuild
            try
            {
                string vswhere = @"C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe";
                if (File.Exists(vswhere))
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = vswhere,
                        Arguments = "-latest -requires Microsoft.Component.MSBuild -find MSBuild\\**\\Bin\\MSBuild.exe",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    };

                    using (var process = Process.Start(startInfo))
                    {
                        string result = process.StandardOutput.ReadLine();
                        process.WaitForExit(5000);
                        if (!string.IsNullOrEmpty(result) && File.Exists(result))
                            return result;
                    }
                }
            }
            catch { }

            return null;
        }

        #endregion

        #region Path policy (GH #266)

        /// <summary>Appended to the file tools' descriptions: the model must know a refusal is a boundary, not a missing file.</summary>
        // GH #205: what write_file / append_to_file do about a file that is open in an IDE editor tab (OpenTabGuard).
        private const string OpenTabNote =
            "If the file is open in a NATIVE Clarion editor tab (which keeps its own buffer, so a save there would put the old " +
            "text back): a tab with NO unsaved changes is reloaded from disk after the write (caret line kept; its undo history " +
            "starts afresh); a tab WITH unsaved changes makes the call refuse ('Error: <file> is open in the Clarion editor with " +
            "unsaved changes; save or close it there first'), nothing written - ask the developer to save or close it there, do " +
            "not just retry. A file open in the CA Editor is written; the CA Editor shows a 'File changed on disk' notice and offers " +
            "a reload. When no IDE can be asked, the file is written and the result says open tabs could not be checked.";

        private const string OpenTabOverrideArgNote =
            "Optional, default false. 'true' writes even though a native Clarion editor tab holds this file with unsaved changes. " +
            "That tab is NOT reloaded (it would lose its edits), so saving it there WILL overwrite this write; the result warns. " +
            "Use only with the developer's explicit go-ahead.";

        private const string PathScopeNote =
            "Scoped by the Clarion Assistant path policy: only paths inside the allowed roots are accepted. Readable: the open solution " +
            "and its project folders, the Clarion root and IDE install, the .red search folders, Clarion Assistant's own data folder and " +
            "the Mcp.AllowedRoots setting. WRITABLE: only the solution folder (and Mcp.AllowedRoots) - the Clarion root, .red and project " +
            "folders outside the solution are read-only, and .sln/.cwproj/.red (and files a .red includes)/clarion-assistant.json/" +
            "ClarionProperties.xml are never written by these tools (they define the scope; the developer edits them), nor are files " +
            "that make tools run commands (.git\\*, a bare repo's HEAD/config/hooks, .gitattributes, .gitmodules, .mcp.json, " +
            ".vscode\\tasks|settings|launch.json, *.code-workspace), nor instruction files later sessions follow (CLAUDE.md, " +
            "CLAUDE.local.md, AGENTS.md, AGENTS.override.md, GEMINI.md, .github\\copilot-instructions.md, .github\\**\\*.instructions.md), " +
            "nor assistant / MCP config (.vscode\\mcp.json, .cursor\\*, .cursorrules, .windsurfrules, .github\\prompts\\*.prompt.md, " +
            ".github\\agents\\*.agent.md, .github\\chatmodes\\*, .codex\\*, .gemini\\*). " +
            "UNC/network paths (unless Mcp.AllowedRoots names " +
            "them), .ssh/.aws folders, credential files, the user's Claude config (%USERPROFILE%\\.claude) and other users' profiles " +
            "are always refused; any other .claude folder (a project's CLAUDE.md, skills) is readable but never writable, except a " +
            "checkout under .claude\\worktrees. A refused path " +
            "returns an error starting 'Error: <tool> refused by the Clarion Assistant path policy'; when a setting can lift it the " +
            "error names Mcp.AllowedRoots, and built-in rules cannot be lifted at all. Report it to the developer; do not retry with " +
            "another spelling of the same path. Use your assistant's own Edit/Write tools for such a file (they ask the developer for " +
            "permission), or ask the developer; never use run_command or another tool to work around a refusal.";

        /// <summary>Appended to the Everything tools' descriptions.</summary>
        private const string SearchScopeNote =
            "Results outside the allowed roots are never returned, whatever the query or path says. Queries that name nothing ('*', '*.*') " +
            "are refused, max_results is capped at 1000, and a refusal is an error naming the setting that would allow it (Mcp.AllowedRoots), " +
            "not an empty result.";

        private static string BareWildcardRefusal(string tool, string query)
        {
            McpPathAudit.Write(tool, "DENY", query, "bare wildcard");
            return "Error: " + tool + " refused: the query '" + query + "' names nothing (a bare wildcard would enumerate the whole index). " +
                   "Include part of a file name, e.g. '*.clw' or 'Main'.";
        }

        private static string ScanNote(McpPathGate.ScopedResult r)
        {
            return r.ScanCapped ? " (stopped after scanning " + McpPathGate.ScanCap + " index entries; narrow the query)" : "";
        }

        #endregion

        #region Argument Helpers

        private static string GetStringArg(Dictionary<string, object> args, string key)
        {
            if (args.ContainsKey(key) && args[key] != null)
                return args[key].ToString();
            return null;
        }

        private static int GetIntArg(Dictionary<string, object> args, string key, int defaultValue = 0)
        {
            if (args.ContainsKey(key) && args[key] != null)
            {
                int val;
                if (int.TryParse(args[key].ToString(), out val))
                    return val;
            }
            return defaultValue;
        }

        private static bool GetBoolArg(Dictionary<string, object> args, string key, bool defaultValue = false)
        {
            if (args.ContainsKey(key) && args[key] != null)
            {
                bool val;
                if (bool.TryParse(args[key].ToString(), out val))
                    return val;
            }
            return defaultValue;
        }

        #endregion

        /// <summary>
        /// True when this host can actually drive the Clarion IDE. False in the standalone MCP
        /// server, where AppTreeFactory / IdeProbeFactory are left unset and no IEditorService is
        /// injected.
        /// </summary>
        private bool HasIde { get { return _definitionsOnly || _editorService != null || _appTree != null || _ideProbe != null; } }

        private void Register(McpTool tool)
        {
            // Do not advertise what this host cannot do. An MCP client reads the tool list as a
            // contract: registering get_active_file in a process with no editor means a caller asks
            // for the open document and gets a NullReferenceException, which is strictly worse than
            // the tool being absent - absent is a fact the client can plan around.
            if (tool != null && tool.IdeOnly && !HasIde) return;

            // The mirror image: something else is serving the editor-agnostic tools, so offering
            // them here too would advertise the SAME 59 tools under two prefixes. That is not
            // merely wasteful - it doubles the tool list a model must choose from, and the two
            // copies can disagree, because one reads the IDE's live solution and the other reads
            // whatever solution its own process was pointed at. One owner per tool.
            if (tool != null && _ideToolsOnly && !tool.IdeOnly) return;

            _tools[tool.Name] = tool;
        }

        #endregion
    }
}
