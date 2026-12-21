using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using ClarionAssistant.Dialogs;
using ClarionAssistant.Services;
using ClarionAssistant.Terminal;

namespace ClarionAssistant
{
    // Implements IWorkspaceContext / IUiDispatcher (ticket d051fbd1) so McpToolRegistry can
    // depend on interfaces rather than on this control. Every member was already public here;
    // the interfaces name what was already exposed, so this adds no behaviour and changes none.
    // The explicit implementations live at the end of the class, near the properties they use.
    public class AssistantChatControl : UserControl, Services.IWorkspaceContext, Services.IUiDispatcher
    {
        // Live-instance registry so ShutdownService can dispose this control's WebView2s ON THE UI THREAD
        // BEFORE native IDE teardown. Disposing the control chains to _header (HeaderWebView = HUD) and
        // _homeView (HomeWebView) and _schemaView (SchemaSourcesView), and _tabManager disposes its tab content.
        // Mirrors the ModernEmbeditorViewContent pattern. (Practically a singleton chat pad.)
        private static readonly List<AssistantChatControl> _instances = new List<AssistantChatControl>();

        // Tab system (MultiTerminal Panel-based pattern)
        private TabManager _tabManager;
        private Panel _tabStrip;    // custom-painted tab header strip (hidden when 1 tab)
        private Panel _contentArea; // holds all tab content controls
        private HomeWebView _homeView;

        // Header (WebView2)
        private HeaderWebView _header;
        // Schema Sources / Source Control: ONE panel for the pane, under the header (82938fc7).
        private SchemaSourcesView _schemaView;
        private Form _logForm;

        private McpServer _mcpServer;
        private McpToolRegistry _toolRegistry;
        private Services.KnowledgeService _knowledgeService;
        private Services.InstanceCoordinationService _instanceCoord;
        private readonly EditorService _editorService;
        private readonly ClarionClassParser _parser;
        private readonly SettingsService _settings;

        private string _mcpConfigPath;
        private bool _isDarkTheme = true;
        private System.Windows.Forms.Timer _instanceStateTimer;
        private System.Windows.Forms.Timer _statusLineTimer;
        private string _currentSlnPath;

        // Backend override captured from the dashboard dropdown on the most recent
        // launch-flavored action. Consumed by LaunchAssistantForTab when the async
        // renderer init completes. Not protected against a double-click race (user
        // dispatches action A then action B before A's WebView2 renderer finishes
        // initializing); if that becomes an issue, move consumption into the
        // synchronous per-handler tab-creation paths.
        private string _pendingLaunchBackend;
        // The dashboard dropdown's current value (d4e941e3). The COM Controls / IDE Addins tabs open project
        // terminals but have no dropdown of their own, so they launch with whatever the dashboard shows.
        private string _dashboardBackend;
        // What the header's SOLUTION field last showed: open in the IDE, or CA's last solution kept on (d4e941e3).
        private bool _solutionShownOpen;
        private ClarionVersionInfo _versionInfo;
        private ClarionVersionConfig _currentVersionConfig;
        private RedFileService _redFileService;
        // Last .red diagnostic shown in the header (re-pushed on HeaderReady in case LoadRedFile ran first).
        private string _redFileDisplay = "(not loaded)";
        private string _redFileCss = "warning";
        private DiffService _diffService;

        // LSP UI state: bottom status bar + stay-on-top diagnostics form
        private System.Windows.Forms.Timer _lspUiTimer;
        private Terminal.LspStatusBar _lspStatusBar;
        private Dialogs.DiagnosticsForm _diagForm;
        private readonly List<string> _lspActivityBuffer = new List<string>();
        private string _lastDiagFile;
        private int _lastDiagErrors = -1;
        private int _lastDiagWarnings = -1;
        // Tri-state guard: unknown and clean are BOTH 0/0, so the counts alone can't tell the
        // change detector that a file just resolved from "not analyzed" to "analyzed, clean".
        private bool _lastDiagKnown = true;
        private List<Services.LspClient.DiagnosticEntry> _lastDiagEntries;
        private bool? _lastMonacoThemeDark; // tracks CaEditorSettings.MonacoThemeDark for live-follow in PollLspUi

        public string CurrentSolutionPath { get { return _currentSlnPath; } }
        public SettingsService Settings { get { return _settings; } }
        public ClarionVersionConfig CurrentVersionConfig { get { return _currentVersionConfig; } }
        public RedFileService RedFile { get { return _redFileService; } }
        public TabManager TabManager { get { return _tabManager; } }
        public string CurrentDbPath
        {
            get
            {
                if (string.IsNullOrEmpty(_currentSlnPath)) return null;
                return Path.Combine(Path.GetDirectoryName(_currentSlnPath),
                    Path.GetFileNameWithoutExtension(_currentSlnPath) + ".codegraph.db");
            }
        }

        public AssistantChatControl()
        {
            lock (_instances) { _instances.Add(this); }
            _editorService = new EditorService();
            _parser = new ClarionClassParser();
            _settings = new SettingsService();
            _isDarkTheme = (_settings.Get("Theme") ?? "dark") != "light";
            InitializeComponents();
        }

        #region UI Setup

        private void InitializeComponents()
        {
            SuspendLayout();

            // === Header (WebView2) ===
            _header = new HeaderWebView();
            _header.Collapsed = string.Equals(_settings.Get(HeaderCollapsedKey), "true", StringComparison.OrdinalIgnoreCase);
            _header.ActionReceived += OnHeaderAction;
            _header.HeaderReady += OnHeaderReady;
            // Fixed height (82938fc7): no splitter, and a saved "Header.Height" from older builds is ignored.

            // === Schema Sources / Source Control panel (82938fc7): shown under the header by its tabs.
            // Created lazily by EnsureSchemaView the first time one of those tabs opens (4d63b995): a hidden
            // WebView2 in every session slowed the IDE's close. ===
            // One zoom for the header and the panel under it (its height is the header's pane): whichever the
            // user zooms, the other follows; the header saves it and re-derives both heights.
            _header.LayoutChanged += (s, e) =>
            {
                if (!SchemaViewAlive) return;
                _schemaView.ZoomFactor = _header.ZoomFactor;
                _schemaView.ScaleCorrection = _header.ScaleCorrection;
                _schemaView.PaneHeight = _header.PanePixelHeight;
            };

            // === Tab strip (custom-painted, hidden when only 1 tab — MultiTerminal pattern) ===
            _tabStrip = new Panel
            {
                Dock = DockStyle.Top,
                Height = 28,
                BackColor = _isDarkTheme ? Color.FromArgb(24, 24, 37) : Color.FromArgb(210, 214, 222),
                Visible = false  // TabManager shows it once the Home tab exists
            };

            // === Content area (tab pages shown/hidden via Visible) ===
            _contentArea = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = _isDarkTheme ? Color.FromArgb(12, 12, 12) : Color.White
            };

            // === Home page ===
            _homeView = new HomeWebView();
            _homeView.ActionReceived += OnHomeAction;
            _homeView.HomeReady += OnHomeReady;

            // === LSP status bar: retired from view (82938fc7). It stays in code, always hidden, and its
            // SetDiagnostics/SetActivity calls stay harmless; follow-up fb98d892 removes it. ===
            _lspStatusBar = new Terminal.LspStatusBar { Visible = false };
            _lspStatusBar.DiagnosticsClicked += OnDiagnosticsBarClicked;
            _contentArea.Controls.Add(_lspStatusBar);

            // === Tab manager ===
            _tabManager = new TabManager(_tabStrip, _contentArea);
            _tabManager.ActiveTabChanged += OnActiveTabChanged;
            _tabManager.TabRemoved += OnTabRemoved;
            _tabManager.ConfirmMiddleClickClose = ConfirmMiddleClickClose;
            // Add in correct order (Fill first, then Top items from bottom to top)
            Controls.Add(_contentArea);
            Controls.Add(_tabStrip);
            Controls.Add(_header);

            // Create Home tab — HomeWebView added to _contentArea, visible immediately
            _tabManager.CreateHomeTab(_homeView);

            ApplyThemeColors();

            ResumeLayout(false);
        }

        private void OnHeaderReady(object sender, EventArgs e)
        {
            HookIdeVersionChanges();
            LoadVersions();
            LoadSolutionHistory();
            DetectFromIde();
            // The solution is known only from here on. The Home page often loads first, and its
            // OnHomeReady list then came back empty: the Resume button stayed off until the drawer
            // or a tab switch asked again (seen 2026-11-09 after a restart).
            RefreshHomeSessions();
            StartMcpServer();
            _header.SetTheme(_isDarkTheme);
            _header.SendCollapsed();
            _header.SetRedFile(_redFileDisplay, _redFileCss, RedFileOpenable); // re-push in case LoadRedFile ran before header was ready
            // Solutions now auto-detected from IDE, no longer shown on home page
        }

        private void OnHomeReady(object sender, EventArgs e)
        {
            _homeView.SetTheme(_isDarkTheme);
            string savedBackend = _settings.Get("Assistant.Backend") ?? "Claude";
            _homeView.SetBackend(savedBackend);
            _dashboardBackend = savedBackend;   // the page resets its dropdown to the saved default on setBackend
            LoadProjects();
            SendProjectsToViews();
            RefreshHomeSessions();
        }

        /// <summary>How many sessions the drawer lists; "Show more" raises it (f9843525).</summary>
        private int _homeSessionMax = 5;
        private int _homeSessionGen;
        /// <summary>
        /// The solution folder the Home tab's session list was last built for ("" = none); null = never built;
        /// <see cref="HomeSessionListFailed"/> = the last build failed, so the poll retries.
        /// </summary>
        private string _homeSessionSlnDir;
        private const string HomeSessionListFailed = "<failed>";   // never a folder path: always a mismatch
        /// <summary>
        /// After a failed build the poll (every 10 s) waits until this time before listing again, so a
        /// persistent failure (an unreadable projects folder) costs one re-list a minute, not up to 150
        /// transcript reads every tick (PR #304 review).
        /// </summary>
        private DateTime _homeSessionRetryAtUtc;
        private static readonly TimeSpan HomeSessionRetryDelay = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Backstop for the solution poll: rebuild the Home tab's session list when the solution it was
        /// built for is no longer the one CA would list (the IDE opened its solution late, or the list was
        /// built before any solution was known). Not on a switch: OnSolutionChanged refreshes that itself.
        /// </summary>
        private void RefreshHomeSessionsIfSolutionMoved()
        {
            if (_homeSessionSlnDir == null || _homeView == null || !_homeView.IsReady) return;
            if (ReferenceEquals(_homeSessionSlnDir, HomeSessionListFailed) && DateTime.UtcNow < _homeSessionRetryAtUtc) return;
            string sln = HomeSessionSolution();
            string slnDir = sln != null ? Path.GetDirectoryName(sln) : "";
            if (!string.Equals(slnDir, _homeSessionSlnDir, StringComparison.OrdinalIgnoreCase)) RefreshHomeSessions();
        }

        /// <summary>
        /// The solution whose sessions the Home tab lists: the IDE's open one, else CA's own (restored at
        /// startup), or null when neither exists on disk. One rule for RefreshHomeSessions and its poll
        /// backstop: the backstop only stays quiet while both compute the same folder.
        /// </summary>
        private string HomeSessionSolution()
        {
            string sln = null;
            try { sln = EditorService.GetOpenSolutionPath(); } catch { }
            if (string.IsNullOrEmpty(sln)) sln = _currentSlnPath;
            return !string.IsNullOrEmpty(sln) && File.Exists(sln) ? sln : null;
        }

        /// <summary>
        /// Send the Home tab the open solution's resumable Claude sessions (ticket f9843525): for the
        /// Resume button's tooltip and the Previous sessions drawer. Runs when the page loads, when
        /// the Home tab is shown (so a tab closed or a session ended since is reflected), when the
        /// IDE's solution changes, and when the drawer asks for more. The transcripts are read off
        /// the UI thread (about 50 ms for five, measured on a real solution); a newer request
        /// supersedes an older one still running.
        /// </summary>
        private void RefreshHomeSessions(int max = 0)
        {
            if (_homeView == null || !_homeView.IsReady) return;
            if (max > 0) _homeSessionMax = max;
            int want = _homeSessionMax;
            int gen = ++_homeSessionGen;

            string sln = HomeSessionSolution();
            string slnDir = sln != null ? Path.GetDirectoryName(sln) : null;
            string slnName = slnDir != null ? Path.GetFileNameWithoutExtension(sln) : null;
            _homeSessionSlnDir = slnDir ?? "";
            var live = GetLiveClaudeSessionIds();

            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string json;
                try
                {
                    var now = DateTime.UtcNow;
                    var list = slnDir == null
                        ? new Services.ClaudeSessionList()
                        : Services.ClaudeSessionCatalog.List(Services.ClaudeSessionCatalog.DefaultProjectsRoot(), slnDir, live, now,
                                                            want, Services.ClaudeSessionCatalog.IsCaTabName);
                    var rows = new List<Dictionary<string, object>>();
                    foreach (var s in list.Sessions)
                    {
                        rows.Add(new Dictionary<string, object>
                        {
                            { "id", s.Id },
                            { "agent", s.AgentName ?? "" },
                            { "title", s.Title ?? "" },
                            { "age", Services.ClaudeSessionCatalog.FormatAge(s.LastWriteUtc, now) },
                            { "when", s.LastWriteUtc.ToLocalTime().ToString("ddd d MMM yyyy, h:mm tt", System.Globalization.CultureInfo.InvariantCulture) },
                            { "summary", s.Summary ?? "" },
                            { "first", s.FirstPrompt ?? "" },
                            { "last", s.LastPrompt ?? "" },
                            { "open", s.PossiblyOpenElsewhere },
                        });
                    }
                    json = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new Dictionary<string, object>
                    {
                        { "type", "setSessions" },
                        { "solution", slnName ?? "" },
                        { "sessions", rows },
                        { "hasMore", list.HasMore },
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[HomeSessions] " + ex.Message);
                    // The page kept its old list: forget which folder it was built for, so the next
                    // solution poll tries again instead of believing the list is current.
                    try
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (gen != _homeSessionGen) return;
                            _homeSessionSlnDir = HomeSessionListFailed;
                            _homeSessionRetryAtUtc = DateTime.UtcNow + HomeSessionRetryDelay;
                        }));
                    }
                    catch (InvalidOperationException) { }
                    return;
                }
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (gen == _homeSessionGen && _homeView != null) _homeView.SetSessions(json);
                    }));
                }
                catch (InvalidOperationException) { } // the pad closed meanwhile
            });
        }

        private void SendDefaultProjectFolderToProjectViews()
        {
            try
            {
                string folder = _settings.Get("COM.ProjectsFolder") ?? "";
                foreach (var view in OpenProjectViews())
                    view.SetDefaultProjectFolder(folder);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] SendDefaultProjectFolderToProjectViews error: " + ex.Message);
            }
        }

        private void SendGitHubAccountsToProjectViews()
        {
            try
            {
                var views = OpenProjectViews();
                if (views.Count == 0) return;
                string json = BuildGitHubAccountsJson();
                foreach (var view in views)
                    view.SetGitHubAccounts(json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] SendGitHubAccountsToProjectViews error: " + ex.Message);
            }
        }

        /// <summary>The source-control accounts as the Home page and the Source Control pane read them (no tokens).</summary>
        private static string BuildGitHubAccountsJson()
        {
            var accounts = Services.SchemaGraphService.GetAllGitHubAccounts();
            var sb = new System.Text.StringBuilder("[");
            for (int i = 0; i < accounts.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var a = accounts[i];
                string prov = a.ContainsKey("provider") ? (string)a["provider"] : "github";
                sb.AppendFormat("{{\"id\":\"{0}\",\"displayName\":\"{1}\",\"username\":\"{2}\",\"provider\":\"{3}\"}}",
                    EscJson((string)a["id"]), EscJson((string)a["displayName"]), EscJson((string)a["username"]), EscJson(prov));
            }
            sb.Append("]");
            return sb.ToString();
        }

        private void OnHomeAction(object sender, HomeActionEventArgs e)
        {
            // Capture the dashboard's backend choice for launch-flavored actions.
            // LaunchAssistantForTab picks it up when the renderer finishes initializing.
            // Non-launch actions (addProject, settings, etc.) leave _pendingLaunchBackend
            // untouched since they don't result in a new terminal tab.
            if (!string.IsNullOrEmpty(e.Backend) && IsLaunchAction(e.Action))
            {
                _pendingLaunchBackend = e.Backend;
            }
            // Every dashboard message carries the dropdown's value; the COM / Addin tabs launch with it.
            // Not homeReady: the page posts it before setBackend arrives, so it carries the page's initial
            // 'Claude', and it can be handled after OnHomeReady has set the saved default.
            if (!string.IsNullOrEmpty(e.Backend) && e.Action != "homeReady")
                _dashboardBackend = e.Backend;

            switch (e.Action)
            {
                case "backendChanged": break;   // captured into _dashboardBackend above
                case "openComProjects": OpenProjectsTab(Terminal.ProjectsWebView.KindCom); break;
                case "openAddinProjects": OpenProjectsTab(Terminal.ProjectsWebView.KindAddin); break;
                case "workWithSolution": OnWorkWithSolution(); break;
                // The Work With Open Solution card's resume buttons and drawer (f9843525).
                case "resumeLast": OnWorkWithSolution(resumeId: e.Data, resumeLast: true); break;   // e.Data: the id the tooltip names
                case "resumeSession": OnWorkWithSolution(resumeId: e.Data); break;
                case "listSessions":
                    int max;
                    RefreshHomeSessions(int.TryParse(e.Data, out max) ? Math.Max(1, Math.Min(max, 50)) : 0);
                    break;
                case "newChat": OnNewChat(sender, EventArgs.Empty); break;
                case "evaluateCode": OnEvaluateCode(sender, EventArgs.Empty); break;
                case "settings": OnSettings(sender, EventArgs.Empty); break;
                case "createClass": OnCreateClass(); break;
                case "openGitHub": OnOpenGitHub(); break;
            }
        }

        private static bool IsLaunchAction(string action)
        {
            return action == "newChat"
                || action == "workWithSolution"
                || action == "resumeLast"
                || action == "resumeSession"
                || action == "evaluateCode"
                || action == "createClass";
        }

        /// <summary>
        /// Header ⧉ beside SOLUTION (82938fc7). The page sends only the intent; the path copied is this
        /// control's own _currentSlnPath, never one from the page. The host copies because
        /// navigator.clipboard.writeText fails on file:// under WebView2; WebMessageReceived runs on the UI
        /// (STA) thread, as Clipboard needs (CaFindPad pattern). The page shows ✓ or ✗ from the reply.
        /// </summary>
        private void OnCopySolutionPath()
        {
            bool ok = false;
            string path = _currentSlnPath;
            if (!string.IsNullOrEmpty(path))
            {
                try { Clipboard.SetText(path); ok = true; }
                catch (Exception ex) { Debug.WriteLine("[AssistantChatControl] copy solution path: " + ex.Message); }
            }
            _header.SendCopyResult(ok);
        }

        private void OnOpenGitHub()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("https://github.com/clarionlive/clarionassistant")
                {
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open GitHub page: " + ex.Message,
                    "Clarion Assistant", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void OnActiveTabChanged(object sender, TerminalTab tab)
        {
            // Back on Home: a tab closed or a session ended since, so the resume list may have changed (f9843525).
            if (tab != null && tab.IsHome) RefreshHomeSessions();
            if (tab != null && !tab.IsHome && tab.Renderer != null)
                tab.Renderer.Focus();
        }

        private void OnHeaderAction(object sender, HeaderActionEventArgs e)
        {
            switch (e.Action)
            {
                case "newChat": OnNewChat(sender, EventArgs.Empty); break;
                case "settings": OnSettings(sender, EventArgs.Empty); break;
                case "createCom": OnCreateCom(sender, EventArgs.Empty); break;
                case "createClass": OnCreateClass(); break;
                case "evaluateCode": OnEvaluateCode(sender, EventArgs.Empty); break;
                case "refresh":
                    // Re-read the IDE's Build > Set Clarion Version now (the change hook and 10 s poll do it too).
                    // Through FollowIdeSolution, not DetectFromIde: if the IDE opened another solution since the
                    // last poll, the switch must still release the symbol DBs and auto-index it (d4e941e3).
                    FollowIdeSolution(EditorService.GetOpenSolutionPath());   // also restarts the LSP if the version moved
                    break;
                case "fullIndex": RunIndex(false); break;
                case "updateIndex": RunIndex(true); break;
                case "themeChanged": OnThemeChanged(e.Data); break;
                case "headerTab": OnHeaderTab(e.Data); break;
                case "headerCollapsed": OnHeaderCollapsed(); break;
                case "copySolutionPath": OnCopySolutionPath(); break;
                case "openRedFile": OnOpenRedFile(); break;
                case "cheatSheet": OnCheatSheet(); break;
                case "docs": OnDocs(); break;
                case "showLog": ShowIndexLog(); break;
                case "openGitHub": OnOpenGitHub(); break;
            }
        }

        #endregion

        #region Projects

        private class ProjectEntry
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Type { get; set; }   // "COM Control", "Addin", "Other"
            public string Folder { get; set; }
            public long LastAccessed { get; set; }  // Unix ms
            public string GitHubAccountId { get; set; }
            public string RepoName { get; set; }
        }

        private List<ProjectEntry> _projects = new List<ProjectEntry>();

        private string GetProjectsJsonPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ClarionAssistant", "projects.json");
        }

        private void LoadProjects()
        {
            _projects.Clear();
            string path = GetProjectsJsonPath();
            if (!File.Exists(path)) return;
            try
            {
                string json = File.ReadAllText(path);
                // JSON array parser — quote-aware brace matching to handle } inside string values
                int idx = json.IndexOf('[');
                if (idx < 0) return;
                idx++;
                while (idx < json.Length)
                {
                    int objStart = json.IndexOf('{', idx);
                    if (objStart < 0) break;
                    int objEnd = FindClosingBrace(json, objStart);
                    if (objEnd < 0) break;
                    string obj = json.Substring(objStart, objEnd - objStart + 1);
                    var entry = new ProjectEntry
                    {
                        Id = ExtractJsonString(obj, "id"),
                        Name = ExtractJsonString(obj, "name"),
                        Type = ExtractJsonString(obj, "type"),
                        Folder = ExtractJsonString(obj, "folder"),
                        LastAccessed = ExtractJsonLong(obj, "lastAccessed"),
                        GitHubAccountId = ExtractJsonString(obj, "githubAccountId"),
                        RepoName = ExtractJsonString(obj, "repoName")
                    };
                    if (!string.IsNullOrEmpty(entry.Id))
                        _projects.Add(entry);
                    idx = objEnd + 1;
                }
            }
            catch { }
        }

        private void SaveProjects()
        {
            try
            {
                string dir = Path.GetDirectoryName(GetProjectsJsonPath());
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                sb.AppendLine("[");
                for (int i = 0; i < _projects.Count; i++)
                {
                    var p = _projects[i];
                    if (i > 0) sb.AppendLine(",");
                    sb.Append("  {");
                    sb.AppendFormat("\"id\":\"{0}\",", EscJson(p.Id));
                    sb.AppendFormat("\"name\":\"{0}\",", EscJson(p.Name));
                    sb.AppendFormat("\"type\":\"{0}\",", EscJson(p.Type));
                    sb.AppendFormat("\"folder\":\"{0}\",", EscJson(p.Folder));
                    sb.AppendFormat("\"lastAccessed\":{0}", p.LastAccessed);
                    if (!string.IsNullOrEmpty(p.GitHubAccountId))
                        sb.AppendFormat(",\"githubAccountId\":\"{0}\"", EscJson(p.GitHubAccountId));
                    if (!string.IsNullOrEmpty(p.RepoName))
                        sb.AppendFormat(",\"repoName\":\"{0}\"", EscJson(p.RepoName));
                    sb.Append("}");
                }
                sb.AppendLine();
                sb.AppendLine("]");
                File.WriteAllText(GetProjectsJsonPath(), sb.ToString(), Services.EncodingHelper.Utf8NoBom);
            }
            catch { }
        }

        /// <summary>
        /// A project a COM / Addin tab may see and act on: its own kind, or a legacy "Other" (no longer created,
        /// shown in both tabs so it stays reachable). The host enforces this; the page's own filter is cosmetic.
        /// </summary>
        private static bool ProjectBelongsToKind(ProjectEntry p, string kind)
        {
            return p != null && (p.Type == kind || p.Type == "Other");
        }

        /// <summary>The tab's own project by id, or null when the id is unknown or belongs to the other kind.</summary>
        private ProjectEntry FindProjectForKind(string id, string kind)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var entry = _projects.Find(p => p.Id == id);
            return ProjectBelongsToKind(entry, kind) ? entry : null;
        }

        private string BuildProjectsJson(string kind)
        {
            var sb = new StringBuilder("[");
            bool first = true;
            foreach (var p in _projects)
            {
                if (!ProjectBelongsToKind(p, kind)) continue;
                if (!first) sb.Append(",");
                first = false;
                sb.AppendFormat("{{\"id\":\"{0}\",\"name\":\"{1}\",\"type\":\"{2}\",\"folder\":\"{3}\",\"lastAccessed\":{4},\"githubAccountId\":\"{5}\",\"repoName\":\"{6}\"}}",
                    EscJson(p.Id), EscJson(p.Name), EscJson(p.Type), EscJson(p.Folder), p.LastAccessed,
                    EscJson(p.GitHubAccountId ?? ""), EscJson(p.RepoName ?? ""));
            }
            sb.Append("]");
            return sb.ToString();
        }

        /// <summary>
        /// After any project change: the dashboard's card counts, and each open COM / Addin tab its own list (its
        /// kind plus "Other"). An "Other" project is shown in both tabs, so an edit in one tab must reach the other.
        /// A card's count is the number of rows its tab shows, so "Other" counts toward both.
        /// </summary>
        private void SendProjectsToViews()
        {
            if (_homeView.IsReady)
            {
                int com = 0, addin = 0;
                foreach (var p in _projects)
                {
                    if (ProjectBelongsToKind(p, Terminal.ProjectsWebView.KindCom)) com++;
                    if (ProjectBelongsToKind(p, Terminal.ProjectsWebView.KindAddin)) addin++;
                }
                _homeView.SetProjectCounts(com, addin);
            }

            foreach (var view in OpenProjectViews())
                view.SetProjectsJson(BuildProjectsJson(view.Kind));
        }

        /// <summary>The open COM Controls / IDE Addins tabs whose page has loaded.</summary>
        private List<Terminal.ProjectsWebView> OpenProjectViews()
        {
            var views = new List<Terminal.ProjectsWebView>();
            foreach (var tab in _tabManager.Tabs)
            {
                var view = tab.ContentControl as Terminal.ProjectsWebView;
                if (view != null && view.IsReady) views.Add(view);
            }
            return views;
        }

        /// <summary>
        /// Dashboard COM / Addin card (d4e941e3): bring that kind's tab forward, or open it. One tab per kind,
        /// so a second click never stacks a duplicate list.
        /// </summary>
        private void OpenProjectsTab(string kind)
        {
            foreach (var existing in _tabManager.Tabs)
            {
                var open = existing.ContentControl as Terminal.ProjectsWebView;
                if (open != null && open.Kind == kind)
                {
                    _tabManager.ActivateTab(existing.Id);
                    return;
                }
            }

            var view = new Terminal.ProjectsWebView(kind) { Dock = DockStyle.Fill };
            view.SetTheme(_isDarkTheme);
            var tab = _tabManager.CreateContentTab(kind == Terminal.ProjectsWebView.KindAddin ? "IDE Addins" : "COM Controls", view);

            view.ActionReceived += (s, e) => OnProjectsAction(view, e);
            view.Initialized += (s, ev) =>
            {
                view.SetTheme(_isDarkTheme);   // the theme may have changed while the page loaded
                try { view.SetGitHubAccounts(BuildGitHubAccountsJson()); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[AssistantChatControl] projects tab accounts: " + ex.Message); }
                view.SetDefaultProjectFolder(_settings.Get("COM.ProjectsFolder") ?? "");
                view.SetProjectsJson(BuildProjectsJson(view.Kind));
            };

            _tabManager.ActivateTab(tab.Id);
        }

        /// <summary>
        /// A COM / Addin tab's request. The page names projects by id only; the host resolves the id in its own
        /// list and acts only on the tab's kind (or "Other"), and paths such as the folder to open come from that
        /// entry, never from the page (pipeline run 1, security).
        /// </summary>
        private void OnProjectsAction(Terminal.ProjectsWebView view, Terminal.ProjectsActionEventArgs e)
        {
            switch (e.Action)
            {
                case "addProject": OnAddProject(e.Data, view.Kind); break;
                case "browseProjectFolder": OnBrowseProjectFolder(view, e.Data); break;
                case "openFolder":
                {
                    var entry = FindProjectForKind(e.Data, view.Kind);
                    if (entry != null) OpenFolder(entry.Folder);
                    break;
                }
                case "editProject":
                    if (FindProjectForKind(ExtractJsonString(e.Data ?? "", "id"), view.Kind) != null) OnEditProject(e.Data);
                    break;
                case "deleteProject":
                    if (FindProjectForKind(e.Data, view.Kind) != null) OnDeleteProject(e.Data);
                    break;
                case "openProject":
                    if (FindProjectForKind(e.Data, view.Kind) != null) OnOpenProject(e.Data);
                    break;
            }
        }

        /// <summary>
        /// A closed COM / Addin tab: dispose its WebView2. TabManager.CloseTab only detaches content and
        /// TerminalTab.Dispose drops the reference, so without this every reopen left another live WebView2
        /// (pipeline run 1, debugger). TabRemoved fires before the reference is dropped.
        /// </summary>
        private void OnTabRemoved(object sender, TerminalTab tab)
        {
            var view = tab != null ? tab.ContentControl as Terminal.ProjectsWebView : null;
            if (view != null) view.Dispose();
        }

        // settings.txt key: "true" once the user chose "Close without asking next time". Delete the line to
        // get the warning back.
        private const string MiddleClickCloseNoConfirmKey = "Tabs.MiddleClickClose.NoConfirm";

        /// <summary>
        /// A middle-click on a tab closes it, as in a browser. Not everyone expects that, so ask first, until the
        /// user says not to.
        /// </summary>
        private bool ConfirmMiddleClickClose(TerminalTab tab)
        {
            if (string.Equals(_settings.Get(MiddleClickCloseNoConfirmKey), "true", StringComparison.OrdinalIgnoreCase))
                return true;

            using (var dlg = new MiddleClickCloseDialog(tab != null ? tab.Name : ""))
            {
                var owner = FindForm();
                bool close = (owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog()) == DialogResult.OK;
                if (close && dlg.DontAskAgain)
                {
                    try { _settings.Set(MiddleClickCloseNoConfirmKey, "true"); }
                    catch (SettingsLockedException) { }   // just asked again next time
                }
                return close;
            }
        }

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static long NowUnixMs()
        {
            return (long)(DateTime.UtcNow - UnixEpoch).TotalMilliseconds;
        }

        private static string EscJson(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                    .Replace("\n", "\\n").Replace("\r", "\\r")
                    .Replace("\t", "\\t").Replace("\b", "\\b").Replace("\f", "\\f");
        }

        private static string ExtractJsonString(string json, string key)
        {
            string search = "\"" + key + "\":";
            int idx = json.IndexOf(search, StringComparison.Ordinal);
            if (idx < 0) return null;
            idx += search.Length;
            while (idx < json.Length && (json[idx] == ' ' || json[idx] == '\t')) idx++;
            if (idx >= json.Length || json[idx] != '"') return null;
            idx++; // skip opening quote
            var sb = new StringBuilder();
            while (idx < json.Length)
            {
                char c = json[idx];
                if (c == '\\' && idx + 1 < json.Length) { sb.Append(json[idx + 1]); idx += 2; continue; }
                if (c == '"') break;
                sb.Append(c);
                idx++;
            }
            return sb.ToString();
        }

        private static long ExtractJsonLong(string json, string key)
        {
            string search = "\"" + key + "\":";
            int idx = json.IndexOf(search, StringComparison.Ordinal);
            if (idx < 0) return 0;
            idx += search.Length;
            while (idx < json.Length && (json[idx] == ' ' || json[idx] == '\t')) idx++;
            int start = idx;
            while (idx < json.Length && ((json[idx] >= '0' && json[idx] <= '9') || json[idx] == '-')) idx++;
            long val;
            long.TryParse(json.Substring(start, idx - start), out val);
            return val;
        }

        /// <summary>
        /// Find the closing } that matches the { at position start,
        /// skipping over characters inside double-quoted strings.
        /// </summary>
        private static int FindClosingBrace(string json, int start)
        {
            int depth = 0;
            bool inString = false;
            for (int i = start; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (c == '\\' && i + 1 < json.Length) { i++; continue; } // skip escaped char
                    if (c == '"') inString = false;
                }
                else
                {
                    if (c == '"') inString = true;
                    else if (c == '{') depth++;
                    else if (c == '}') { depth--; if (depth == 0) return i; }
                }
            }
            return -1; // malformed JSON
        }

        private void OnAddProject(string json, string kind)
        {
            string name = ExtractJsonString(json, "name");
            string folder = ExtractJsonString(json, "folder");
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(folder)) return;

            var entry = new ProjectEntry
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8),
                Name = name,
                Type = kind,   // the tab's kind, not the page's say-so; "Other" is no longer created
                Folder = folder,
                LastAccessed = NowUnixMs(),
                GitHubAccountId = ExtractJsonString(json, "githubAccountId"),
                RepoName = ExtractJsonString(json, "repoName")
            };
            _projects.Add(entry);
            SaveProjects();
            SendProjectsToViews();
        }

        private void OnEditProject(string json)
        {
            string id = ExtractJsonString(json, "id");
            string name = ExtractJsonString(json, "name");
            string folder = ExtractJsonString(json, "folder");
            if (string.IsNullOrEmpty(id)) return;

            var entry = _projects.Find(p => p.Id == id);
            if (entry == null) return;

            if (!string.IsNullOrEmpty(name)) entry.Name = name;
            if (!string.IsNullOrEmpty(folder)) entry.Folder = folder;
            entry.GitHubAccountId = ExtractJsonString(json, "githubAccountId");
            entry.RepoName = ExtractJsonString(json, "repoName");
            SaveProjects();
            SendProjectsToViews();
        }

        private void OnDeleteProject(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            _projects.RemoveAll(p => p.Id == id);
            SaveProjects();
            SendProjectsToViews();
        }

        private void OnOpenProject(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            var entry = _projects.Find(p => p.Id == id);
            if (entry == null) return;

            // Update lastAccessed
            entry.LastAccessed = NowUnixMs();
            SaveProjects();
            SendProjectsToViews();

            OpenProjectInNewTab(entry);
        }

        private void OnBrowseProjectFolder(Terminal.ProjectsWebView view, string editId)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select Project Folder";
                dlg.ShowNewFolderButton = true;
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    view.SendBrowseResult(dlg.SelectedPath, editId ?? "");
                }
            }
        }

        private void OpenProjectInNewTab(ProjectEntry project)
        {
            System.Diagnostics.Debug.WriteLine("[AssistantChatControl] OpenProjectInNewTab: " + project.Name + " (" + project.Type + ") -> " + project.Folder);
            string folder = project.Folder;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                // A project is usually listed before anything is on disk: offer to create its folder (d4e941e3).
                using (var ask = new Dialogs.CreateProjectFolderDialog(project.Name, folder))
                {
                    if (ask.ShowDialog(this) != DialogResult.OK)
                    {
                        System.Diagnostics.Debug.WriteLine("[AssistantChatControl] OpenProjectInNewTab: folder missing, create declined");
                        return;
                    }
                }
                try
                {
                    Directory.CreateDirectory(folder);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Could not create the project folder:\n" + folder + "\n\n" + ex.Message,
                        "Open Project", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            string name = project.Name;
            var renderer = new WebViewTerminalRenderer { Dock = DockStyle.Fill };
            var tab = _tabManager.CreateTerminalTab(name, renderer);
            tab.WorkingDirectory = folder;
            tab.VersionConfig = _currentVersionConfig;
            // Opened from a COM / Addin tab, which has no backend dropdown: use the dashboard's (d4e941e3).
            if (!string.IsNullOrEmpty(_dashboardBackend))
                tab.RequestedBackend = _dashboardBackend;

            // Set startup command based on project type
            switch (project.Type)
            {
                case "COM Control":
                    tab.StartupCommand = "/ClarionCOM";
                    break;
                case "Addin":
                    tab.StartupCommand = "/clarion-ide-addin";
                    break;
                // "Other" — no startup command
            }

            renderer.DataReceived += data => OnTabRendererDataReceived(tab, data);
            renderer.TerminalResized += (s, ev) => OnTabRendererResized(tab, ev);
            renderer.Initialized += (s, ev) => OnTabRendererInitialized(tab);
            System.Diagnostics.Debug.WriteLine("[AssistantChatControl] Events wired for project tab " + tab.Id + ", StartupCommand=" + (tab.StartupCommand ?? "(none)"));

            _tabManager.ActivateTab(tab.Id);
            System.Diagnostics.Debug.WriteLine("[AssistantChatControl] ActivateTab completed for project tab " + tab.Id);
        }

        #endregion

        #region Solution Bar Logic

        private void LoadVersions()
        {
            _versionInfo = ClarionVersionService.Detect();

            if (_versionInfo == null || _versionInfo.Versions.Count == 0)
            {
                // Remember the IDE choice anyway, or SyncVersionWithIde reloads on every 10 s poll.
                string live;
                if (ClarionVersionService.TryGetLiveIdeVersionName(out live))
                    _lastIdeVersionChoice = ClarionVersionSelector.NormalizeIdeChoice(live);
                _versionGenerationSeen = EffectiveClarionVersion.Generation;
                _header.SetVersion("(not detected)", "No Clarion version found in ClarionProperties.xml");
                return;
            }

            // 16d140e9: ONE resolution for the panel, the indexer, the LSP and the library graph. 286f2e57: it is
            // the IDE's Build > Set Clarion Version only; CA displays it and has no picker of its own.
            var selection = EffectiveClarionVersion.Resolve(_versionInfo);
            string previousDescribe = _versionSelection != null ? _versionSelection.Describe() : null;
            _currentVersionConfig = selection.Config;
            _lastIdeVersionChoice = selection.IdeChoice;
            _versionSelection = selection;
            string describe = selection.Describe();
            if (!string.Equals(previousDescribe, describe, StringComparison.Ordinal))
            {
                // Changed version or source: say so, drop the library graph's 20 s memo, and bump the signal the
                // Data pad's environment watcher keys on (its Explorer header shows VERSION too).
                LspTrace.Write("[AssistantChatControl] " + describe);
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] " + describe);
                // f3b47441: LspAutostartCommand's version follower announces every Build > Set Clarion Version
                // switch, and its handler runs before this panel's. Announce only a change nobody has since this
                // panel last resolved (e.g. the source tier moving at startup), so the Data pad reacts once.
                // ASSUMES the follower is the only other NotifyChanged caller: a new one that bumps for some
                // other reason would also suppress this panel's announcement.
                if (EffectiveClarionVersion.Generation == _versionGenerationSeen)
                {
                    ClarionGraphService.InvalidateVersionCache();
                    EffectiveClarionVersion.NotifyChanged();
                }
            }
            _versionGenerationSeen = EffectiveClarionVersion.Generation;

            // Say which source chose it — never resolve a version silently.
            string label = _currentVersionConfig == null ? "(not detected)"
                : _currentVersionConfig.Name + (selection.ShortSource != null ? " (" + selection.ShortSource + ")" : "");
            _header.SetVersion(label, describe + ". Change it with Build > Set Clarion Version.");
        }

        /// <summary>The IDE's Build &gt; Set Clarion Version choice at the last resolution (normalized).</summary>
        private string _lastIdeVersionChoice;

        /// <summary>The last version selection, with the tier that decided it (for the index log).</summary>
        private ClarionVersionSelection _versionSelection;

        /// <summary>EffectiveClarionVersion.Generation as of this panel's last LoadVersions (f3b47441).</summary>
        private int _versionGenerationSeen;

        private bool _ideVersionHooked;

        // Kept so Dispose can unhook it: PropertyService.PropertyChanged is static and would root this pad.
        private ICSharpCode.Core.PropertyChangedEventHandler _ideVersionHandler;

        private void UnhookIdeVersionChanges()
        {
            try
            {
                if (_ideVersionHandler != null) ICSharpCode.Core.PropertyService.PropertyChanged -= _ideVersionHandler;
            }
            catch { }
            _ideVersionHandler = null;
            _ideVersionHooked = false;
        }

        /// <summary>
        /// Follow the IDE's Build &gt; Set Clarion Version (16d140e9). Clarion's Versions.SetActiveVersion (the
        /// menu command) and SetActiveVersionFromSolution (solution open) both end in
        /// PropertyService.Set("Clarion.Version", ...), which raises PropertyService.PropertyChanged — the same
        /// hook MonacoSettingsBroadcaster uses for the editor options. The 10 s poll re-checks too, so a missed
        /// event only delays the switch.
        /// </summary>
        private void HookIdeVersionChanges()
        {
            if (_ideVersionHooked) return;
            try
            {
                _ideVersionHandler = (s, e) =>
                {
                    try
                    {
                        if (e == null || e.Key != "Clarion.Version" || IsDisposed || !IsHandleCreated) return;
                        // Posted, even on the UI thread: run after the IDE has finished its own switch.
                        BeginInvoke((Action)(() => SyncVersionWithIde()));
                    }
                    catch { }
                };
                ICSharpCode.Core.PropertyService.PropertyChanged += _ideVersionHandler;
                _ideVersionHooked = true;
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[AssistantChatControl] Clarion.Version hook: " + ex.Message); }
        }

        /// <summary>
        /// Re-resolve when the IDE's Build &gt; Set Clarion Version moved since the last resolution: reload the
        /// VERSION list and the .red for this panel's header. Cheap when nothing changed (one PropertyService
        /// read). UI thread. The language server restart is LspAutostartCommand's (905928c7), which follows
        /// the version with or without this panel.
        /// </summary>
        private void SyncVersionWithIde()
        {
            try
            {
                string live;
                if (!ClarionVersionService.TryGetLiveIdeVersionName(out live)) return;
                string now = ClarionVersionSelector.NormalizeIdeChoice(live);
                if (_lastIdeVersionChoice != null && string.Equals(now, _lastIdeVersionChoice, StringComparison.OrdinalIgnoreCase))
                    return;

                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] IDE Build > Set Clarion Version: "
                    + (_lastIdeVersionChoice ?? "(unknown)") + " -> " + now);
                LoadVersions();
                LoadRedFile();
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[AssistantChatControl] SyncVersionWithIde: " + ex.Message); }
        }

        private void LoadRedFile()
        {
            _redFileService = new RedFileService();
            if (_currentVersionConfig == null)
            {
                // No version: nothing may stay in force from the previous one (f3b47441, fails closed).
                RedFileService.ClearActiveUnlessFor(null);
                ShowRedFileInHeader("(no Clarion version resolved)", "warning");
                return;
            }

            string projectDir = null;
            if (!string.IsNullOrEmpty(_currentSlnPath))
                projectDir = Path.GetDirectoryName(_currentSlnPath);

            bool ok = _redFileService.LoadForProject(projectDir, _currentVersionConfig);
            if (ok && !string.IsNullOrEmpty(_redFileService.RedFilePath))
            {
                // Loaded successfully — show the actual file in effect (local project .red supersedes version-level).
                ShowRedFileInHeader(_redFileService.RedFilePath, "");
            }
            else
            {
                // Surface WHY resolution failed so it's debuggable straight from the header.
                string intended = _currentVersionConfig.RedFilePath;
                string msg = string.IsNullOrEmpty(intended)
                    ? "version '" + _currentVersionConfig.Name + "' has no RedFilePath"
                    : intended + "  (NOT FOUND)";
                ShowRedFileInHeader(msg, "warning");
            }
        }

        /// <summary>Push the redirection (.red) diagnostic to the header (and remember it for re-push on ready).</summary>
        private void ShowRedFileInHeader(string display, string css)
        {
            _redFileDisplay = display;
            _redFileCss = css;
            try { if (_header != null) _header.SetRedFile(display, css, RedFileOpenable); }
            catch { }
        }

        /// <summary>RED is a link only while it resolved to a file; never in the warning state.</summary>
        private bool RedFileOpenable
        {
            get
            {
                return _redFileCss != "warning" && _redFileService != null
                    && !string.IsNullOrEmpty(_redFileService.RedFilePath);
            }
        }

        /// <summary>
        /// Header RED link (82938fc7): open the .red in an IDE editor tab. The page sends only the intent; the
        /// path is this control's own _redFileService.RedFilePath, never one from the page. Deferred out of the
        /// WebView2 message callback with the IDE main window activated first (IdeUi, shared with the CA
        /// Explorer): a WebView2 holding focus while the IDE opens a document is the pattern that deadlocks.
        /// </summary>
        private void OnOpenRedFile()
        {
            if (!RedFileOpenable) return;
            string path = _redFileService.RedFilePath;
            if (!File.Exists(path)) return;
            IdeUi.DeferWithMainFormActivated(this, () => _editorService.OpenFileOnly(path), "AssistantChatControl");
        }

        private void LoadSolutionHistory()
        {
            // Restore the last solution. CA keeps using it while the IDE has none open, so CodeGraph and the
            // MCP tools still have a solution; the header marks it "not open in the IDE" (d4e941e3).
            string last = _settings.Get("LastSolutionPath");
            if (!string.IsNullOrEmpty(last) && File.Exists(last))
                _currentSlnPath = last;

            PushSolutionToHeader();
            UpdateIndexStatus();
            // Schema Sources / Source Control follow the solution (82938fc7). DetectFromIde and
            // OpenSolutionInNewTab change _currentSlnPath and then call this, and so does its own restore above.
            // Its other callers only re-show the solution; RefreshSolutionSettings skips an unchanged solution.
            RefreshSolutionSettings();

            // NO auto-index here (ticket 7f1c67b2). THIS METHOD HAS SEVERAL CALLERS and its job
            // is to re-show the current solution — it is not a "solution was opened" signal.
            // Indexing from here fired on practically any refresh: once when CA restored the
            // last-used solution at startup (an unrequested run whose window habitually
            // appeared BEHIND the Clarion IDE), and again when a solution was actually opened,
            // at which point the two collided on the same database and the second was refused.
            //
            // The old comment here said "Auto-index on startup", which is what it looked like
            // from the restore path and is why it was easy to misread as startup-only. It was
            // not: DetectFromIde() calls this too, so the "Work with active solution" card
            // reached it as well.
            //
            // Indexing now happens where a solution is deliberately opened — OpenSolutionInNewTab
            // (browse dialog, "Work with active solution") and OnSolutionChanged (the IDE opened
            // another solution) — silently in both cases. Do not reinstate a run here.
            if (!string.IsNullOrEmpty(_currentSlnPath))
            {
                // Eager-start the LSP on startup-restore so embeditor completion is
                // populated on first use (the restore sets _currentSlnPath directly, so
                // no solution-"change" is detected and DetectFromIde never runs here).
                _toolRegistry?.EnsureLspRunningInBackground();

                // Build-on-first-detect: ensure the version-keyed ClarionGraph DB exists in the
                // background (item 7). Self-guarded (once per version/session); no-op if cached.
                Services.ClarionGraphService.EnsureBuiltInBackground();
            }
        }

        private void AddToSolutionHistory(string path)
        {
            _settings.Set("LastSolutionPath", path);

            string history = _settings.Get("SolutionHistory") ?? "";
            var paths = new System.Collections.Generic.List<string>(history.Split('|'));
            paths.Remove(path);
            paths.Insert(0, path);
            if (paths.Count > 10) paths.RemoveRange(10, paths.Count - 10);
            _settings.Set("SolutionHistory", string.Join("|", paths));
        }

        /// <summary>
        /// Auto-detect the currently loaded solution from the IDE.
        /// Version detection is handled by LoadVersions() via ClarionVersionService.
        /// </summary>
        /// <summary>
        /// Called every 10s by the instance state timer. Checks if the IDE's open solution
        /// has changed and triggers a full refresh if so.
        /// </summary>
        private void PollForSolutionChange()
        {
            try
            {
                string slnPath = EditorService.GetOpenSolutionPath();

                // Hand the IDE's live solution to the standalone clarion-mcp-server(s) this IDE
                // launched: their --solution was fixed at tab launch, so a Chat tab opened before
                // the solution had none (77aceec5). Writes only on change, removes on close.
                Services.IdeSolutionRecord.Publish(slnPath);

                if (IsIdeSolutionSwitch(slnPath))
                {
                    System.Diagnostics.Debug.WriteLine("[AssistantChatControl] Solution changed: " + slnPath);
                    OnSolutionChanged(slnPath);
                }
                else
                {
                    // The IDE closed its solution, or reopened CA's: re-mark the header's "not open in the IDE".
                    if (IsSolutionOpenInIde(slnPath) != _solutionShownOpen)
                        PushSolutionToHeader();

                    // Backstop for the Clarion.Version PropertyChanged hook (16d140e9): follow a
                    // Build > Set Clarion Version change within one poll even if the event was missed.
                    SyncVersionWithIde();

                    // The Home tab's resume list, if it was built for another (or no) solution folder.
                    RefreshHomeSessionsIfSolutionMoved();
                }

                // Every poll, not just on a switch (F4, 9e1bd280): the IDE closing its solution, or reopening the
                // one CA already had, is no OnSolutionChanged, yet the tabs that follow must drop or regain the
                // name. A no-op while the labels already match.
                RetitleSolutionTabs(slnPath);

                // Backstop: keep the LSP up whenever a solution is known. Idempotent and
                // guarded (no-op if already running), this covers the startup-restore case
                // where no solution "change" is ever detected, so the LSP comes up within
                // one poll interval without the user invoking completion first.
                if (!string.IsNullOrEmpty(_currentSlnPath))
                    _toolRegistry?.EnsureLspRunningInBackground();
                // NOTE: the ClarionGraph build heartbeat is driven from _statusLineTimer (always started),
                // NOT here (it was placed there when this poll's timer only started with instance
                // coordination; that timer now always starts, but the heartbeat stays where it is).
            }
            catch { }
        }

        public void DetectFromIde()
        {
            // Detect open solution from the IDE
            string slnPath = EditorService.GetOpenSolutionPath();
            if (!string.IsNullOrEmpty(slnPath) && File.Exists(slnPath))
            {
                _currentSlnPath = slnPath;
                AddToSolutionHistory(slnPath);
                LoadSolutionHistory();
            }

            // Always re-detect version (user may have changed build in IDE)
            LoadVersions();
            LoadRedFile();
            UpdateInstanceState();
            // A running server keeps the version it started with; restart it if that moved (16d140e9).
            LspService.RestartIfVersionChanged(_currentVersionConfig != null ? _currentVersionConfig.Name : null);

            // Eager-start the LSP (background) when the IDE's open solution is detected,
            // so embeditor completion is fully populated without a manual LSP trigger.
            // (Startup, refresh and solution-switch paths all come through here.)
            if (!string.IsNullOrEmpty(_currentSlnPath))
                _toolRegistry?.EnsureLspRunningInBackground();
        }

        /// <summary>
        /// The IDE opened a different solution (seen by PollForSolutionChange). Since d4e941e3 the header shows the
        /// IDE's solution read-only, so this - with OpenSolutionInNewTab - is how CA's solution changes; it does
        /// the switch work the header dropdown used to trigger.
        /// </summary>
        private void OnSolutionChanged(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            // Completion's held-open symbol DB connections belong to the old solution.
            SymbolIndex.ReleaseAll();

            // _currentSlnPath, history, the header, index status, RED, LSP, and Schema Sources / Source Control
            // (82938fc7) - all through LoadSolutionHistory.
            DetectFromIde();
            if (!string.Equals(_currentSlnPath, path, StringComparison.OrdinalIgnoreCase)) return;

            // 9e1bd280: the tabs' tools follow the IDE (the standalone servers read this record), so publish the
            // switch now - the refresh button reaches here between polls - and relabel the tabs to match.
            Services.IdeSolutionRecord.Publish(path);
            RetitleSolutionTabs(path);
            RefreshHomeSessions();   // the resume list is per solution (f9843525)

            // Auto-index in the background when a solution is opened (ticket 7f1c67b2).
            // RunIndexAutomatic, not RunIndex: this run is a consequence of opening a
            // solution rather than something the developer asked for, so it gets no
            // window and raises no dialog if it cannot start.
            // Reindex and Update on the header remain windowed — those ARE user actions.
            string dbPath = Path.Combine(
                Path.GetDirectoryName(path),
                Path.GetFileNameWithoutExtension(path) + ".codegraph.db");
            if (!File.Exists(dbPath))
                RunIndexAutomatic(false); // full index
            else
                RunIndexAutomatic(true); // incremental update
        }

        /// <summary>
        /// The IDE has <paramref name="newPath"/> open (null: none): every tab that follows the IDE's solution
        /// (New Chat, or opened on a solution) shows it - "CA1 · UltimateSQLTest", or "CA1" alone with none
        /// (ticket 9e1bd280, live test F4). Its tools already answer for the IDE's solution - the standalone server
        /// follows IdeSolutionRecord, and the in-process tools (Copilot, Codex) read _currentSlnPath - so a label
        /// naming another solution, or none while one is open, misleads. Only the context part moves: CA1 is the
        /// tab's MultiTerminal identity, and a tab opened on a project or class keeps its name. Claude, Copilot and
        /// Codex tabs alike. Idempotent (RenameTab skips an unchanged name): PollForSolutionChange calls it on every
        /// poll, OnSolutionChanged on a switch, OnNewChat for the new tab. UI thread.
        /// </summary>
        private void RetitleSolutionTabs(string newPath)
        {
            if (_tabManager == null) return;
            foreach (var tab in _tabManager.Tabs)
                if (!tab.IsHome) RetitleFollowingTab(tab, newPath);
        }

        /// <summary>One tab of <see cref="RetitleSolutionTabs"/>; a tab that does not follow is left alone.</summary>
        private void RetitleFollowingTab(TerminalTab tab, string newPath)
        {
            if (!tab.FollowsIdeSolution) return;
            if (string.IsNullOrEmpty(newPath)) newPath = null;
            string followed = Services.CaAgentIdentity.IdeSolutionContext(tab.DefaultName, newPath);
            if (string.IsNullOrEmpty(followed)) return;

            if (!string.Equals(tab.SolutionPath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                tab.SolutionPath = newPath;
                if (newPath != null) tab.VersionConfig = _currentVersionConfig;
            }
            // BaseName is captured at the first launch; before it, the tab's name is still the bare context.
            if (tab.BaseName == null)
            {
                _tabManager.RenameTab(tab, followed);
                return;
            }
            tab.BaseName = followed;
            // The same labels the launch and ReleaseAgentName build: "CA1 · name" while an agent name is held,
            // else the name with its backend suffix ("name CP").
            _tabManager.RenameTab(tab, tab.AgentName != null
                ? Services.CaAgentIdentity.TabLabel(tab.AgentName, followed)
                : ApplyBackendSuffix(followed, tab.AssistantBackend ?? tab.RequestedBackend));
        }

        /// <summary>The IDE has a solution open that is not CA's: a switch OnSolutionChanged must handle.</summary>
        private bool IsIdeSolutionSwitch(string idePath)
        {
            return !string.IsNullOrEmpty(idePath) && File.Exists(idePath)
                && !string.Equals(idePath, _currentSlnPath, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Re-read the IDE: a solution switch goes through OnSolutionChanged (symbol DBs, auto-index), anything
        /// else is a plain DetectFromIde. Never call this from OnSolutionChanged - that calls DetectFromIde itself.
        /// </summary>
        private void FollowIdeSolution(string idePath)
        {
            if (IsIdeSolutionSwitch(idePath)) OnSolutionChanged(idePath);
            else DetectFromIde();
        }

        private bool IsSolutionOpenInIde(string idePath)
        {
            return !string.IsNullOrEmpty(_currentSlnPath) && !string.IsNullOrEmpty(idePath)
                && string.Equals(idePath, _currentSlnPath, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Show CA's solution in the read-only SOLUTION field, marked when the IDE doesn't have it open.</summary>
        private void PushSolutionToHeader()
        {
            string idePath = null;
            try { idePath = EditorService.GetOpenSolutionPath(); } catch { }
            _solutionShownOpen = IsSolutionOpenInIde(idePath);
            _header.SetSolution(_currentSlnPath, _solutionShownOpen);
        }

        /// <summary>
        /// Push current IDE context into the instance coordination service.
        /// The heartbeat timer will broadcast it to the shared DB.
        /// Also updates the status line with peer count.
        /// </summary>
        private void UpdateInstanceState()
        {
            if (_instanceCoord == null) return;
            try
            {
                _instanceCoord.SolutionPath = _currentSlnPath;
                _instanceCoord.ActiveFile = _editorService.GetActiveDocumentPath();

                // Pull app file and active procedure from AppTreeService
                if (_toolRegistry != null)
                {
                    try
                    {
                        var appInfo = _toolRegistry.GetAppTreeService()?.GetAppInfo();
                        if (appInfo != null && appInfo.ContainsKey("fileName"))
                            _instanceCoord.AppFile = appInfo["fileName"]?.ToString();

                        var embedInfo = _toolRegistry.GetAppTreeService()?.GetEmbedInfo();
                        if (embedInfo != null && embedInfo.ContainsKey("fileName"))
                            _instanceCoord.ActiveProcedure = embedInfo["fileName"]?.ToString();
                        else
                            _instanceCoord.ActiveProcedure = null;
                    }
                    catch { /* AppTree reflection may fail — non-fatal */ }
                }

                // Append peer count to MCP status line
                int peerCount = _instanceCoord.GetPeers().Count;
                if (_mcpServer != null && _mcpServer.IsRunning)
                {
                    string status = "MCP: port " + _mcpServer.PortsLabel + " | " + _toolRegistry.GetToolCount() + " tools";
                    if (peerCount > 0)
                        status += " | " + peerCount + " peer" + (peerCount > 1 ? "s" : "");
                    _header?.SetStatus(status, "connected");
                }
            }
            catch { /* non-fatal */ }
        }

        private string _lastStatusLineJson;
        private string _lastStatusLineTabId;

        // ── LSP UI: bottom status bar + stay-on-top diagnostics form ─────

        private bool _lspEventWired;

        private void PollLspUi()
        {
            try
            {
                if (_lspStatusBar == null) return;

                // Live-follow the Monaco/CA Editor's own theme toggle (independent of this chat
                // pane's theme) — the page pushes it to CaEditorSettings on every toolbar toggle,
                // but nothing notifies this control directly, so pick up a change on the next tick.
                bool monacoDark = ResolveEditorThemeDark();
                if (_lastMonacoThemeDark != monacoDark)
                {
                    _lastMonacoThemeDark = monacoDark;
                    _lspStatusBar.ApplyTheme(monacoDark);
                    if (_diagForm != null) _diagForm.ApplyTheme(monacoDark);
                }

                // Wire up the OnLspRequest event once the LspClient is available
                var lsp = _toolRegistry?.LspClientInstance;
                if (lsp != null && !_lspEventWired)
                {
                    _lspEventWired = true;
                    lsp.OnLspRequest += OnLspRequest;
                }

                // Ask the BRIDGE whether an LSP is up, not the bundled LspClient. When the IDE's own
                // ClarionLsp is the active client the bundled one is never started at all, so
                // lsp.IsRunning is false and this hid the pill on every tick — even with the CA
                // Editor showing live squiggles, because the squiggle pass (and every other
                // consumer) already routes through SharedLspBridge. The two clients also keep
                // SEPARATE diagnostics caches, so the read below has to go through the bridge too
                // or it looks in an empty dictionary.
                if (!SharedLspBridge.IsRunning)
                {
                    _lspStatusBar.SetDiagnostics(0, 0, hidden: true);
                    return;
                }

                string filePath = ResolveDiagnosticsTarget(lsp);
                if (string.IsNullOrEmpty(filePath))
                {
                    _lspStatusBar.SetDiagnostics(0, 0, hidden: true);
                    return;
                }

                // Deduplicate diagnostics by (line, message) — the Clarion LSP server
                // can emit the same diagnostic dozens of times per analysis cycle.
                var raw = SharedLspBridge.GetCachedDiagnostics(filePath);
                // null = the server has NEVER published for this file (bundled path reports it via
                // DiagnosticSet.WasPublished, shared path by the key being absent) — genuinely
                // unknown, NOT clean. An authoritatively clean file caches an EMPTY list instead,
                // so null-vs-empty already carries the distinction; it was being thrown away by
                // flattening both to 0/0, which painted a confident green "OK" over a file nothing
                // had been heard about yet.
                bool known = raw != null;
                // Nothing has ever been published for this file — ask, instead of reporting "unknown"
                // forever at a cache no one is going to fill. See RequestDiagnosticsOnce.
                if (!known) RequestDiagnosticsOnce(filePath);
                List<Services.LspClient.DiagnosticEntry> entries = null;
                int errors = 0, warnings = 0;
                if (raw != null && raw.Count > 0)
                {
                    var seen = new HashSet<string>();
                    entries = new List<Services.LspClient.DiagnosticEntry>();
                    foreach (var e in raw)
                    {
                        string key = e.Line + "|" + e.Severity + "|" + (e.Message ?? "");
                        if (seen.Add(key))
                        {
                            entries.Add(e);
                            if (e.Severity == 1) errors++;
                            else if (e.Severity == 2) warnings++;
                        }
                    }
                }

                // Only update if the file, the counts, or known-ness changed (avoid flicker).
                // `known` has to be in this test: unknown and clean are both 0/0, so without it the
                // pill would stay stuck on "○ …" once a file resolved to genuinely clean.
                if (filePath != _lastDiagFile || errors != _lastDiagErrors || warnings != _lastDiagWarnings
                    || known != _lastDiagKnown)
                {
                    _lastDiagFile = filePath;
                    _lastDiagErrors = errors;
                    _lastDiagWarnings = warnings;
                    _lastDiagKnown = known;
                    _lastDiagEntries = entries;
                    _lspStatusBar.SetDiagnostics(errors, warnings, hidden: false, known: known);

                    // Update the diagnostics form if it's visible
                    if (_diagForm != null && _diagForm.Visible)
                        _diagForm.UpdateDiagnostics(filePath, entries);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] PollLspUi error: " + ex.Message);
            }
        }

        private void OnLspRequest(string tool, string target)
        {
            try
            {
                string item = tool + ": " + target;

                // Dedupe: skip if identical to the most recent entry
                lock (_lspActivityBuffer)
                {
                    if (_lspActivityBuffer.Count > 0 && _lspActivityBuffer[0] == item)
                        return;
                    _lspActivityBuffer.Insert(0, item);
                    while (_lspActivityBuffer.Count > 5)
                        _lspActivityBuffer.RemoveAt(5);
                }

                // Marshal to UI thread to update the status bar
                if (!IsDisposed && _lspStatusBar != null)
                {
                    string[] snapshot;
                    lock (_lspActivityBuffer) { snapshot = _lspActivityBuffer.ToArray(); }
                    try { BeginInvoke((Action)(() => _lspStatusBar.SetActivity(snapshot))); }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Which theme the pill and the diagnostics window should wear: the ACTIVE editor's, not the
        /// process-wide CaEditorSettings.MonacoThemeDark mirror. That mirror records whichever Monaco
        /// page most recently booted or toggled — switching tabs posts nothing and moves nothing — so
        /// polling it alone left the diagnostics window wearing the theme of whatever surface last
        /// spoke rather than the editor being looked at. Same shape as ResolveDiagnosticsTarget below:
        /// ask the active editor, fall back to the global. The mirror stays the fallback (and stays a
        /// mirror), so nothing else that reads it changes behaviour.
        /// </summary>
        private bool ResolveEditorThemeDark()
        {
            try
            {
                bool? overlay = MonacoClarionEditor.ActiveEditorIsDark();
                if (overlay.HasValue) return overlay.Value;

                bool? modern = ModernEmbeditorViewContent.ActiveViewIsDark();
                if (modern.HasValue) return modern.Value;
            }
            catch { /* fall through to the global mirror */ }

            // The mirror is only written once a Monaco page has posted themeChanged, and its getter
            // collapses "never written" into LIGHT. Bottoming out there meant the diagnostics window
            // opened light for a dark-mode user who hadn't opened a CA Editor surface yet — the window
            // is reachable from the chat pane alone, so that is an ordinary way to arrive here, not an
            // edge case. Read the mirror only when it actually holds a value, and otherwise fall back
            // to this chat pane's own theme: it's the surface the user clicked the pill on, so it's a
            // far better guess than a hardcoded default.
            bool? mirror = CaEditorSettings.MonacoThemeDarkIfSet;
            if (mirror.HasValue) return mirror.Value;
            return _isDarkTheme;
        }

        // Diagnostics are cached as a SIDE EFFECT of a Monaco surface asking for them (the page's
        // scheduleDiagnostics → host → SharedLspBridge, which is what fills the cache). PollLspUi only
        // ever READ that cache, so a file no Monaco page had asked about stayed permanently "unknown":
        // the pill sat on the muted "○ …" forever and the window opened empty, with nothing in the loop
        // able to resolve it. Ask once per file so the unknown state can actually settle.
        //
        // Once per FILE, not once per tick: this is a real LSP round-trip with a timeout, so re-issuing
        // it every 2s against a file that genuinely has nothing to say would be a poll loop against the
        // language server. Switching target files re-arms it. Runs off the UI thread — the poll tick is
        // on it, and the request blocks.
        private string _diagRequestedFor;
        private int _diagRequestInFlight;

        private void RequestDiagnosticsOnce(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;
            if (string.Equals(_diagRequestedFor, filePath, StringComparison.OrdinalIgnoreCase)) return;
            if (System.Threading.Interlocked.CompareExchange(ref _diagRequestInFlight, 1, 0) != 0) return;
            _diagRequestedFor = filePath;   // set before dispatch so the next tick can't queue a duplicate
            System.Threading.Tasks.Task.Run(() =>
            {
                try { SharedLspBridge.GetDiagnostics(filePath); }
                catch (Exception ex) { Debug.WriteLine("[AssistantChatControl] diagnostics request failed: " + ex.Message); }
                finally { System.Threading.Interlocked.Exchange(ref _diagRequestInFlight, 0); }
            });
        }

        /// <summary>
        /// Which file the pill and the diagnostics window are about. There are TWO independent
        /// Monaco-backed editing surfaces in this addin, and either can be the one the developer is
        /// actually looking at:
        ///   1. MonacoClarionEditor — a Monaco squiggle OVERLAY on the native Clarion source editor
        ///      (ClarionEditor). This is what a plain "open a .clw and edit it" session uses, and its
        ///      _filePath is exactly what EditorService.GetActiveDocumentPath() resolves (confirmed
        ///      live via inspect_ide: all currently-open windows report as this type; get_active_file,
        ///      which calls GetActiveDocumentPath(), correctly returned the real path for one).
        ///   2. ModernEmbeditorViewContent — the separate CA Editor / embeditor tab surface. It does
        ///      NOT expose FileName/PrimaryFileName (GetActiveDocumentPath's reflection probes miss it
        ///      entirely), so it needs its own DiagnosticsCacheKey lookup as a distinct path, not a
        ///      fallback that GetActiveDocumentPath will ever satisfy for it.
        /// Try (1) first since it's the common case, then (2). LastActiveFilePath is the last resort —
        /// it follows the last file ANY LSP tool touched, which chat-driven hover/definition lookups
        /// and full-solution sweeps retarget to files nobody is editing.
        /// </summary>
        private string ResolveDiagnosticsTarget(LspClient lsp)
        {
            try
            {
                string active = _editorService?.GetActiveDocumentPath();
                // Reject a bare filename with no directory — GetActiveDocumentPath's last-resort
                // Title fallback returns that shape, and it can't key the diagnostics cache.
                if (!string.IsNullOrEmpty(active) && active.IndexOf('\\') >= 0)
                    return active;
            }
            catch { /* fall through */ }

            try
            {
                var view = ModernEmbeditorViewContent.ActiveModernView();
                string key = (view != null) ? view.DiagnosticsCacheKey : null;
                if (!string.IsNullOrEmpty(key)) return key;
            }
            catch { /* fall through to the last-LSP-activity path */ }

            return (lsp != null) ? lsp.LastActiveFilePath : null;
        }

        private void OnDiagnosticsBarClicked(object sender, EventArgs e)
        {
            if (_diagForm == null)
            {
                _diagForm = new Dialogs.DiagnosticsForm(
                    line => _editorService.GoToLine(line),
                    () => _lastDiagEntries,
                    () => _lastDiagFile);
                _diagForm.ApplyTheme(ResolveEditorThemeDark());
            }
            _diagForm.UpdateDiagnostics(_lastDiagFile, _lastDiagEntries);
            if (!_diagForm.Visible)
                _diagForm.Show(this);
            else
                _diagForm.BringToFront();
        }

        private void PollStatusLine()
        {
            try
            {
                var tab = _tabManager?.ActiveTab;
                if (tab == null || tab.IsHome || !tab.AssistantLaunched || tab.Renderer == null) return;
                if (!string.Equals(tab.AssistantBackend, "Claude", StringComparison.OrdinalIgnoreCase)) return;

                string filePath = Path.Combine(Path.GetTempPath(), "ca-statusline-" + tab.Id + ".json");
                if (!File.Exists(filePath)) return;

                string json = File.ReadAllText(filePath);
                // Only send if data changed or we switched tabs
                if (json == _lastStatusLineJson && tab.Id == _lastStatusLineTabId) return;
                _lastStatusLineJson = json;
                _lastStatusLineTabId = tab.Id;

                tab.Renderer.UpdateStatusLine(json);
            }
            catch { }
        }

        // GH #279: what the last run in this IDE did, for the solution it ran on: "Up to date", "Updated",
        // "Rebuilt" - or, since review D7a, "Error: ..." / "Index cancelled", which stay until the next run instead
        // of being painted over at once. Kept with the database's stamp (D7d): once something else writes the
        // database (index_codegraph, the standalone server) the line no longer describes it and is dropped.
        private readonly Services.IndexOutcomeMemo _indexOutcome = new Services.IndexOutcomeMemo();
        // Review D7e: an automatic check for ANOTHER solution asked for while a run is in flight runs after it.
        private readonly Services.IndexFollowUp _indexFollowUp = new Services.IndexFollowUp();
        // The solution the in-flight run indexes (null when none).
        private string _indexRunSlnPath;

        /// <summary>Review D6: OutOfProcessIndexer.OnModeDecided, carried through BackgroundWorker.ReportProgress.</summary>
        private sealed class IndexModeNotice
        {
            public readonly bool Incremental;
            public IndexModeNotice(bool incremental) { Incremental = incremental; }
        }

        /// <summary>
        /// GH #279: an AUTOMATIC incremental run (Work With Solution, the IDE opening a solution) starts as a
        /// quiet check: header text, no spinner, no window. A manual Reindex/Update, an MCP run and an
        /// automatic FULL run (no database yet - certain to be real work) say "Indexing..."/"Updating..." at once.
        /// </summary>
        internal static bool IsQuietIndexCheck(bool showsWindow, bool incremental)
        {
            return !showsWindow && incremental;
        }

        /// <summary>
        /// GH #279: the header's line for a finished run, so an up-to-date check reads differently from a run
        /// that changed something. Null for no result (the header falls back to the database's time).
        /// </summary>
        internal static string IndexOutcomeText(ClarionCodeGraph.Graph.IndexResult result, DateTime when)
        {
            if (result == null) return null;
            string at = when.ToString("MMM d HH:mm");
            if (result.Incremental && result.UpToDate)
                return "Up to date (checked " + at + ")";
            if (result.Incremental)
                return "Updated: " + at;
            if (result.RequestedIncremental && result.UpgradedFromFeatureLevel > 0)
                return "Rebuilt (index upgrade): " + at;
            return "Indexed: " + at;
        }

        private void UpdateIndexStatus()
        {
            if (!_header.IsReady) return;
            string dbPath = CurrentDbPath;
            string outcomeText, outcomeStyle;
            if (_indexOutcome.TryGet(_currentSlnPath, Services.IndexOutcomeMemo.StampOf(dbPath), out outcomeText, out outcomeStyle))
            {
                _header.SetIndexStatus(outcomeText, outcomeStyle);
            }
            else if (!string.IsNullOrEmpty(dbPath) && File.Exists(dbPath))
            {
                var fi = new FileInfo(dbPath);
                _header.SetIndexStatus("Indexed: " + fi.LastWriteTime.ToString("MMM d HH:mm"));
            }
            else
            {
                _header.SetIndexStatus("Not indexed", "warning");
            }
        }

        private void OpenFolder(string path)
        {
            try
            {
                string dir = File.Exists(path) ? Path.GetDirectoryName(path) : path;
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch { }
        }

        private void RemoveSolutionFromHistory(string path)
        {
            // Add to suppressed list so it stays hidden from the home page
            // (we don't modify Clarion's own RecentOpen.xml)
            string suppressed = _settings.Get("SuppressedSolutions") ?? "";
            var suppressedList = new System.Collections.Generic.List<string>(suppressed.Split('|'));
            suppressedList.RemoveAll(p => string.IsNullOrEmpty(p));
            if (!suppressedList.Exists(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
                suppressedList.Add(path);
            _settings.Set("SuppressedSolutions", string.Join("|", suppressedList));

            // Also remove from internal SolutionHistory if present
            string history = _settings.Get("SolutionHistory") ?? "";
            var histList = new System.Collections.Generic.List<string>(history.Split('|'));
            histList.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            _settings.Set("SolutionHistory", string.Join("|", histList));

            LoadSolutionHistory(); // also re-show the solution in the header
        }

        private void OnBrowseSolutionForNewTab()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Filter = "Clarion Solution (*.sln)|*.sln";
                dlg.Title = "Select Clarion Solution";
                if (!string.IsNullOrEmpty(_currentSlnPath))
                    dlg.InitialDirectory = Path.GetDirectoryName(_currentSlnPath);

                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    AddToSolutionHistory(dlg.FileName);
                    LoadSolutionHistory();
                            OpenSolutionInNewTab(dlg.FileName);
                }
            }
        }

        private void OpenSolutionInNewTab(string slnPath, Services.ClaudeSessionInfo resume = null)
        {
            System.Diagnostics.Debug.WriteLine("[AssistantChatControl] OpenSolutionInNewTab: " + slnPath);
            if (string.IsNullOrEmpty(slnPath) || !File.Exists(slnPath))
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] OpenSolutionInNewTab ABORTED: path empty or not found");
                return;
            }

            // Update global solution state
            _currentSlnPath = slnPath;
            AddToSolutionHistory(slnPath);
            LoadSolutionHistory();

            // Opening a solution indexes it, silently (ticket 7f1c67b2). This is a deliberate
            // user action — the browse dialog, or the "Work with active solution" card — so it
            // is exactly the moment indexing SHOULD start.
            //
            // It lives here rather than in LoadSolutionHistory, where it used to. That method
            // has several callers and re-shows the solution, so indexing from it fired on
            // essentially any refresh: once at startup and again on opening a solution, which is
            // how two runs ended up colliding on the same database. LoadSolutionHistory loads a
            // list; it should not start work.
            //
            // Not a double-fire with OnSolutionChanged: that handles the IDE opening another
            // solution, and it only fires when the IDE's solution differs from _currentSlnPath,
            // which this method has just set. Neither calls the other.
            string autoDbPath = Path.Combine(
                Path.GetDirectoryName(slnPath),
                Path.GetFileNameWithoutExtension(slnPath) + ".codegraph.db");
            RunIndexAutomatic(File.Exists(autoDbPath));

            string name = Path.GetFileNameWithoutExtension(slnPath);
            var renderer = new WebViewTerminalRenderer { Dock = DockStyle.Fill };
            var tab = _tabManager.CreateTerminalTab(name, renderer);
            tab.SolutionPath = slnPath;
            tab.FollowsIdeSolution = true;   // its label follows the IDE's solution from here on (9e1bd280)
            tab.WorkingDirectory = Path.GetDirectoryName(slnPath);
            tab.VersionConfig = _currentVersionConfig;
            if (resume != null)
            {
                // The catalog listed it for this folder, so its cwd IS WorkingDirectory: --resume finds
                // the transcript only from the folder the session started in (f9843525).
                tab.ResumeSessionId = resume.Id;
                tab.PreferredAgentName = resume.AgentName;
                // Renamed by the developer: resume without -n, so the title (their only clue to which
                // session is which) is not reset to CA<n>. Never-renamed sessions keep -n as before.
                tab.ResumeKeepsTitle = resume.Title != null;
                tab.RequestedBackend = "Claude";   // resume is a Claude Code session, whatever the dropdown says
            }

            // Wire renderer events to per-tab handlers
            renderer.DataReceived += data => OnTabRendererDataReceived(tab, data);
            renderer.TerminalResized += (s, ev) => OnTabRendererResized(tab, ev);
            renderer.Initialized += (s, ev) => OnTabRendererInitialized(tab);
            System.Diagnostics.Debug.WriteLine("[AssistantChatControl] Events wired for tab " + tab.Id + ", calling ActivateTab");

            _tabManager.ActivateTab(tab.Id);
            System.Diagnostics.Debug.WriteLine("[AssistantChatControl] ActivateTab completed for tab " + tab.Id);
        }

        private void CloseTerminalTab(string tabId)
        {
            var tab = _tabManager.FindTab(tabId);
            if (tab == null || tab.IsHome) return;

            if (_knowledgeService != null && tab.SessionId > 0)
            {
                try { _knowledgeService.EndSession(tab.SessionId, null); }
                catch { }
            }

            // Clean up status line temp file
            try
            {
                string statusFile = Path.Combine(Path.GetTempPath(), "ca-statusline-" + tabId + ".json");
                if (File.Exists(statusFile)) File.Delete(statusFile);
            }
            catch { }

            _tabManager.CloseTab(tabId);
        }

        #endregion

        #region Schema Sources

        // Schema Sources and Source Control are SOLUTION settings (82938fc7): one SchemaSourcesView for the
        // whole pane, keyed on _currentSlnPath, shown under the header while its header tab is active. It
        // used to be one per chat tab, in a collapsed bar above the terminal that few people ever opened.

        /// <summary>Header tab switch: show the panel for Schema Sources / Source Control, hide it for Solution.</summary>
        private void OnHeaderTab(string tab)
        {
            bool show = HeaderWebView.IsPanelTab(tab);
            if (show) EnsureSchemaView();
            if (!SchemaViewAlive) return;
            if (show) _schemaView.SetMode(tab);
            _schemaView.Visible = show && !_header.Collapsed;
        }

        private const string HeaderCollapsedKey = "Header.Collapsed";

        /// <summary>
        /// The title row's chevron (GH #339). The header has already resized itself; hide or restore the panel under
        /// it (its tab stays active) and save the state for the next session.
        /// </summary>
        private void OnHeaderCollapsed()
        {
            OnHeaderTab(_header.ActiveTab);
            _settings.Set(HeaderCollapsedKey, _header.Collapsed ? "true" : "false");
        }

        /// <summary>
        /// Create the panel the first time its tab opens (4d63b995). It takes the header's current zoom and pane
        /// height: the header raises LayoutChanged before the headerTab action, so the panel missed that one.
        /// Its data arrives from OnSchemaSourcesReady once the page loads.
        /// </summary>
        private void EnsureSchemaView()
        {
            if (SchemaViewAlive || IsDisposed || Disposing || _header == null) return;
            _schemaView = new SchemaSourcesView
            {
                Visible = false,
                ScaleCorrection = _header.ScaleCorrection,
                PaneHeight = _header.PanePixelHeight,
                ZoomFactor = _header.ZoomFactor
            };
            _schemaView.ActionReceived += OnSchemaSourceAction;
            _schemaView.Ready += OnSchemaSourcesReady;
            _schemaView.ZoomChanged += (s, e) => { if (SchemaViewAlive) _header.ZoomFactor = _schemaView.ZoomFactor; };
            _schemaView.SetTheme(_isDarkTheme);
            // Docking runs from the highest child index down: the panel's index sits just under the header's,
            // so the order is header, panel, tab strip, content.
            Controls.Add(_schemaView);
            Controls.SetChildIndex(_schemaView, Controls.GetChildIndex(_header));
        }

        /// <summary>The panel's page loaded (NavigationCompleted): the one initial push.</summary>
        private void OnSchemaSourcesReady(object sender, EventArgs e)
        {
            if (!SchemaViewAlive) return;
            _schemaView.SetTheme(_isDarkTheme);
            if (HeaderWebView.IsPanelTab(_header.ActiveTab)) _schemaView.SetMode(_header.ActiveTab);
            try { _schemaView.SendMessage("{\"type\":\"setRepoAccounts\",\"accounts\":" + BuildGitHubAccountsJson() + "}"); }
            catch { }
            RefreshSolutionSettings(force: true);
        }

        // The solution the badge and the panel last showed; RefreshSolutionSettings skips a repeat.
        private string _settingsSlnPath;

        /// <summary>
        /// Re-send everything keyed on the solution: the linked sources (and the header's badge count) and the
        /// Source Control repo link. Call it wherever _currentSlnPath changes; it does nothing when the solution
        /// is the one last shown, unless forced. Safe before the panel is ready: the badge still updates, and
        /// the panel gets its data from OnSchemaSourcesReady.
        /// </summary>
        private void RefreshSolutionSettings(bool force = false)
        {
            if (_header == null || !_header.IsReady) return;   // OnHeaderReady reloads the solution, which lands here
            if (!force && string.Equals(_currentSlnPath, _settingsSlnPath, StringComparison.OrdinalIgnoreCase)) return;
            _settingsSlnPath = _currentSlnPath;
            _solutionStamp.Advance();   // an actual change: views drawn before it are stale even if the path comes back (A->B->A)
            SendSchemaSources();
            SendRepoData();   // re-stamps the repo fields: an edit in flight for the old solution is discarded
            // An open Manage Sources modal was drawn for the old solution: redraw its checkboxes for this one
            // (the add/edit form, which is global, is left as it is).
            if (SchemaViewReady && _schemaView.ModalOpen) SendGlobalSourcesToModal();
        }

        // Solution + generation stamped into the modal and the repo fields; advanced on every actual change.
        private readonly SolutionStamp _solutionStamp = new SolutionStamp();

        /// <summary>
        /// Solution-keyed writes (82938fc7): the modal and the repo fields echo the solution AND the generation
        /// they were drawn for (the host stamps both). True when either is no longer current - the IDE or the
        /// dropdown switched solutions while the modal was open or a field had focus, including a switch away
        /// and back (A->B->A), which the path alone cannot see - so the caller writes nothing.
        /// </summary>
        private bool IsStaleSolutionAction(string action, Dictionary<string, object> payload)
        {
            object o;
            string shownSln = payload.TryGetValue("sln", out o) ? o as string : null;
            long shownGen = -1;
            if (payload.TryGetValue("gen", out o) && o != null)
            {
                try { shownGen = Convert.ToInt64(o); } catch { shownGen = -1; }
            }
            if (_solutionStamp.Matches(shownSln, shownGen, _currentSlnPath)) return false;
            System.Diagnostics.Debug.WriteLine("[schema] stale action=" + action + " shown=" + (shownSln ?? "(none)")
                + " gen=" + shownGen + " current=" + (_currentSlnPath ?? "(none)") + " gen=" + _solutionStamp.Gen);
            return true;
        }

        /// <summary>Tell the panel a write was refused as stale, after its view was re-sent (it shows a note).</summary>
        private void SendStaleRefused()
        {
            if (SchemaViewReady) _schemaView.SendMessage("{\"type\":\"staleRefused\"}");
        }

        private static Dictionary<string, object> ParsePayload(string data)
        {
            try
            {
                return new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(data ?? "")
                    as Dictionary<string, object>;
            }
            catch { return null; }
        }


        private bool SchemaViewAlive
        {
            get { return _schemaView != null && !_schemaView.IsDisposed; }
        }

        private bool SchemaViewReady
        {
            get { return SchemaViewAlive && _schemaView.IsReady; }
        }

        /// <summary>Marshal a panel update from a worker thread; dropped if the pane or the panel is gone.</summary>
        private void PostToSchemaView(Action<SchemaSourcesView> update)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    var view = _schemaView;
                    if (view != null && !view.IsDisposed) update(view);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void SendSchemaSources()
        {
            string slnPath = _currentSlnPath ?? "";
            string json = "[]";
            int count = 0;
            if (!string.IsNullOrEmpty(slnPath))
            {
                try
                {
                    var sources = Services.SchemaGraphService.GetSourcesForSolution(slnPath);
                    count = sources.Count;
                    // Until the panel first loads (the first time its tab opens) the badge needs only the count,
                    // not each source's status database.
                    if (SchemaViewReady) json = BuildSourcesJson(sources);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[AssistantChatControl] SendSchemaSources error: " + ex.Message);
                }
            }

            // The badge and the list come from the same query, so they cannot disagree.
            if (_header != null && _header.IsReady) _header.SetSchemaCount(count);
            if (SchemaViewReady) _schemaView.SetSources(json);
        }

        private static string BuildSourcesJson(List<Dictionary<string, object>> sources)
        {
            var sb = new System.Text.StringBuilder("[");
            for (int i = 0; i < sources.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var src = sources[i];
                string id = (string)src["id"];
                string name = (string)src["name"];
                string type = (string)src["type"];
                string connInfo = (string)src["connectionInfo"];

                // Get index status
                var status = Services.SchemaGraphService.GetSourceStatus(id, type, connInfo);
                bool indexed = (bool)status["indexed"];
                int tableCount = status.ContainsKey("tableCount") ? (int)status["tableCount"] : 0;
                string lastIndexed = status.ContainsKey("lastIndexed") ? (string)status["lastIndexed"] : null;

                sb.AppendFormat("{{\"id\":\"{0}\",\"name\":\"{1}\",\"type\":\"{2}\",\"indexed\":{3},\"tableCount\":{4},\"lastIndexed\":{5}}}",
                    EscJson(id), EscJson(name), EscJson(type),
                    indexed ? "true" : "false", tableCount,
                    lastIndexed != null ? "\"" + EscJson(lastIndexed) + "\"" : "null");
            }
            sb.Append("]");
            return sb.ToString();
        }

        private void SendRepoData()
        {
            if (!SchemaViewReady) return;

            // The account list is not per solution; OnSchemaSourcesReady sends it. Send the solution's repo link,
            // or clear the fields: a solution with no link must not keep showing the previous solution's.
            string accountId = "", repoName = "";
            string slnPath = _currentSlnPath ?? "";
            if (!string.IsNullOrEmpty(slnPath))
            {
                try
                {
                    var repo = Services.SchemaGraphService.GetSolutionRepo(slnPath);
                    if (repo != null)
                    {
                        accountId = repo["accountId"];
                        repoName = repo["repoName"];
                    }
                }
                catch { }
            }
            _schemaView.SendMessage(
                "{\"type\":\"setSolutionRepo\",\"sln\":\"" + EscJson(slnPath) + "\",\"gen\":" + _solutionStamp.Gen + ",\"accountId\":\"" + EscJson(accountId) +
                "\",\"repoName\":\"" + EscJson(repoName) + "\"}");
        }

        private void OnSchemaSourceAction(object sender, SchemaSourceActionEventArgs e)
        {
            switch (e.Action)
            {
                case "getGlobalSources":
                    SendGlobalSourcesToModal();
                    break;

                case "addSource":
                    HandleAddSource(e.Data);
                    break;

                case "editSource":
                    HandleEditSource(e.Data);
                    break;

                case "deleteSource":
                    HandleDeleteSource(e.Data);
                    break;

                case "applySourceSelection":
                    HandleApplySelection(e.Data);
                    break;

                case "indexSource":
                    HandleIndexSource(e.Data);
                    break;

                case "testConnection":
                    HandleTestConnection(e.Data);
                    break;

                case "setSolutionRepo":
                    HandleSetSolutionRepo(e.Data);
                    break;

                case "browseFile":
                    HandleBrowseFile(e.Data);
                    break;
            }
        }

        private void SendGlobalSourcesToModal()
        {
            if (!SchemaViewReady) return;
            try
            {
                string slnPath = _currentSlnPath ?? "";
                var allSources = Services.SchemaGraphService.GetAllSources();
                var linkedSources = Services.SchemaGraphService.GetSourcesForSolution(slnPath);
                var linkedIdSet = new System.Collections.Generic.HashSet<string>();
                foreach (var ls in linkedSources)
                    linkedIdSet.Add((string)ls["id"]);

                // Build global sources JSON — mask passwords before sending to WebView
                var sb = new System.Text.StringBuilder("[");
                for (int i = 0; i < allSources.Count; i++)
                {
                    if (i > 0) sb.Append(",");
                    var src = allSources[i];
                    string connInfo = (string)src["connectionInfo"];
                    string maskedConnInfo = MaskPassword(connInfo);
                    sb.AppendFormat("{{\"id\":\"{0}\",\"name\":\"{1}\",\"type\":\"{2}\",\"connectionInfo\":\"{3}\"}}",
                        EscJson((string)src["id"]), EscJson((string)src["name"]),
                        EscJson((string)src["type"]), EscJson(maskedConnInfo));
                }
                sb.Append("]");

                // Build linked IDs JSON
                var idSb = new System.Text.StringBuilder("[");
                int idx = 0;
                foreach (var id in linkedIdSet)
                {
                    if (idx++ > 0) idSb.Append(",");
                    idSb.Append("\"" + EscJson(id) + "\"");
                }
                idSb.Append("]");

                _schemaView.SetGlobalSources(sb.ToString(), idSb.ToString(), slnPath, _solutionStamp.Gen);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] SendGlobalSources error: " + ex.Message);
            }
        }

        private void HandleAddSource(string data)
        {
            try
            {
                string name = ExtractJsonField(data, "name");
                string type = ExtractJsonField(data, "type");
                string connInfo = ExtractJsonField(data, "connectionInfo");
                Services.SchemaGraphService.AddSource(name, type, connInfo);
                SendGlobalSourcesToModal();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] AddSource error: " + ex.Message);
            }
        }

        private void HandleEditSource(string data)
        {
            try
            {
                string id = ExtractJsonField(data, "id");
                string name = ExtractJsonField(data, "name");
                string type = ExtractJsonField(data, "type");
                string connInfo = ExtractJsonField(data, "connectionInfo");
                connInfo = RestorePasswordIfPlaceholder(connInfo, id);
                Services.SchemaGraphService.UpdateSource(id, name, type, connInfo);
                SendGlobalSourcesToModal();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] EditSource error: " + ex.Message);
            }
        }

        private void HandleDeleteSource(string data)
        {
            try
            {
                Services.SchemaGraphService.DeleteSource(data);
                SendGlobalSourcesToModal();
                SendSchemaSources();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] DeleteSource error: " + ex.Message);
            }
        }

        private void HandleApplySelection(string data)
        {
            try
            {
                // {sln, gen, ids}: sln and gen are the solution and generation the modal was drawn for.
                var payload = ParsePayload(data);
                if (payload == null) return;
                if (IsStaleSolutionAction("applySourceSelection", payload))
                {
                    SendGlobalSourcesToModal();   // redraw for the current solution; nothing is written
                    SendStaleRefused();
                    return;
                }
                string slnPath = _currentSlnPath;

                var selectedIds = new System.Collections.Generic.List<string>();
                object ids;
                if (payload.TryGetValue("ids", out ids) && ids is object[])
                {
                    foreach (object o in (object[])ids)
                    {
                        string id = o as string;
                        if (!string.IsNullOrEmpty(id)) selectedIds.Add(id);
                    }
                }

                // Get current linked IDs
                var currentLinked = Services.SchemaGraphService.GetSourcesForSolution(slnPath);
                var currentIds = new System.Collections.Generic.HashSet<string>();
                foreach (var src in currentLinked)
                    currentIds.Add((string)src["id"]);

                // Add new links
                foreach (string id in selectedIds)
                {
                    if (!currentIds.Contains(id))
                        Services.SchemaGraphService.LinkSourceToSolution(slnPath, id);
                }

                // Remove unlinked
                foreach (string id in currentIds)
                {
                    if (!selectedIds.Contains(id))
                        Services.SchemaGraphService.UnlinkSourceFromSolution(slnPath, id);
                }

                SendSchemaSources();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] ApplySelection error: " + ex.Message);
            }
        }

        private void HandleIndexSource(string sourceId)
        {
            // Run indexing on a background thread to avoid blocking UI
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string statusJson;
                try
                {
                    string result = Services.SchemaGraphService.IndexSource(sourceId);
                    bool isError = result != null && result.StartsWith("Error");

                    // Get updated status
                    var source = Services.SchemaGraphService.GetSource(sourceId);
                    string type = source != null ? (string)source["type"] : "";
                    string connInfo = source != null ? (string)source["connectionInfo"] : "{}";
                    var status = Services.SchemaGraphService.GetSourceStatus(sourceId, type, connInfo);

                    // Build status JSON
                    if (isError)
                    {
                        statusJson = "{\"error\":\"" + EscJson(result) + "\"}";
                    }
                    else
                    {
                        int tCount = status.ContainsKey("tableCount") ? (int)status["tableCount"] : 0;
                        string lastIdx = status.ContainsKey("lastIndexed") ? (string)status["lastIndexed"] : null;
                        statusJson = string.Format("{{\"tableCount\":{0},\"lastIndexed\":{1}}}",
                            tCount, lastIdx != null ? "\"" + EscJson(lastIdx) + "\"" : "null");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[AssistantChatControl] IndexSource error: " + ex.Message);
                    statusJson = "{\"error\":\"" + EscJson(ex.Message) + "\"}";
                }

                // Send back to the panel on the UI thread
                PostToSchemaView(view => view.SetIndexStatus(sourceId, statusJson));
            });
        }

        private void HandleSetSolutionRepo(string data)
        {
            try
            {
                // {sln, gen, accountId, repoName}
                var payload = ParsePayload(data);
                if (payload == null) return;
                if (IsStaleSolutionAction("setSolutionRepo", payload))
                {
                    SendRepoData();   // put back the current solution's link; nothing is written
                    SendStaleRefused();
                    return;
                }
                string slnPath = _currentSlnPath;
                object o;
                string accountId = payload.TryGetValue("accountId", out o) ? o as string : null;
                string repoName = payload.TryGetValue("repoName", out o) ? o as string : null;
                Services.SchemaGraphService.SetSolutionRepo(slnPath, accountId, repoName);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] SetSolutionRepo error: " + ex.Message);
            }
        }

        private void HandleBrowseFile(string data)
        {
            try
            {
                string editId = ExtractJsonField(data, "editId") ?? "new";
                string type = ExtractJsonField(data, "type") ?? "dctx";

                if (type == "dctx")
                {
                    using (var dlg = new OpenFileDialog())
                    {
                        dlg.Filter = "Clarion Dictionary (*.dctx)|*.dctx|All files (*.*)|*.*";
                        dlg.Title = "Select Clarion Dictionary";
                        if (dlg.ShowDialog() == DialogResult.OK && SchemaViewReady)
                            _schemaView.SendBrowseResult(dlg.FileName, editId);
                    }
                }
                else if (type == "sqlite")
                {
                    using (var dlg = new OpenFileDialog())
                    {
                        dlg.Filter = "SQLite Database (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|All files (*.*)|*.*";
                        dlg.Title = "Select SQLite Database";
                        if (dlg.ShowDialog() == DialogResult.OK && SchemaViewReady)
                            _schemaView.SendBrowseResult(dlg.FileName, editId);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] BrowseFile error: " + ex.Message);
            }
        }

        private void HandleTestConnection(string data)
        {
            string type = ExtractJsonField(data, "type") ?? "";
            string connInfo = ExtractJsonField(data, "connectionInfo") ?? "{}";

            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                bool success = false;
                string message;
                try
                {
                    if (type == "mssql")
                    {
                        string connStr = Services.SchemaGraphService.BuildMssqlConnectionString(connInfo);
                        using (var conn = new System.Data.SqlClient.SqlConnection(connStr))
                        {
                            conn.Open();
                            message = "Connected to " + conn.Database;
                            success = true;
                        }
                    }
                    else if (type == "postgres")
                    {
                        string connStr = Services.SchemaGraphService.BuildPostgresConnectionString(connInfo);
                        string loadError;
                        var asm = Services.NpgsqlLoader.TryLoad(out loadError);
                        if (asm == null)
                        {
                            message = loadError;
                        }
                        else
                        {
                            var connType = asm.GetType("Npgsql.NpgsqlConnection");
                            using (var conn = (System.Data.Common.DbConnection)Activator.CreateInstance(connType, connStr))
                            {
                                conn.Open();
                                message = "Connected to " + conn.Database;
                                success = true;
                            }
                        }
                    }
                    else
                    {
                        message = "Test not supported for type: " + type;
                    }
                }
                catch (Exception ex)
                {
                    message = ex.Message;
                }

                string resultJson = "{\"type\":\"testConnectionResult\",\"success\":" + (success ? "true" : "false") +
                    ",\"message\":\"" + EscJson(message) + "\"}";
                PostToSchemaView(view => view.SendMessage(resultJson));
            });
        }

        private const string PasswordPlaceholder = "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022";

        /// <summary>Replace password value with placeholder for safe display in WebView.</summary>
        private static string MaskPassword(string connectionInfoJson)
        {
            if (string.IsNullOrEmpty(connectionInfoJson)) return connectionInfoJson;
            string password = ExtractJsonField(connectionInfoJson, "password");
            if (string.IsNullOrEmpty(password)) return connectionInfoJson;
            // Replace the password value with a placeholder
            return connectionInfoJson.Replace("\"password\":\"" + password.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                "\"password\":\"" + PasswordPlaceholder + "\"");
        }

        /// <summary>If the password is the placeholder, preserve the existing stored password.</summary>
        private static string RestorePasswordIfPlaceholder(string newConnInfo, string sourceId)
        {
            string newPassword = ExtractJsonField(newConnInfo, "password");
            if (newPassword != PasswordPlaceholder) return newConnInfo;

            // Get existing password from stored source
            var existing = Services.SchemaGraphService.GetSource(sourceId);
            if (existing == null) return newConnInfo;
            string existingConnInfo = (string)existing["connectionInfo"];
            string existingPassword = ExtractJsonField(existingConnInfo, "password");
            if (string.IsNullOrEmpty(existingPassword)) return newConnInfo;

            return newConnInfo.Replace("\"password\":\"" + PasswordPlaceholder + "\"",
                "\"password\":\"" + existingPassword.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
        }

        private static string ExtractJsonField(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            string pattern = "\"" + key + "\":";
            int idx = json.IndexOf(pattern, StringComparison.Ordinal);
            if (idx < 0) return null;
            idx += pattern.Length;
            while (idx < json.Length && json[idx] == ' ') idx++;
            if (idx >= json.Length) return null;
            if (json[idx] == '"')
            {
                idx++;
                var sb = new System.Text.StringBuilder();
                while (idx < json.Length)
                {
                    char c = json[idx];
                    if (c == '\\' && idx + 1 < json.Length) { sb.Append(json[idx + 1]); idx += 2; continue; }
                    if (c == '"') break;
                    sb.Append(c);
                    idx++;
                }
                return sb.ToString();
            }
            int start = idx;
            while (idx < json.Length && json[idx] != ',' && json[idx] != '}') idx++;
            return json.Substring(start, idx - start).Trim();
        }

        #endregion

        #region Indexing

        /// <summary>The IDE's active redirection service (version .red + local project override),
        /// for hosts that construct their own CodeGraphIndexer (index_codegraph parity).</summary>
        public Services.RedFileService ActiveRedFileService
        {
            get { return _redFileService; }
        }

        /// <summary>
        /// Library paths for CodeGraph indexing, derived from the active .red's .inc search
        /// paths. ONE implementation shared by RunIndex (index_solution) and the index_codegraph
        /// MCP tool — the two used to disagree (index_codegraph passed none at all), so how
        /// complete the graph was depended on which tool indexed last (ticket d1a0aea6).
        /// </summary>
        public List<string> BuildIndexLibraryPaths()
        {
            if (_redFileService == null) return null;
            var incPaths = _redFileService.GetSearchPaths(".inc");
            return incPaths.Count > 0 ? incPaths : null;
        }

        /// <summary>
        /// Shows the index progress window OWNED by the Clarion main window.
        ///
        /// Ownership, not TopMost, and the distinction is the whole point. An ownerless
        /// Show() creates a window with no z-order relationship to the IDE, so the moment
        /// Clarion takes the foreground back — which is immediately, since the click that
        /// started the run returns focus to the IDE — the window drops behind it and reads
        /// as "closed". John hit exactly that on the 7f1c67b2 failure test and had to drag
        /// the IDE aside to find the error. A background index that fails invisibly is the
        /// precise thing this window exists to prevent, so that is a real defect, not a nit.
        ///
        /// Windows never lets an owned window fall behind its owner, which is the property
        /// wanted here. TopMost would also keep it visible but floats it over EVERY
        /// application on the desktop for the whole run — wrong scope for a progress window
        /// that can be up for half a minute.
        ///
        /// Owner resolution is deliberately ordered and null-tolerant: the workbench main
        /// form is the window we must not sit behind, FindForm() covers a floating/undocked
        /// pad, and Show(null) is legal WinForms that degrades to today's behaviour rather
        /// than throwing. The SD-fork workbench probe can return null, so it is never assumed.
        /// </summary>
        private void ShowIndexProgress(Dialogs.IndexProgressForm form)
        {
            Form owner = null;
            try { owner = ICSharpCode.SharpDevelop.Gui.WorkbenchSingleton.Workbench as Form; }
            catch { owner = null; }
            if (owner == null || owner.IsDisposed)
            {
                try { owner = FindForm(); } catch { owner = null; }
            }
            if (owner != null && owner.IsDisposed) owner = null;

            try { form.Show(owner); }
            catch { try { form.Show(); } catch { } }

            // Show() alone puts it in front; Activate() makes sure it is the focused window
            // when it appears for a FAILURE, which is the case nobody must be able to miss.
            try { form.Activate(); } catch { }
        }

        public void RunIndex(bool incremental)
        {
            RunIndex(incremental, true, null, null);
        }

        /// <summary>
        /// Automatic index runs (ticket 7f1c67b2). Same work, no progress window, and no
        /// modal complaint if it cannot start — the developer did not ask for this run, so
        /// it must not interrupt them to report on itself.
        ///
        /// It is NOT silent about failing. The header status still shows the run and still
        /// shows an error, and a run that FAILS opens the progress window so the failure is
        /// impossible to miss. Only success and "refused, another run already owns this
        /// database" stay quiet — a refusal means the work is already happening, which is
        /// not something to interrupt anyone about.
        /// </summary>
        public void RunIndexAutomatic(bool incremental)
        {
            RunIndex(incremental, false, null, null);
        }

        /// <summary>
        /// RunIndex with external observers (ticket 0d788f8b: MCP progress streaming).
        /// Both callbacks fire on the UI thread and are best-effort — an observer
        /// exception must never disturb the run or the progress window.
        /// externalCompleted is called exactly once on every terminal path (error,
        /// cancel, success, and start-refused) with a human-readable summary.
        /// </summary>
        // True while an index BackgroundWorker is in flight. Every RunIndex execution is on
        // the UI thread (buttons directly, MCP via BeginInvoke), so a plain bool is race-free.
        // Guards the MCP path: the header buttons are disabled during a run, but a streaming
        // client that timed out could otherwise retry into a second concurrent run writing
        // the same database (Codex adversary finding, run 1).
        private bool _indexRunInProgress;

        public void RunIndex(bool incremental,
            Action<ClarionCodeGraph.Graph.IndexProgressEvent> externalProgress,
            Action<string> externalCompleted)
        {
            RunIndex(incremental, true, externalProgress, externalCompleted);
        }

        public void RunIndex(bool incremental,
            bool showProgressWindow,
            Action<ClarionCodeGraph.Graph.IndexProgressEvent> externalProgress,
            Action<string> externalCompleted)
        {
            if (string.IsNullOrEmpty(_currentSlnPath) || !File.Exists(_currentSlnPath))
            {
                if (externalCompleted != null)
                {
                    // MCP-triggered: report instead of popping a modal at the developer.
                    try { externalCompleted("Error: no solution is selected in the IDE."); } catch { }
                    return;
                }
                // An automatic run with no solution is a no-op, not a mistake worth a dialog.
                if (!showProgressWindow) return;
                MessageBox.Show("Please select a solution first.", "Index", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (_indexRunInProgress)
            {
                if (externalCompleted != null)
                {
                    try
                    {
                        externalCompleted("Error: an index run is already in progress in this IDE — "
                            + "wait for it to finish (watch the progress window) before starting another.");
                    }
                    catch { }
                    return;
                }
                // Automatic run, and another is already running: the work is in hand. Saying so
                // out loud is exactly the error 7f1c67b2 exists to remove. But only when it is the SAME
                // solution (review D7e): Work With Solution on A and then quickly on B must still check B,
                // so B's check is queued and runs when A's run ends.
                if (!showProgressWindow)
                {
                    _indexFollowUp.Queue(_indexRunSlnPath, _currentSlnPath);
                    return;
                }
                MessageBox.Show("An index run is already in progress.", "Index",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _header.SetIndexButtonsEnabled(false);
            // GH #279: an AUTOMATIC incremental run starts as a quiet check. Work With Solution runs one on
            // every open, and on an up-to-date solution it finds nothing to do - but a spinner reading
            // "Updating..." told the developer the index was being rebuilt every time. The spinner appears
            // only once the run is known to be real work (see showRealWork below), which an up-to-date check
            // never is.
            bool quietCheck = IsQuietIndexCheck(showProgressWindow, incremental);
            bool realWorkSeen = false;
            bool? effectiveIncremental = null;   // what the indexer says it runs, once it says (review D6)
            if (quietCheck)
                _header.SetIndexStatus(Services.IndexHeaderText.Checking, "");
            else
                _header.SetIndexStatus(Services.IndexHeaderText.WorkText(incremental, null), "active");

            string slnPath = _currentSlnPath;
            // Review D6 / D7b: the spinner for a run known to do real work, worded for what it runs ("Rebuilding
            // index..." for an incremental request that runs full). Painted only while the header still shows THIS
            // run's solution: a run for A must not put its spinner on B's header after the developer switched.
            Action showRealWork = () =>
            {
                realWorkSeen = true;
                if (string.Equals(slnPath, _currentSlnPath, StringComparison.OrdinalIgnoreCase))
                    _header.SetIndexStatus(Services.IndexHeaderText.WorkText(incremental, effectiveIncremental), "active");
            };

            // Index against the IDE's CURRENT Build > Set Clarion Version (16d140e9): re-check it now rather
            // than trust the .red loaded at the last solution change.
            SyncVersionWithIde();
            // GH #261: and re-read the .red when it (or a file it {include}s) changed since it was loaded:
            // an edit to the redirection must show in the next index, not after an IDE restart.
            if (_redFileService != null && _redFileService.IsStale()) LoadRedFile();

            // Build library paths from RED file .inc search paths
            List<string> libPaths = BuildIndexLibraryPaths();
            var activeRed = _redFileService;
            // GH #245: resolve through the build configuration's .red sections, as resolve_red_path does. Read
            // here, on the UI thread, where the IDE's active configuration can be asked.
            string buildConfiguration = ClarionAssistant.Services.McpToolRegistry.BuildConfigurationForIndex(slnPath);

            _header.ClearIndexLog();

            string dbPath = Path.Combine(
                Path.GetDirectoryName(slnPath),
                Path.GetFileNameWithoutExtension(slnPath) + ".codegraph.db");

            // ETA seed for the progress window: the previous run's persisted duration
            // (index_duration_ms metadata). Best-effort — a missing/locked db just means
            // the window shows no estimate until live throughput takes over.
            long lastRunMs = 0;
            try
            {
                if (File.Exists(dbPath))
                {
                    // using is load-bearing: a throw from GetMetadata would otherwise leak a
                    // connection to the very file the run is about to clear — and, on cancel,
                    // try to delete (review finding).
                    using (var seedDb = new ClarionCodeGraph.Graph.CodeGraphDatabase())
                    {
                        seedDb.Open(dbPath);
                        long.TryParse(seedDb.GetMetadata("index_duration_ms"), out lastRunMs);
                    }
                }
            }
            catch { lastRunMs = 0; }

            // Always-on per-run transcript (ticket 0d788f8b) — survives an IDE crash or a
            // closed window; the progress form's Open Log button points here.
            var runLog = new ClarionAssistant.Services.IndexRunLog(Path.GetFileNameWithoutExtension(slnPath));
            // Which Clarion version (and which source chose it) this run's .red and libraries come from.
            if (_versionSelection != null) runLog.WriteLine(_versionSelection.Describe());

            // Cooperative cancel: the form's Cancel sets the flag; the indexer polls it at
            // file boundaries. Interlocked because the poll happens on the worker thread.
            int cancelFlag = 0;

            // The progress window. A manual run (and an MCP run) builds and shows it now, as always.
            // An AUTOMATIC run never shows it except on failure (ticket 7f1c67b2), and since GH #279
            // does not even BUILD it until that failure: an up-to-date check on Work With Solution
            // constructs no window at all. Its progress events are kept meanwhile, so a window that
            // has to appear for a failure is replayed to the state the run reached before failing.
            Dialogs.IndexProgressForm progressForm = null;
            var deferredEvents = showProgressWindow ? null : new List<ClarionCodeGraph.Graph.IndexProgressEvent>();
            Func<Dialogs.IndexProgressForm> ensureProgressForm = () =>
            {
                if (progressForm != null) return progressForm;
                progressForm = new Dialogs.IndexProgressForm(
                    Path.GetFileNameWithoutExtension(slnPath), runLog.LogPath, lastRunMs);
                try
                {
                    // Full project inventory up front (cheap .sln text parse) so every app is
                    // visible as Pending before the first file parses.
                    var slnProjects = new ClarionCodeGraph.Parsing.SolutionParser().Parse(slnPath);
                    var projectNames = new List<string>();
                    foreach (var p in slnProjects) projectNames.Add(p.Name);
                    progressForm.SetProjects(projectNames);
                }
                catch { }
                progressForm.CancelClicked += () => System.Threading.Interlocked.Exchange(ref cancelFlag, 1);
                if (deferredEvents != null)
                {
                    foreach (var dev in deferredEvents)
                        try { progressForm.OnEvent(dev); } catch { }
                    deferredEvents.Clear();
                }
                return progressForm;
            };
            if (showProgressWindow) ShowIndexProgress(ensureProgressForm());

            var worker = new BackgroundWorker();
            worker.WorkerReportsProgress = true;
            bool wasCancelled = false;
            bool partialDbDeleted = false;
            bool ranIncremental = incremental;   // what actually ran (see the feature-level check in IndexSolution)
            string fallbackWarning = null;       // set only when clarion-indexer.exe was missing (in-process fallback)
            worker.DoWork += (s, e) =>
            {
                // The editor's completion holds a read-only connection to this db (SymbolIndex, 1c685f2e);
                // drop it before the child's write open, so a cancelled full run's delete below is not blocked.
                SymbolIndex.Release(dbPath);
                // 583abdec: the index runs in clarion-indexer.exe (64-bit), NOT in Clarion.exe - a 32-bit process
                // already ~1.5 GB at idle that ran out of memory on a large solution's relationship pass. Same
                // inputs, same progress channels, same cancel semantics; the IndexResult comes back as JSON.
                var indexer = new ClarionAssistant.Services.OutOfProcessIndexer();
                indexer.CancelRequested = () =>
                    System.Threading.Interlocked.CompareExchange(ref cancelFlag, 0, 0) == 1;
                indexer.OnProgress += msg =>
                {
                    runLog.WriteLine(msg);
                    ((BackgroundWorker)s).ReportProgress(0, msg);
                };
                indexer.OnProgressEvent += ev =>
                {
                    // Percent is deliberately 0 on both channels — routing happens on the
                    // UserState type below, and a fake number invites someone to read it.
                    ((BackgroundWorker)s).ReportProgress(0, ev);
                };
                // Review D6: what the run does, before its first message (child and in-process fallback alike).
                indexer.OnModeDecided += inc => ((BackgroundWorker)s).ReportProgress(0, new IndexModeNotice(inc));
                runLog.WriteLine("Indexer process: " + (indexer.ExePath ?? "(addin folder unknown)"));
                try
                {
                    var result = indexer.Run(new ClarionAssistant.Services.IndexRunRequest
                    {
                        SlnPath = slnPath,
                        DbPath = dbPath,
                        Incremental = incremental,
                        Red = activeRed,                         // the IDE's ACTIVE .red — version file + local override
                        BuildConfiguration = buildConfiguration, // GH #245: the configuration's .red sections
                        LibraryPaths = libPaths
                    });
                    fallbackWarning = indexer.FallbackWarning;
                    e.Result = result;
                }
                catch (OperationCanceledException)
                {
                    wasCancelled = true;
                }
                finally
                {
                    // ef2fd2a9: an incremental request on a database below the current feature level runs FULL
                    // (it clears the database first), so a cancel of it must be handled as a full cancel.
                    ranIncremental = indexer.EffectiveIncremental;
                }

                // A cancelled FULL index cleared the database up front, so what's on disk is
                // a partial graph that would silently masquerade as a complete one. Delete it;
                // the status line tells the dev to re-run. (Incremental keeps the file — old
                // data plus a partial update — and the status line says not to trust it yet.)
                // The delete is VERIFIED — claiming deletion that a held handle prevented
                // would be the exact silent lie this window exists to remove.
                if (wasCancelled && !ranIncremental)
                {
                    SymbolIndex.Release(dbPath);   // a completion may have reopened it mid-run
                    try { File.Delete(dbPath); } catch { }
                    partialDbDeleted = !File.Exists(dbPath);
                    // A child KILLED after the cancel grace (583abdec) never closed the database, so its WAL and
                    // shared-memory files are still there. Without the database they describe nothing - and a WAL
                    // left beside the next run's new file of the same name is what SQLite warns corrupts it.
                    if (partialDbDeleted)
                    {
                        try { File.Delete(dbPath + "-wal"); } catch { }
                        try { File.Delete(dbPath + "-shm"); } catch { }
                    }
                }
            };
            worker.ProgressChanged += (s, e) =>
            {
                // Review D6: the first moment a run is known to be real work. An incremental request the indexer
                // runs FULL (the first Work With Solution after an update that raised the feature level) is a
                // rebuild of minutes - say so at once, not at Pass 2, and say "Rebuilding index...".
                var mode = e.UserState as IndexModeNotice;
                if (mode != null)
                {
                    effectiveIncremental = mode.Incremental;
                    if (incremental && !mode.Incremental) showRealWork();
                    return;
                }
                var ev = e.UserState as ClarionCodeGraph.Graph.IndexProgressEvent;
                if (ev != null)
                {
                    // GH #279: the indexer sends no structured event before it starts parsing, and an
                    // up-to-date incremental run returns before that. So the first one means real work
                    // (changed projects, or an upgrade to full) - a backstop for the signals above.
                    if (quietCheck && !realWorkSeen) showRealWork();
                    // The window is closable once a cancel is in flight — late posts from the
                    // still-unwinding worker must not touch a disposed form.
                    if (progressForm == null)
                    {
                        // Kept coalesced: the window's state is the last event per phase and project, so
                        // an event replaces the previous one of the same phase and project. That holds the
                        // buffer to about one entry per project, not one per file, inside a 32-bit IDE.
                        if (deferredEvents != null)
                        {
                            int last = deferredEvents.Count - 1;
                            if (last >= 0
                                && string.Equals(deferredEvents[last].Phase, ev.Phase, StringComparison.Ordinal)
                                && string.Equals(deferredEvents[last].ProjectName, ev.ProjectName, StringComparison.OrdinalIgnoreCase))
                                deferredEvents[last] = ev;
                            else
                                deferredEvents.Add(ev);
                        }
                    }
                    else if (!progressForm.IsDisposed)
                        progressForm.OnEvent(ev);
                    if (externalProgress != null)
                        try { externalProgress(ev); } catch { }
                    return;
                }
                string msg = e.UserState as string;
                if (msg != null)
                {
                    // Review D6: "N of M projects have changes" with N > 0 comes before any parsing.
                    if (quietCheck && !realWorkSeen && Services.IndexHeaderText.MessageSignalsWork(msg)) showRealWork();
                    _header.AppendIndexLog(msg);
                }
            };
            worker.RunWorkerCompleted += (s, e) =>
            {
                // The external observer (MCP streaming) is signalled from the finally so a
                // throw anywhere in the UI-side handling (form, header, status refresh) can
                // never strand the MCP worker waiting on a completion that already happened.
                // Each branch assigns its summary BEFORE touching UI for the same reason.
                string externalSummary = null;
                try
                {
                    _header.SetIndexButtonsEnabled(true);
                    // An automatic run has no window until it needs one (GH #279): null here is normal.
                    bool formAlive = progressForm != null && !progressForm.IsDisposed;

                    if (e.Error != null || wasCancelled)
                        _indexOutcome.Clear();   // GH #279: a failed or cancelled run must not keep "Up to date"

                    if (e.Error != null)
                    {
                        // 583abdec review L3: an MCP caller (index_solution) gets the short form naming the run log;
                        // the log and the progress window get the whole message.
                        externalSummary = ClarionAssistant.Services.OutOfProcessIndexer.McpFailureReply(e.Error, runLog.LogPath);
                        runLog.WriteLine("FAILED: " + e.Error.Message);
                        runLog.Dispose();
                        // An automatic run stayed hidden while it was working; a FAILED one
                        // must not (ticket 7f1c67b2). Removing the window removed the only
                        // place errors were shown, and a background index that quietly stops
                        // updating is worse than the popup this change exists to suppress —
                        // every later query would answer from a stale graph, silently.
                        // Since GH #279 an automatic run builds its window only here, replayed
                        // to where the run got before it failed.
                        if (!showProgressWindow && progressForm == null)
                        {
                            try { ensureProgressForm(); } catch { }
                            formAlive = progressForm != null && !progressForm.IsDisposed;
                        }
                        if (formAlive)
                        {
                            progressForm.RunFailed(e.Error.Message);
                            if (!showProgressWindow && !progressForm.Visible)
                            {
                                ShowIndexProgress(progressForm);
                            }
                        }
                        // The child's failure message carries the end of its stderr on later lines (583abdec):
                        // the window and the log show all of it, the one-line header only the first.
                        string headline = e.Error.Message ?? "";
                        int nl = headline.IndexOfAny(new[] { '\r', '\n' });
                        // Review D7a: the error IS the header's line until the next run (UpdateIndexStatus used to
                        // paint over it at once), and it is this run's solution's line, not whichever is shown now.
                        _indexOutcome.Record(slnPath, "Error: " + (nl >= 0 ? headline.Substring(0, nl) : headline), "error",
                            Services.IndexOutcomeMemo.StampOf(dbPath));
                        UpdateIndexStatus();
                        return;
                    }

                    if (wasCancelled)
                    {
                        string disposition = ranIncremental
                            ? "The database keeps its previous contents plus a partial update — re-run the index before trusting queries."
                            : (partialDbDeleted
                                ? "The partial database was deleted — run the index again to rebuild it."
                                : "The PARTIAL database could NOT be deleted (file still in use) — do not trust queries; delete " + dbPath + " manually or re-run the index.");
                        externalSummary = "Index CANCELLED (from the IDE progress window). " + disposition;
                        runLog.WriteLine("CANCELLED. " + disposition);
                        runLog.Dispose();
                        if (formAlive) progressForm.RunCancelled(disposition);
                        _indexOutcome.Record(slnPath, "Index cancelled", "error", Services.IndexOutcomeMemo.StampOf(dbPath));
                        UpdateIndexStatus();
                        return;
                    }

                    var result = e.Result as ClarionCodeGraph.Graph.IndexResult;
                    externalSummary = result != null
                        ? result.Headline + "\n" + string.Format(
                            "  Solution: {0}\n" +
                            "  Projects: {1}\n" +
                            "  Files: {2}\n" +
                            "  Symbols: {3}\n" +
                            "  Relationships: {4}\n" +
                            "  Duration: {5}ms\n" +
                            "  Database: {6}\n" +
                            "  Mode: {7}\n" +
                            "  Log: {8}",
                            Path.GetFileName(slnPath), result.ProjectCount, result.FileCount,
                            result.SymbolCount, result.RelationshipCount, result.DurationMs, dbPath,
                            result.ModeText,
                            runLog.LogPath ?? "(no log written — another index run may hold the log file)")
                            + "\n" + result.CoverageText()
                            + (fallbackWarning != null ? "\n  " + fallbackWarning : "")
                        : "Error: index returned no result.";
                    runLog.Dispose();
                    if (formAlive)
                    {
                        if (result != null)
                            progressForm.RunCompleted(result, result.Incremental);
                        else
                            // A run that neither erred nor cancelled but returned nothing must not
                            // leave the window ticking forever in its running state.
                            progressForm.RunFailed("Index returned no result.");
                    }
                    // GH #279: the header says what the run DID, and keeps saying it for this solution,
                    // so an up-to-date check reads differently from an update or an upgrade to full.
                    string outcome = IndexOutcomeText(result, DateTime.Now);
                    if (outcome != null)
                        _indexOutcome.Record(slnPath, outcome, "", Services.IndexOutcomeMemo.StampOf(dbPath));
                    else
                        _indexOutcome.Clear();
                    UpdateIndexStatus();
                }
                finally
                {
                    _indexRunInProgress = false;
                    _indexRunSlnPath = null;
                    ClarionAssistant.Services.IndexRunGate.Exit(dbPath);
                    // Review D7e: the automatic check another solution asked for while this run was in flight -
                    // run it now if that solution is still the one shown. Posted, so it starts after this handler.
                    if (_indexFollowUp.Take(_currentSlnPath) != null)
                    {
                        try { BeginInvoke(new Action(() => RunIndexAutomatic(File.Exists(CurrentDbPath ?? "")))); }
                        catch { }
                    }
                    // Idempotent — the branches dispose on their normal paths; this catches
                    // a UI throw that would otherwise leak the per-solution log handle for
                    // the process lifetime (pipeline debugger, run 2).
                    runLog.Dispose();
                    // A window that was never shown has nobody to close it, so an automatic
                    // run would leak one hidden form per index for the IDE's lifetime
                    // (ticket 7f1c67b2). Deliberately checks Visible rather than the flag:
                    // the failure branch above SHOWS the window on purpose, and that one is
                    // the developer's to close.
                    if (!showProgressWindow && progressForm != null && !progressForm.IsDisposed && !progressForm.Visible)
                    {
                        try { progressForm.Dispose(); } catch { }
                    }
                    if (externalCompleted != null)
                        try
                        {
                            externalCompleted(externalSummary
                                ?? "Index finished but the IDE could not build a summary (error in completion handling).");
                        }
                        catch { }
                }
            };
            // Cross-entry-point gate: index_codegraph (MCP worker thread) writes the same
            // database and can't see _indexRunInProgress. Claimed at the last no-throw
            // point before the worker starts, so a setup exception can't leak the claim.
            //
            // It now guards across PROCESSES too, so the holder is no longer necessarily
            // index_codegraph in this IDE — the standalone MCP server can be indexing the same
            // database (ticket d051fbd1). The message names whoever actually holds it rather than
            // asserting a cause, which would send the developer looking in the wrong place.
            string indexHolder;
            if (!ClarionAssistant.Services.IndexRunGate.TryEnter(dbPath, out indexHolder))
            {
                string held = "Error: an index run is already in progress for this solution's database "
                    + "— held by " + indexHolder + ". Wait for it to finish before starting another.";
                runLog.WriteLine("REFUSED: " + indexHolder + " holds " + dbPath);
                runLog.Dispose();
                _header.SetIndexButtonsEnabled(true);
                if (progressForm != null && !progressForm.IsDisposed)
                    progressForm.RunFailed("An index of this solution's database is already in progress.");
                if (externalCompleted != null)
                    try { externalCompleted(held); } catch { }
                else if (showProgressWindow)
                    MessageBox.Show("An index of this solution's database is already in progress.",
                        "Index", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                // Automatic run refused because another already holds this database: stay quiet.
                // This is the dialog 7f1c67b2 was reported for. A refusal is not a failure — the
                // indexing the developer needs is already underway. Dispose the window nobody
                // ever saw, or an automatic run leaks a hidden form on every refusal.
                // (Since GH #279 an automatic run has not built one yet, so there is normally none.)
                if (!showProgressWindow && progressForm != null && !progressForm.IsDisposed && !progressForm.Visible)
                    try { progressForm.Dispose(); } catch { }
                // A run that never ran must not leave "Checking for changes..." or a spinner in the header -
                // a refused manual or MCP run no more than a quiet check (review D7c).
                UpdateIndexStatus();
                return;
            }
            _indexRunInProgress = true;
            _indexRunSlnPath = slnPath;
            try
            {
                worker.RunWorkerAsync();
            }
            catch
            {
                _indexRunInProgress = false;
                _indexRunSlnPath = null;
                ClarionAssistant.Services.IndexRunGate.Exit(dbPath);
                UpdateIndexStatus();
                throw;
            }

            // Synthetic start event for external observers (pipeline debugger, run 2): the
            // indexer's first structured event only fires at pass 2, and everything before
            // it (.sln parse, project resolve, pass 1, library scan) reports on the string
            // channel only — long enough on a large solution to false-trip the MCP 30s
            // start deadline. This tells the streaming caller "started" immediately, so
            // that deadline measures UI-thread start latency and nothing else.
            if (externalProgress != null)
                try
                {
                    externalProgress(new ClarionCodeGraph.Graph.IndexProgressEvent
                    {
                        Phase = ClarionCodeGraph.Graph.IndexProgressEvent.PhaseParsing,
                        FilesDone = 0,
                        FilesTotal = 0,
                        Message = "Index run started (solution parse / project resolution)"
                    });
                }
                catch { }
        }

        private System.Windows.Forms.TextBox _logTextBox;

        private void ShowIndexLog()
        {
            if (_logForm != null && !_logForm.IsDisposed)
            {
                RefreshLogContent();
                _logForm.BringToFront();
                return;
            }

            string slnName = !string.IsNullOrEmpty(_currentSlnPath)
                ? Path.GetFileNameWithoutExtension(_currentSlnPath)
                : "No solution";

            var headerLabel = new Label
            {
                Text = "CodeGraph log for: " + slnName,
                Dock = DockStyle.Top,
                Height = 24,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(6, 0, 0, 0),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold)
            };

            _logTextBox = new System.Windows.Forms.TextBox
            {
                Multiline = true,
                ReadOnly = true,
                Dock = DockStyle.Fill,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Cascadia Code", 9f)
            };

            if (_isDarkTheme)
            {
                headerLabel.BackColor = Color.FromArgb(40, 40, 58);
                headerLabel.ForeColor = Color.FromArgb(137, 180, 250);
                _logTextBox.BackColor = Color.FromArgb(30, 30, 46);
                _logTextBox.ForeColor = Color.FromArgb(166, 173, 200);
            }

            _logForm = new Form
            {
                Text = "CodeGraph Activity Log",
                Width = 600,
                Height = 350,
                StartPosition = FormStartPosition.Manual,
                ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.SizableToolWindow
            };
            _logForm.Controls.Add(_logTextBox);
            _logForm.Controls.Add(headerLabel);

            // Center on this control's screen position
            var screenBounds = RectangleToScreen(ClientRectangle);
            _logForm.Location = new Point(
                screenBounds.Left + (screenBounds.Width - _logForm.Width) / 2,
                screenBounds.Top + (screenBounds.Height - _logForm.Height) / 2);

            _logForm.FormClosed += (s, ev) =>
            {
                _logTextBox = null;
                _logForm = null;
            };

            _header.LogLineAppended += OnLogLineAppended;

            RefreshLogContent();
            _logForm.Show(FindForm());
        }

        private void RefreshLogContent()
        {
            if (_logTextBox == null || _logTextBox.IsDisposed) return;
            var lines = _header.GetLogLines();
            _logTextBox.Text = lines.Length > 0 ? string.Join(Environment.NewLine, lines) : "(No log entries)";
            _logTextBox.SelectionStart = _logTextBox.TextLength;
            _logTextBox.ScrollToCaret();
        }

        private void OnLogLineAppended(object sender, string line)
        {
            if (_logTextBox == null || _logTextBox.IsDisposed) return;
            if (_logTextBox.InvokeRequired)
            {
                _logTextBox.BeginInvoke((Action<object, string>)OnLogLineAppended, sender, line);
                return;
            }
            if (_logTextBox.TextLength > 0)
                _logTextBox.AppendText(Environment.NewLine);
            _logTextBox.AppendText(line);
        }

        #endregion

        #region Settings

        private void OnThemeChanged(string theme)
        {
            _isDarkTheme = theme != "light";
            _settings.Set("Theme", _isDarkTheme ? "dark" : "light");
            ApplyThemeColors();
            _header.SetTheme(_isDarkTheme);
            _homeView.SetTheme(_isDarkTheme);
            if (SchemaViewAlive) _schemaView.SetTheme(_isDarkTheme);
            foreach (var tab in _tabManager.Tabs)
            {
                if (tab.Renderer != null) tab.Renderer.SetTheme(_isDarkTheme);
                if (tab.ContentControl is CreateClassWebView ccv) ccv.SetTheme(_isDarkTheme);
                if (tab.ContentControl is Terminal.ProjectsWebView pv) pv.SetTheme(_isDarkTheme);
            }
            Terminal.DiffViewContent.ApplyThemeToAll(_isDarkTheme);
            Terminal.MonacoDiffViewContent.ApplyThemeToAll(_isDarkTheme);
            Terminal.SearchResultsViewContent.ApplyThemeToAll(_isDarkTheme);
            _diffService?.SetTheme(_isDarkTheme);
        }

        private void ApplyThemeColors()
        {
            BackColor = _isDarkTheme ? Color.FromArgb(12, 12, 12) : Color.White;
            if (_tabStrip != null) _tabManager?.ApplyTheme(_isDarkTheme);
            if (_contentArea != null) _contentArea.BackColor = _isDarkTheme ? Color.FromArgb(12, 12, 12) : Color.White;

            // LSP status bar + diagnostics window show diagnostics for the CODE editor, so they
            // follow the ACTIVE editor's own theme rather than this chat pane's own _isDarkTheme —
            // the two are independent settings and can differ. See ResolveEditorThemeDark for why
            // this asks the active surface instead of reading CaEditorSettings.MonacoThemeDark.
            bool monacoDark = ResolveEditorThemeDark();
            _lastMonacoThemeDark = monacoDark;
            if (_lspStatusBar != null) _lspStatusBar.ApplyTheme(monacoDark);
            if (_diagForm != null) _diagForm.ApplyTheme(monacoDark);
        }

        private float GetFontSize()
        {
            string val = _settings.Get("Claude.FontSize");
            float size;
            if (!string.IsNullOrEmpty(val) && float.TryParse(val, out size))
                return Math.Max(6f, Math.Min(32f, size));
            return 14f;
        }

        private string GetFontFamily()
        {
            string val = _settings.Get("Claude.FontFamily");
            return string.IsNullOrEmpty(val) ? "Cascadia Mono" : val;
        }

        private string GetWorkingDirectory() => GetWorkingDirectoryFor("Claude");

        private string GetWorkingDirectoryFor(string backend)
        {
            // Per-backend override wins; fall back to Claude's value (the original
            // single-backend setting) so legacy installs don't break; last-resort is
            // the user's profile folder. Backend-keyed lookup so any new backend
            // (Codex, future ones) is picked up automatically without editing this.
            string primaryKey = (backend ?? "Claude") + ".WorkingDirectory";
            string dir = _settings.Get(primaryKey);
            if (string.IsNullOrEmpty(dir) && backend != "Claude")
                dir = _settings.Get("Claude.WorkingDirectory");
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                return dir;
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        private void OnSettings(object sender, EventArgs e)
        {
            var parent = FindForm();
            var dlg = new ClaudeChatSettingsDialog(_settings, _mcpServer, _isDarkTheme);

            dlg.SettingsSaved += (d) =>
            {
                foreach (var tab in _tabManager.Tabs)
                {
                    if (tab.Renderer != null)
                    {
                        tab.Renderer.SetFontSize(d.FontSize);
                        tab.Renderer.SetFontFamily(d.FontFamily);
                    }
                }
                if (d.ThemeChanged)
                    OnThemeChanged(d.IsDarkTheme ? "dark" : "light");
            };

            dlg.FormClosed += (s2, e2) =>
            {
                if (parent != null) parent.Enabled = true;
                SendGitHubAccountsToProjectViews(); // Refresh the project modals' account list after settings changes
                SendDefaultProjectFolderToProjectViews(); // COM.ProjectsFolder may have changed
                dlg.Dispose();
            };

            // Show non-modal with parent disabled — WebView2 cannot init inside ShowDialog()
            if (parent != null) parent.Enabled = false;
            dlg.Show(parent);
        }

        private void OnCheatSheet()
        {
            var parent = FindForm();
            var dlg = new Dialogs.CheatSheetDialog(_isDarkTheme);

            dlg.FormClosed += (s, e2) =>
            {
                if (parent != null) parent.Enabled = true;
                dlg.Dispose();
            };

            if (parent != null) parent.Enabled = false;
            dlg.Show(parent);
        }

        private void OnDocs()
        {
            string basePath = Path.GetDirectoryName(GetType().Assembly.Location);
            string docsPath = Path.Combine(basePath, "docs", "ClarionAssistant-Guide.html");
            if (File.Exists(docsPath))
            {
                System.Diagnostics.Process.Start(docsPath);
            }
            else
            {
                // The installer ships the guide with every Clarion add-in since 6.5.0; a file missing here
                // means an older install, or a copy made by hand.
                MessageBox.Show("The Clarion Assistant user guide is not installed in this Clarion:\n" + docsPath +
                    "\n\nRun the Clarion Assistant installer again to add it.",
                    "Documentation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnCreateCom(object sender, EventArgs e)
        {
            string comFolder = _settings.Get("COM.ProjectsFolder");
            if (string.IsNullOrEmpty(comFolder) || !Directory.Exists(comFolder))
            {
                MessageBox.Show(
                    "Please configure the COM Projects Folder in Settings first.",
                    "Create COM Control",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                OnSettings(sender, e);
                // Re-read after settings dialog
                comFolder = _settings.Get("COM.ProjectsFolder");
                if (string.IsNullOrEmpty(comFolder) || !Directory.Exists(comFolder))
                    return;
            }

            var active = _tabManager.ActiveTab;
            if (active == null || active.IsHome || active.Terminal == null || !active.Terminal.IsRunning)
            {
                MessageBox.Show("Claude is not running. Please open a terminal first.",
                    "Create COM Control", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string safeFolder = comFolder.Replace("'", "''");
            string command = "/ClarionCOM Create a new COM control in '" + safeFolder + "'\r";
            active.Terminal.Write(Encoding.UTF8.GetBytes(command));
        }

        private void OnEvaluateCode(object sender, EventArgs e)
        {
            var active = _tabManager.ActiveTab;
            if (active != null && !active.IsHome && active.Terminal != null && active.Terminal.IsRunning)
            {
                // Terminal already running — send command directly
                active.Terminal.Write(Encoding.UTF8.GetBytes("/evaluate-code\r"));
                return;
            }

            // No terminal — open one with /evaluate-code as startup command
            var renderer = new WebViewTerminalRenderer { Dock = DockStyle.Fill };
            var tab = _tabManager.CreateTerminalTab("Evaluate Code", renderer);
            tab.StartupCommand = "/evaluate-code";
            renderer.DataReceived += data => OnTabRendererDataReceived(tab, data);
            renderer.TerminalResized += (s, ev) => OnTabRendererResized(tab, ev);
            renderer.Initialized += (s, ev) => OnTabRendererInitialized(tab);
            _tabManager.ActivateTab(tab.Id);
        }

        #endregion

        #region Create Class

        private void OnCreateClass()
        {
            var view = new CreateClassWebView { Dock = DockStyle.Fill };
            view.SetTheme(_isDarkTheme);
            var tab = _tabManager.CreateContentTab("Create Class", view);

            view.ActionReceived += (s, e) => OnCreateClassAction(tab, view, e);
            view.Initialized += (s, ev) => SendClassModelsToView(view);

            _tabManager.ActivateTab(tab.Id);
        }

        private void SendClassModelsToView(CreateClassWebView view)
        {
            try
            {
                string folder = GetClassModelsFolder();
                var sb = new StringBuilder("[");
                bool first = true;
                foreach (var incPath in Directory.GetFiles(folder, "*.inc"))
                {
                    string baseName = Path.GetFileNameWithoutExtension(incPath);
                    string clwPath = Path.Combine(folder, baseName + ".clw");
                    if (!File.Exists(clwPath)) continue;
                    if (!first) sb.Append(",");
                    sb.Append("{\"name\":\"").Append(JsonEscape(baseName))
                      .Append("\",\"incFile\":\"").Append(JsonEscape(baseName + ".inc"))
                      .Append("\",\"clwFile\":\"").Append(JsonEscape(baseName + ".clw")).Append("\"}");
                    first = false;
                }
                sb.Append("]");

                string outputFolder = _settings.Get("Class.OutputFolder") ?? "";
                view.SetModels(sb.ToString(), outputFolder);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] SendClassModels error: " + ex.Message);
            }
        }

        private void OnCreateClassAction(TerminalTab tab, CreateClassWebView view, CreateClassActionEventArgs e)
        {
            switch (e.Action)
            {
                case "createClassReady":
                    SendClassModelsToView(view);
                    break;

                case "previewModel":
                    HandlePreviewModel(view, e.Data);
                    break;

                case "createClass":
                    HandleCreateClass(tab, view, e.Data);
                    break;

                case "browseOutputFolder":
                    using (var dlg = new FolderBrowserDialog())
                    {
                        dlg.Description = "Select Class Output Folder";
                        string cur = _settings.Get("Class.OutputFolder");
                        if (!string.IsNullOrEmpty(cur) && Directory.Exists(cur))
                            dlg.SelectedPath = cur;
                        if (dlg.ShowDialog() == DialogResult.OK)
                        {
                            _settings.Set("Class.OutputFolder", dlg.SelectedPath);
                            view.SendBrowseResult(dlg.SelectedPath);
                        }
                    }
                    break;

                case "cancel":
                    _tabManager.CloseTab(tab.Id);
                    break;
            }
        }

        private void HandlePreviewModel(CreateClassWebView view, string modelName)
        {
            try
            {
                string folder = GetClassModelsFolder();
                string incPath = Path.Combine(folder, modelName + ".inc");
                string clwPath = Path.Combine(folder, modelName + ".clw");

                string incContent = File.Exists(incPath) ? Services.EncodingHelper.ReadAllText(incPath, out _) : "";
                string clwContent = File.Exists(clwPath) ? Services.EncodingHelper.ReadAllText(clwPath, out _) : "";

                view.SendPreviewResult(incContent, clwContent);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] PreviewModel error: " + ex.Message);
                view.SendPreviewResult("Error reading file: " + ex.Message, "");
            }
        }

        private void HandleCreateClass(TerminalTab createTab, CreateClassWebView view, string dataJson)
        {
            try
            {
                // Parse JSON data
                string modelName = ExtractJsonVal(dataJson, "modelName");
                string newClassName = ExtractJsonVal(dataJson, "newClassName");
                string outputFolder = ExtractJsonVal(dataJson, "outputFolder");

                if (string.IsNullOrEmpty(modelName) || string.IsNullOrEmpty(newClassName) || string.IsNullOrEmpty(outputFolder))
                {
                    view.SendCreateResult(false, "Missing required fields.", newClassName);
                    return;
                }

                // Ensure output folder exists
                if (!Directory.Exists(outputFolder))
                    Directory.CreateDirectory(outputFolder);

                string modelsDir = GetClassModelsFolder();
                string srcInc = Path.Combine(modelsDir, modelName + ".inc");
                string srcClw = Path.Combine(modelsDir, modelName + ".clw");
                string dstInc = Path.Combine(outputFolder, newClassName + ".inc");
                string dstClw = Path.Combine(outputFolder, newClassName + ".clw");

                // Check if files already exist
                if (File.Exists(dstInc) || File.Exists(dstClw))
                {
                    view.SendCreateResult(false,
                        "File already exists: " + (File.Exists(dstInc) ? dstInc : dstClw), newClassName);
                    return;
                }

                // Read model files, replace class name, write new files
                // Encoding-aware: this is a read-modify-WRITE of Clarion source, so a mis-decoded
                // high-bit character isn't just displayed wrong — it is written back as U+FFFD.
                string incContent = Services.EncodingHelper.ReadAllText(srcInc, out _);
                incContent = incContent.Replace(modelName, newClassName);

                string clwContent = Services.EncodingHelper.ReadAllText(srcClw, out _);
                clwContent = clwContent.Replace(modelName, newClassName);
                // Also replace INCLUDE reference to .INC file
                clwContent = clwContent.Replace(
                    "INCLUDE('" + newClassName + ".INC')",
                    "INCLUDE('" + newClassName + ".INC')");

                // Each new file takes its MODEL's encoding (GH #203). File.WriteAllText wrote UTF-8,
                // so an accented comment in a cp1252 model came out as a UTF-8 class.
                Services.ClarionSourceText.WriteFile(dstInc, incContent, Services.ClarionSourceText.ResolveEncoding(srcInc));
                Services.ClarionSourceText.WriteFile(dstClw, clwContent, Services.ClarionSourceText.ResolveEncoding(srcClw));

                // Save output folder as default for next time
                _settings.Set("Class.OutputFolder", outputFolder);

                // Open both files in the IDE editor
                try
                {
                    _editorService.NavigateToFileAndLine(dstInc, 1);
                    _editorService.NavigateToFileAndLine(dstClw, 1);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[AssistantChatControl] OpenFile error: " + ex.Message);
                }

                // Send success result to the Create Class page
                view.SendCreateResult(true, "Class created successfully!", newClassName);

                // Open a terminal tab for working with the new class
                var renderer = new WebViewTerminalRenderer { Dock = DockStyle.Fill };
                var termTab = _tabManager.CreateTerminalTab(newClassName, renderer);
                termTab.WorkingDirectory = outputFolder;
                termTab.StartupCommand = "I just created a new Clarion class " + newClassName
                    + " (.inc and .clw are open in the editor). Help me develop it.";
                renderer.DataReceived += data => OnTabRendererDataReceived(termTab, data);
                renderer.TerminalResized += (s, ev) => OnTabRendererResized(termTab, ev);
                renderer.Initialized += (s, ev) => OnTabRendererInitialized(termTab);
                _tabManager.ActivateTab(termTab.Id);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] CreateClass error: " + ex.Message);
                view.SendCreateResult(false, "Error: " + ex.Message, "");
            }
        }

        private static string GetClassModelsFolder()
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ClarionAssistant", "ClassModels");
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
                try
                {
                    string assemblyDir = Path.GetDirectoryName(
                        System.Reflection.Assembly.GetExecutingAssembly().Location);
                    string bundled = Path.Combine(assemblyDir, "Terminal", "ClassModels");
                    if (Directory.Exists(bundled))
                    {
                        foreach (var f in Directory.GetFiles(bundled))
                            File.Copy(f, Path.Combine(folder, Path.GetFileName(f)), false);
                    }
                }
                catch { }
            }
            return folder;
        }

        /// <summary>Simple JSON string escape for building messages.</summary>
        private static string JsonEscape(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                    .Replace("\n", "\\n").Replace("\r", "\\r")
                    .Replace("\t", "\\t");
        }

        /// <summary>Extract a string value from a simple JSON object.</summary>
        private static string ExtractJsonVal(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            string search = "\"" + key + "\":";
            int idx = json.IndexOf(search, StringComparison.Ordinal);
            if (idx < 0) return null;
            idx += search.Length;
            while (idx < json.Length && json[idx] == ' ') idx++;
            if (idx >= json.Length || json[idx] != '"') return null;
            idx++;
            var sb = new StringBuilder();
            while (idx < json.Length)
            {
                char c = json[idx];
                if (c == '\\' && idx + 1 < json.Length) { sb.Append(json[idx + 1]); idx += 2; continue; }
                if (c == '"') break;
                sb.Append(c);
                idx++;
            }
            return sb.ToString();
        }

        #endregion

        #region MCP Server (auto-start)

        private void StartMcpServer()
        {
            _mcpServer = new McpServer(this, _settings);

            // The registry no longer names AppTreeService (ticket d051fbd1) - it is IDE-coupled, and
            // the registry is shared with the standalone MCP server. The addin supplies it here; a
            // standalone host leaves the factory null and does not register the app-tree tools.
            // Must be set BEFORE the constructor runs, which is where the registry reads it.
            McpToolRegistry.AppTreeFactory = () => new AppTreeService();
            McpToolRegistry.IdeProbeFactory = () => new Services.IdeProbeService();
            McpToolRegistry.DiagnosticLog = msg => MonacoSpikeLog.Write(msg);
            // 73bd1f03: the facts EmbedOverlayGuard needs to keep the embed/editor tools from writing the
            // native embed document hidden behind the CA Embeditor. IDE-coupled, so supplied here.
            McpToolRegistry.CaEmbeditorLiveProbe = () => ModernEmbeditorViewContent.HasLiveOverlay;
            McpToolRegistry.ActiveEditorCoveredProbe = () => ModernEmbeditorViewContent.ActiveEditorIsCoveredByOverlay();

            // LspService no longer calls EditorService.GetOpenSolutionPath() directly (that static
            // was the one thing keeping an otherwise IDE-free file out of the standalone build).
            // The addin supplies the same answer it always gave.
            Services.LspService.SolutionPathProvider = () => Services.EditorService.GetOpenSolutionPath();

            // Serve only the IDE-driving tools WHEN the standalone server is installed to serve the
            // rest (ticket d051fbd1). The two then partition the 115 rather than both offering the
            // editor-agnostic 59 under different prefixes.
            //
            // CONDITIONAL ON THE EXE BEING PRESENT, and that is the important part. An upgrade that
            // has not yet placed clarion-mcp-server.exe - a partial deploy, a dev tree built
            // without it, a user who declined a component - would otherwise leave this pane with
            // 56 tools and nothing to say where the other 59 went. Falling back to serving
            // everything means nobody can end up worse off than before the split.
            string mcpServerExe = Services.McpServer.GetStandaloneServerPath();
            bool agnosticServedExternally = !string.IsNullOrEmpty(mcpServerExe);
            MonacoSpikeLog.Write(agnosticServedExternally
                ? "[MCP] standalone server found at " + mcpServerExe + " - this pane serves IDE tools only"
                : "[MCP] no standalone server installed - this pane serves the full tool set");

            _toolRegistry = new McpToolRegistry(_editorService, _parser, agnosticServedExternally);

            // Workspace context and UI dispatcher. This control implements both, so it passes itself
            // twice - the split matters on the other side of the seam, where a standalone host
            // resolves the workspace from CLI args and has no UI thread at all.
            _toolRegistry.SetWorkspace(this, this);

            // Set up diff viewer service
            _diffService = new DiffService();
            _toolRegistry.SetDiffService(_diffService);

            // Set up standalone knowledge/memory service
            try
            {
                _knowledgeService = new Services.KnowledgeService();
                _toolRegistry.SetKnowledgeService(_knowledgeService);
            }
            catch { /* non-fatal: knowledge tools won't be available */ }

            // Set up instance coordination for multi-IDE awareness
            try
            {
                _instanceCoord = new Services.InstanceCoordinationService();
                _toolRegistry.SetInstanceCoordination(_instanceCoord);
                // Say WHAT this instance is. Since d051fbd1 a headless clarion-mcp-server
                // registers in the same table and labels itself, so leaving the IDE side blank
                // would make "no label" mean either "an IDE" or "a build too old to say" — and a
                // reader cannot tell those apart. Set before Start(), which writes the row.
                _instanceCoord.WorkingOn = "Clarion IDE";
                _instanceCoord.Start();
            }
            catch { /* non-fatal: coordination tools won't be available */ }

            _mcpServer.SetToolRegistry(_toolRegistry);

            _mcpServer.OnStatusChanged += (running, port) =>
            {
                UpdateStatus(running ? "MCP: port " + _mcpServer.PortsLabel : "MCP stopped");
            };

            _mcpServer.OnError += error =>
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] MCP error: " + error);
            };

            // Configure MultiTerminal integration
            bool mtEnabled = (_settings.Get("MultiTerminal.Enabled") ?? "").Equals("true", StringComparison.OrdinalIgnoreCase)
                          || (_settings.Get("MultiTerminal.Enabled") == null && Dialogs.ClaudeChatSettingsDialog.IsMultiTerminalAvailable());
            _mcpServer.IncludeMultiTerminal = mtEnabled;
            _mcpServer.MultiTerminalMcpPath = Dialogs.ClaudeChatSettingsDialog.GetMultiTerminalMcpPath();

            // Register with the ordered shutdown hook so it can stop the MCP server (and wire the
            // ApplicationExit backstop) independent of this pad's Dispose ordering — part of the addin
            // shutdown hardening that lets Clarion close cleanly.
            Services.ShutdownService.RegisterMcpServer(_mcpServer);

            if (_mcpServer.Start())
            {
                _mcpConfigPath = _mcpServer.WriteMcpConfigFile();
                string status = "MCP: port " + _mcpServer.PortsLabel + " | " + _toolRegistry.GetToolCount() + " tools";
                if (mtEnabled) status += " | MT";
                UpdateStatus(status);
            }
            else
            {
                UpdateStatus("MCP failed to start");
            }

            // Periodic UI-thread timer: solution-change poll (which also publishes the IDE's open
            // solution for the standalone server, 77aceec5) ALWAYS; instance state only when
            // coordination came up. It used to be created only with coordination, so a failed
            // instances.db also silently stopped the solution poll.
            _instanceStateTimer = new System.Windows.Forms.Timer { Interval = 10000 };
            _instanceStateTimer.Tick += (s, ev) =>
            {
                PollForSolutionChange();
                if (_instanceCoord != null) UpdateInstanceState();
            };
            _instanceStateTimer.Start();

            // Poll for Claude Code status line data (model, context, rate limits, git)
            _statusLineTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            _statusLineTimer.Tick += (s, ev) =>
            {
                PollStatusLine();
                // Always-on heartbeat for the version-keyed, solution-INDEPENDENT ClarionGraph build. This
                // timer starts unconditionally (as, since 77aceec5, does _instanceStateTimer), so the library DB still builds in embeditor / no-solution / coordination-
                // failed sessions. Self-guarded: a cheap no-op once ensured / building / in failure-cooldown.
                Services.ClarionGraphService.EnsureBuiltInBackground();
            };
            _statusLineTimer.Start();

            // Poll LSP diagnostics for the header pill (2s interval, cache-only reads).
            // The native Clarion embeditor uses its OWN built-in completion/tooltips — we no
            // longer inject LSP completion, hover, or diagnostic squiggles into it. The LSP
            // still backs the chat MCP tools and the (separate) CA/Modern Embeditor.
            _lspUiTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            _lspUiTimer.Tick += (s, ev) => PollLspUi();
            _lspUiTimer.Start();

            // Self-heal hook: if the CA/Modern Embeditor finds no active LSP, it kicks off a
            // background start so the next invocation is fully populated.
            Services.EmbeditorCompletionService.LspStarter = () => _toolRegistry?.EnsureLspRunningInBackground();
        }

        #endregion

        #region Terminal Lifecycle

        private void OnTabRendererInitialized(TerminalTab tab)
        {
            System.Diagnostics.Debug.WriteLine("[AssistantChatControl] OnTabRendererInitialized for tab " + tab.Id + " (" + tab.Name + ")");
            if (tab.Renderer == null)
            {
                System.Diagnostics.Debug.WriteLine("[AssistantChatControl] OnTabRendererInitialized: renderer is null!");
                return;
            }
            tab.Renderer.SetTheme(_isDarkTheme);
            tab.Renderer.SetFontSize(GetFontSize());
            tab.Renderer.SetFontFamily(GetFontFamily());
            tab.Renderer.FontSizeChangedByUser += OnFontSizeChangedByWheel;
            LaunchAssistantForTab(tab);
            tab.Renderer.Focus();
        }

        private void OnFontSizeChangedByWheel(object sender, float size)
        {
            _settings.Set("Claude.FontSize", size.ToString());
        }

        private void LaunchAssistantForTab(TerminalTab tab)
        {
            // Backend selection order:
            //   1. tab.RequestedBackend — set by dashboard dropdown at dispatch time
            //   2. _pendingLaunchBackend — fallback path for tabs created by handlers
            //      that don't set the tab field directly before async init (e.g. project
            //      open flows that hand off via ActivateTab)
            //   3. Saved default in settings (Assistant.Backend)
            //   4. Claude (first-run fallback)
            if (tab.RequestedBackend == null && _pendingLaunchBackend != null)
            {
                tab.RequestedBackend = _pendingLaunchBackend;
            }
            _pendingLaunchBackend = null;

            string backend = tab.RequestedBackend
                ?? _settings.Get("Assistant.Backend")
                ?? "Claude";

            // Annotate the tab with the backend abbreviation so the tab strip
            // makes it obvious at a glance which assistant is driving each tab.
            // Built from the undecorated name, so a relaunch never stacks labels. Each builder
            // relabels the tab again with its short name once that is resolved - CA<n> (Claude,
            // also its MultiTerminal name), CP<n> (Copilot) or CX<n> (Codex) - which carries the
            // backend itself, so the suffix is dropped then (ticket cfb63b58).
            // Captured as is, not stripped: nothing has decorated the name before the first
            // launch, so stripping could only eat real text (a solution named "Billing CO").
            if (tab.BaseName == null) tab.BaseName = tab.Name;
            _tabManager.RenameTab(tab, ApplyBackendSuffix(tab.BaseName, backend));

            if (string.Equals(backend, "Copilot", StringComparison.OrdinalIgnoreCase))
                LaunchCopilotForTab(tab);
            else if (string.Equals(backend, "Codex", StringComparison.OrdinalIgnoreCase))
                LaunchCodexForTab(tab);
            else
                LaunchClaudeForTab(tab);
        }

        /// <summary>Short backend abbreviation for tab labels.</summary>
        private static string BackendSuffix(string backend)
        {
            if (string.Equals(backend, "Claude",  StringComparison.OrdinalIgnoreCase)) return "CC";
            if (string.Equals(backend, "Copilot", StringComparison.OrdinalIgnoreCase)) return "CP";
            if (string.Equals(backend, "Codex",   StringComparison.OrdinalIgnoreCase)) return "CX";
            return "";
        }

        /// <summary>Append the backend's 2-letter suffix to the tab name, stripping
        /// any prior known suffix first so relaunches don't stack "CC CP CC".</summary>
        private static string ApplyBackendSuffix(string currentName, string backend)
        {
            string suffix = BackendSuffix(backend);
            if (string.IsNullOrEmpty(suffix) || string.IsNullOrEmpty(currentName))
                return currentName;
            return StripBackendSuffix(currentName) + " " + suffix;
        }

        /// <summary>The tab name without a trailing backend suffix (" CC", " CP", " CX", and
        /// " CO", Codex's suffix before ticket cfb63b58, so an older label is cleaned up too).</summary>
        private static string StripBackendSuffix(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            foreach (string prior in new[] { " CC", " CP", " CX", " CO" })
                if (name.EndsWith(prior, StringComparison.Ordinal))
                    return name.Substring(0, name.Length - prior.Length);
            return name;
        }

        private void LaunchClaudeForTab(TerminalTab tab)
        {
            System.Diagnostics.Debug.WriteLine("[LaunchClaude] ENTER tab=" + tab.Id + ", AssistantLaunched=" + tab.AssistantLaunched);
            if (tab.AssistantLaunched) return;
            tab.AssistantLaunched = true;
            tab.AssistantBackend = "Claude";

            try
            {
                var ctx = PrepareBackendLaunch(tab, "Claude", requirePwsh7: false);
                if (ctx == null) return;
                System.Diagnostics.Debug.WriteLine("[LaunchClaude] pwsh=" + ctx.Pwsh + ", workDir=" + ctx.WorkDir);

                var built = BuildClaudeCommand(tab, ctx);
                if (built == null) return; // abort already handled inside the builder

                StartTabTerminal(tab, ctx, built.LaunchCmd, "Claude Code running", "[LaunchClaude]");

                // Clean up temp prompt files after Claude Code has read them
                if (built.TempFiles.Count > 0)
                {
                    var filesToDelete = new System.Collections.Generic.List<string>(built.TempFiles);
                    System.Threading.Tasks.Task.Delay(30000).ContinueWith(_ =>
                    {
                        foreach (var f in filesToDelete)
                            try { File.Delete(f); } catch { }
                    });
                }
            }
            catch (Exception ex)
            {
                FailLaunch(tab, "Claude", ex);
            }
        }

        private void LaunchCopilotForTab(TerminalTab tab)
        {
            System.Diagnostics.Debug.WriteLine("[LaunchCopilot] ENTER tab=" + tab.Id + ", AssistantLaunched=" + tab.AssistantLaunched);
            if (tab.AssistantLaunched) return;
            tab.AssistantLaunched = true;
            tab.AssistantBackend = "Copilot";

            try
            {
                var ctx = PrepareBackendLaunch(tab, "Copilot", requirePwsh7: true);
                if (ctx == null) return;

                var built = BuildCopilotCommand(tab, ctx);
                if (built == null) return; // abort already handled inside the builder

                StartTabTerminal(tab, ctx, built.LaunchCmd, "Copilot CLI running", "[LaunchCopilot]");
            }
            catch (Exception ex)
            {
                FailLaunch(tab, "Copilot", ex);
            }
        }

        private void LaunchCodexForTab(TerminalTab tab)
        {
            System.Diagnostics.Debug.WriteLine("[LaunchCodex] ENTER tab=" + tab.Id + ", AssistantLaunched=" + tab.AssistantLaunched);
            if (tab.AssistantLaunched) return;
            tab.AssistantLaunched = true;
            tab.AssistantBackend = "Codex";

            try
            {
                var ctx = PrepareBackendLaunch(tab, "Codex", requirePwsh7: false);
                if (ctx == null) return;

                var built = BuildCodexCommand(tab, ctx);
                if (built == null) return; // abort already handled inside the builder

                StartTabTerminal(tab, ctx, built.LaunchCmd, "Codex CLI running", "[LaunchCodex]");
            }
            catch (Exception ex)
            {
                FailLaunch(tab, "Codex", ex);
            }
        }

        /// <summary>Shared launch state threaded from the prepare helper to the
        /// per-backend command builder and the start helper.</summary>
        private class LaunchContext
        {
            public string Pwsh;
            public string WorkDir;
            public string SafeWorkDir;
            public string EnvSetup;
        }

        /// <summary>Per-backend builder output. Cmd is the pwsh inner command;
        /// TempFiles is optional (Claude writes per-tab prompt files it wants
        /// deleted after the CLI reads them).</summary>
        private class BuiltBackendCommand
        {
            public string Cmd;
            public System.Collections.Generic.List<string> TempFiles = new System.Collections.Generic.List<string>();
            // "model X was retired; using Y" when GetLaunchModel swapped a retired id.
            // Printed in the terminal itself, ahead of the CLI: the header no longer
            // displays UpdateStatus text, so the status line would never show it. Then a
            // short pause, because Copilot's and Codex's full-screen UIs clear the screen
            // as they start (seen live 2026-10-08). The swap is saved, so this happens on
            // one launch only.
            public string ModelNotice;
            private const int ModelNoticePauseSeconds = 5;

            // Cmd, preceded by a yellow Write-Host of ModelNotice when there is one.
            // Same sanitising as the Codex MCP warning: CR/LF and double quotes would
            // break out of the outer pwsh -Command "..." payload; ' is doubled.
            public string LaunchCmd
            {
                get
                {
                    if (string.IsNullOrEmpty(ModelNotice)) return Cmd;
                    string text = ("Clarion Assistant: " + ModelNotice
                            + ". Continuing in " + ModelNoticePauseSeconds + " seconds...")
                        .Replace("\r", " ").Replace("\n", " ")
                        .Replace("\"", "'").Replace("'", "''");
                    return $"Write-Host '{text}' -ForegroundColor Yellow; "
                        + $"Start-Sleep -Seconds {ModelNoticePauseSeconds}; " + Cmd;
                }
            }
        }

        /// <summary>
        /// Shared pre-launch scaffolding: create ConPtyTerminal + wire events,
        /// locate pwsh (optionally require PS7), resolve per-backend workDir,
        /// and return a LaunchContext for the builder to consume. Returns null
        /// if pwsh is required-and-missing (handler shows a message + calls
        /// AbortLaunch before returning).
        /// </summary>
        private LaunchContext PrepareBackendLaunch(TerminalTab tab, string backendName, bool requirePwsh7)
        {
            // Windows too old to host a terminal at all (GitHub #236). Checked BEFORE ConPTY is
            // touched, because on such a system the failure is an EntryPointNotFoundException from
            // kernel32 that used to be swallowed into a blank tab.
            int build = Services.WindowsVersion.GetBuildNumber();
            int minBuild = Services.WindowsVersion.MinimumSupportedBuild;
            if (build > 0 && build < minBuild)
            {
                AbortLaunch(tab);
                ShowLaunchProblem(tab, backendName,
                    "Windows build " + build + " is too old",
                    "Clarion Assistant needs Windows 10 version 1809 or Windows Server 2019, or later (build "
                    + minBuild + "+). This machine is build " + build + ".",
                    "These tabs run on the Windows terminal API (ConPTY), which first shipped in that release"
                    + (string.Equals(backendName, "Claude", StringComparison.OrdinalIgnoreCase)
                        ? ", and Claude Code has the same minimum" : "")
                    + " - so there is nothing to install that would fix it on this version of Windows.");
                return null;
            }

            tab.Terminal = new ConPtyTerminal();
            tab.Terminal.DataReceived += data => OnTabTerminalDataReceived(tab, data);
            tab.Terminal.ProcessExited += (s, ev) => OnTabTerminalProcessExited(tab);

            string pwsh = FindPowerShell(requirePwsh: requirePwsh7);
            if (requirePwsh7 && (string.IsNullOrEmpty(pwsh) || !File.Exists(pwsh)))
            {
                UpdateStatus(backendName + " requires pwsh.exe");
                try
                {
                    MessageBox.Show(
                        "GitHub " + backendName + " CLI integration requires PowerShell 7 (pwsh.exe).\n\nInstall PowerShell 7 and try again.",
                        backendName + " CLI", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch { }
                AbortLaunch(tab);
                return null;
            }

            string workDir = !string.IsNullOrEmpty(tab.WorkingDirectory) && Directory.Exists(tab.WorkingDirectory)
                ? tab.WorkingDirectory
                : GetWorkingDirectoryFor(backendName);

            return new LaunchContext
            {
                Pwsh = pwsh,
                WorkDir = workDir,
                SafeWorkDir = workDir.Replace("'", "''"),
                EnvSetup = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; [Console]::InputEncoding = [System.Text.Encoding]::UTF8; ",
            };
        }

        /// <summary>
        /// A launch threw. Reset the tab FIRST, then say why: AbortLaunch disposes the terminal,
        /// and ConPtyTerminal's teardown raises ProcessExited synchronously, whose handler writes
        /// "... exited" to the status line - so the order is what keeps the real reason on screen
        /// (Codex adversary, pipeline run 1). Shown, not swallowed (GitHub #236): the old
        /// Debug-only catch was the whole reason a failed launch looked like an empty tab.
        /// </summary>
        private void FailLaunch(TerminalTab tab, string backendName, Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[Launch" + backendName + "] EXCEPTION: " + ex);
            AbortLaunch(tab);
            ShowLaunchProblem(tab, backendName, ex.GetType().Name, ex.GetType().Name + ": " + ex.Message, null);
        }

        /// <summary>
        /// Tell the developer, in the tab itself and on the status line, why the assistant did not
        /// start. The tab is where they are looking: a launch failure that only reaches
        /// Debug.WriteLine leaves an empty black tab and no clue (GitHub #236). The renderer queues
        /// writes made before its WebView2 is ready, so this is safe at any point in the launch.
        ///
        /// <paramref name="status"/> is the short form for the one-line status bar; the tab gets
        /// the full <paramref name="headline"/> and <paramref name="detail"/>. Callers that tear
        /// the tab down must do it BEFORE calling this (see FailLaunch).
        /// </summary>
        private void ShowLaunchProblem(TerminalTab tab, string backendName, string status, string headline, string detail)
        {
            System.Diagnostics.Debug.WriteLine("[Launch" + backendName + "] NOT STARTED: " + headline + " " + detail);
            try
            {
                var renderer = tab?.Renderer;
                if (renderer != null && !renderer.IsDisposed)
                {
                    string text = "\r\n\x1b[1;31m" + backendName + " did not start.\x1b[0m\r\n\r\n"
                        + TerminalSafe(headline) + "\r\n"
                        + (string.IsNullOrEmpty(detail) ? "" : "\r\n\x1b[90m" + TerminalSafe(detail) + "\x1b[0m\r\n");
                    renderer.WriteToTerminal(Encoding.UTF8.GetBytes(text));
                }
            }
            catch { }
            try { UpdateStatus(backendName + " failed to start: " + (status ?? "")); } catch { }
        }

        /// <summary>
        /// Text safe to write into the xterm.js tab as PLAIN text: newlines normalised to CRLF, and
        /// every other control character removed - ESC and BEL (which begin CSI/OSC sequences:
        /// OSC 52 writes the clipboard, OSC 8 plants links, others retitle the window), all C0/C1
        /// controls, DEL, and the Unicode bidi controls that can disguise what is shown. Exception
        /// messages can carry paths and child-process output, so they are untrusted here (Codex
        /// security, pipeline run 1); CA's own styling is added around this, never through it.
        /// </summary>
        internal static string TerminalSafe(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s.Replace("\r\n", "\n").Replace('\r', '\n'))
            {
                if (c == '\n') { sb.Append("\r\n"); continue; }
                if (c == '\t') { sb.Append(c); continue; }
                if (char.IsControl(c)) continue;                                   // C0, DEL, C1 (ESC, BEL, 0x9B CSI...)
                if (c == '‎' || c == '‏' || c == '؜') continue;     // directional marks
                if ((c >= '‪' && c <= '‮') || (c >= '⁦' && c <= '⁩')) continue; // bidi embeds/isolates
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Reset tab state and dispose the half-initialized terminal
        /// created in PrepareBackendLaunch. Safe to call after any failure in
        /// the prepare or builder phases.</summary>
        private void AbortLaunch(TerminalTab tab)
        {
            // An aborted launch holds no MultiTerminal name (other tabs' uniqueness checks read
            // it), and its tab drops the CA<n> label. Before AssistantBackend is cleared: the
            // restored label is built from it.
            ReleaseAgentName(tab);
            // A resume that never launched must not resurface on this tab's next launch (pipeline run 1, debugger).
            tab.ResumeSessionId = null;
            tab.PreferredAgentName = null;
            tab.ResumeKeepsTitle = false;
            tab.AssistantLaunched = false;
            tab.AssistantBackend = null;
            try { if (tab.Terminal != null) tab.Terminal.Dispose(); } catch { }
            tab.Terminal = null;
        }

        /// <summary>
        /// Wrap the backend-specific inner command in pwsh's <c>-Command "..."</c>
        /// shell, start ConPTY at the renderer's current grid size, and surface
        /// the status line. The <paramref name="logTag"/> is a short prefix
        /// (e.g. "[LaunchClaude]") used only for Debug.WriteLine context.
        /// </summary>
        private void StartTabTerminal(TerminalTab tab, LaunchContext ctx, string backendCmd, string statusLabel, string logTag)
        {
            string commandLine = $"\"{ctx.Pwsh}\" -NoLogo -ExecutionPolicy Bypass -NoExit -Command \"{ctx.EnvSetup}{backendCmd}\"";
            System.Diagnostics.Debug.WriteLine(logTag + " cols=" + tab.Renderer.VisibleCols + ", rows=" + tab.Renderer.VisibleRows);
            System.Diagnostics.Debug.WriteLine(logTag + " Starting ConPTY: " + commandLine.Substring(0, Math.Min(200, commandLine.Length)));
            tab.Terminal.Start(tab.Renderer.VisibleCols, tab.Renderer.VisibleRows, commandLine, ctx.WorkDir);
            System.Diagnostics.Debug.WriteLine(logTag + " ConPTY started OK");
            UpdateStatus("MCP: port " + (_mcpServer?.Port ?? 0) + " | " + statusLabel);
        }

        /// <summary>
        /// Claude-specific command assembly. Side effects: deploys CLAUDE.md to
        /// workDir, starts a knowledge-service session on the tab, writes per-tab
        /// temp prompt files (returned in TempFiles for deferred cleanup).
        /// Returns null if the user-configured Claude command fails validation;
        /// AbortLaunch is called in that case.
        /// </summary>
        private BuiltBackendCommand BuildClaudeCommand(TerminalTab tab, LaunchContext ctx)
        {
            // Issue #26: regenerate mcp-config.json at every tab launch so edits to the
            // user's mcp-extra.json sidecar take effect on the next tab without an IDE
            // restart. The original WriteMcpConfigFile() call in McpServer.Start runs
            // exactly once at IDE startup; without this regen, sidecar edits wouldn't
            // pick up until the IDE itself restarted.
            if (_mcpServer != null && _mcpServer.IsRunning)
            {
                try { _mcpConfigPath = _mcpServer.WriteMcpConfigFile(); }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[LaunchClaude] mcp-config regen failed: " + ex.Message);
                }
            }

            string mcpArg = "";
            if (!string.IsNullOrEmpty(_mcpConfigPath) && File.Exists(_mcpConfigPath))
            {
                string safePath = _mcpConfigPath.Replace("'", "''");
                mcpArg = $" --mcp-config '{safePath}'";
            }
            System.Diagnostics.Debug.WriteLine("[LaunchClaude] mcpConfigPath=" + _mcpConfigPath + ", mcpArg=" + mcpArg);

            // False when CLAUDE.md was not written (user's global .claude, or a user-authored
            // file) - the prompt then rides on --append-system-prompt-file below instead (GH #227).
            bool claudeMdDelivered = DeployClaudeMd(ctx.WorkDir);

            if (_knowledgeService != null)
            {
                try { tab.SessionId = _knowledgeService.StartSession(ctx.WorkDir); }
                catch { }
            }

            // The numbered agent name for this tab (CA1, CA2, ...): its MultiTerminal identity.
            // Exported as MULTITERMINAL_NAME for the MultiTerminal plugin's hooks, and passed as -n
            // so the same string is the session's native messaging address - one name, not two
            // that can drift. Resolved HERE, before the system-prompt file is written, because that
            // file also tells the model the name (ticket c175492a).
            // One exception: a resumed session the developer renamed gets no -n (keepTitle below), so
            // its native name stays their title while MULTITERMINAL_NAME and the tab label are CA<n>.
            // -n would overwrite the title on --resume, and the title is how they find the session.
            // Resume (f9843525): a session picked on the Home tab is continued with --resume, a new
            // one is started with a known --session-id so the Home tab can leave it out of the
            // resume list while this tab runs it. One-shot: a later relaunch of this tab is new.
            string resumeId = Services.ClaudeSessionCatalog.NormalizeId(tab.ResumeSessionId);
            tab.ResumeSessionId = null;
            bool keepTitle = resumeId != null && tab.ResumeKeepsTitle;
            tab.ResumeKeepsTitle = false;
            tab.ClaudeSessionId = resumeId ?? Guid.NewGuid().ToString("D");
            tab.ClaudeWorkDir = ctx.WorkDir;
            string sessionFlag = resumeId != null
                ? $" --resume '{resumeId}'"
                : $" --session-id '{tab.ClaudeSessionId}'";

            string agentName = ResolveUniqueAgentName(tab);
            // Remembered on the tab: it is what other tabs' uniqueness checks read.
            tab.AgentName = agentName;
            // The tab shows the same name the prompt box (-n) and MultiTerminal do, so what the
            // developer sees is what they type to message it (ticket 7792e3e0).
            _tabManager.RenameTab(tab, Services.CaAgentIdentity.TabLabel(agentName, tab.BaseName));

            // A resumed session already holds its conversation: no "Last Session Recap" (it would
            // tell the model to greet and summarise a different, newest session) and no greeting
            // prompt (it would land as a new message in the old conversation).
            string systemPromptExtra = BuildSystemPromptInjection(ctx.WorkDir, includeRecap: resumeId == null);
            systemPromptExtra = Services.ClaudeMdDeployer.ComposeSystemPromptExtra(
                claudeMdDelivered, claudeMdDelivered ? null : ReadClarionAssistantPrompt(), systemPromptExtra);
            // Only when the multiterminal MCP is really in this tab's config: the section is about
            // its tools, and that server is what registers the name with MultiTerminal.
            if (_mcpServer != null && _mcpServer.MultiTerminalConfigured)
                systemPromptExtra = Services.CaAgentIdentity.AppendIdentityPrompt(systemPromptExtra, agentName);
            // The briefing says to greet on session start; a resume is not a start (pipeline run 1, adversary).
            if (resumeId != null)
                systemPromptExtra = (systemPromptExtra ?? "") + Environment.NewLine + Environment.NewLine +
                    Services.ClaudeSessionCatalog.ResumedSessionNote;
            string initialPrompt = resumeId == null ? BuildInitialPrompt(ctx.WorkDir) : null;
            System.Diagnostics.Debug.WriteLine("[LaunchClaude] prompts built");

            string tempDir = Path.Combine(Path.GetTempPath(), "ClarionAssistant");
            Directory.CreateDirectory(tempDir);

            string tabSuffix = tab.Id;
            string extraFlags = "";
            var tempFiles = new System.Collections.Generic.List<string>();

            if (!string.IsNullOrEmpty(systemPromptExtra))
            {
                string promptFile = Path.Combine(tempDir, "system-prompt-extra-" + tabSuffix + ".md");
                // NO BOM - handed to node via --append-system-prompt-file. A BOM survives node's
                // UTF-8 read (unlike .NET's), so it would prepend an invisible U+FEFF to the very
                // first character of the system prompt (9b9dbc7d).
                File.WriteAllText(promptFile, systemPromptExtra, Services.EncodingHelper.Utf8NoBom);
                extraFlags += $" --append-system-prompt-file '{promptFile.Replace("'", "''")}'";
                tempFiles.Add(promptFile);
            }

            string initialPromptFile = null;
            if (!string.IsNullOrEmpty(initialPrompt))
            {
                initialPromptFile = Path.Combine(tempDir, "initial-prompt-" + tabSuffix + ".txt");
                // NO BOM - same node reader, same reason as the system-prompt file above (9b9dbc7d).
                File.WriteAllText(initialPromptFile, initialPrompt, Services.EncodingHelper.Utf8NoBom);
                tempFiles.Add(initialPromptFile);
            }

            string mtPluginDir = Services.McpServer.GetMultiTerminalPluginPath();

            string allowedTools = "mcp__clarion-assistant__*,Read,Edit,Write,Bash,Glob,Grep";
            // The editor-agnostic tools moved to their own server (ticket d051fbd1) and so carry a
            // different prefix. Without this line every query_docs, read_file and lsp_ call would
            // start prompting for permission the day the split shipped - the same tools the
            // developer has been using unprompted for months, suddenly asking. Granted on the same
            // terms as before, because they are the same tools; only their host changed.
            if (Services.McpServer.GetStandaloneServerPath() != null)
                allowedTools += ",mcp__clarion-tools__*";
            if (_mcpServer != null && _mcpServer.IncludeMultiTerminal)
                allowedTools += ",mcp__multiterminal__*";
            // Auto-approve user-supplied MCP servers merged in from mcp-extra.json
            if (_mcpServer != null && _mcpServer.ExtraMcpServerNames != null)
            {
                foreach (var name in _mcpServer.ExtraMcpServerNames)
                {
                    if (!string.IsNullOrEmpty(name))
                        allowedTools += ",mcp__" + name + "__*";
                }
            }

            string pluginArg = "";
            string pluginDir = GetClarionAssistantPluginPath();
            if (pluginDir != null)
            {
                string safePluginDir = pluginDir.Replace("'", "''");
                pluginArg = $" --plugin-dir '{safePluginDir}'";
            }

            // A SECOND --plugin-dir, for MultiTerminal: its hooks are what register this tab with the
            // broker and hand over the session's native messaging credentials (ticket b24bcaf4).
            //
            // --plugin-dir IS REPEATABLE BUT NOT VARIADIC. From `claude --help` on 2.1.265:
            //     --plugin-dir <path>  ... (repeatable: --plugin-dir A --plugin-dir B.zip)
            //                          (default: [])
            // "(default: [])" is the accumulate-not-overwrite guarantee. Note the contrast with its
            // immediate neighbours --mcp-config, --add-dir, --allowed-tools, --betas,
            // --disallowed-tools, --file and --tools, which all take <x...> and DO take several
            // values after one flag. So this must stay as two separate flags: writing
            // "--plugin-dir A B" would pattern-match the neighbour and be wrong.
            if (mtPluginDir != null)
                pluginArg += $" --plugin-dir '{mtPluginDir.Replace("'", "''")}'";

            string colorfgbg = _isDarkTheme ? "$env:COLORFGBG='15;0'" : "$env:COLORFGBG='0;15'";

            // Pass the user's selected model via --model. Empty value means "no
            // override" — the CLI will use the account's default (Opus 5.5 on every
            // plan as of 2026-10). A saved id the provider has retired is swapped for
            // its replacement from models.json. Single-quote any apostrophes for safety.
            string claudeModelNotice;
            string claudeModelVal = GetLaunchModel("Claude", "Claude.Model", out claudeModelNotice);
            string claudeModelFlag = string.IsNullOrEmpty(claudeModelVal)
                ? string.Empty
                : $" --model '{claudeModelVal.Replace("'", "''")}'";

            // Build the base invocation from the user-selected Claude command.
            // For bare "claude", resolve to the full path; for anything else,
            // tokenize and quote so shell metacharacters in settings can't
            // chain additional commands into the pwsh -Command payload.
            string claudeCmdRaw = _settings.GetDefaultClaudeCommand();
            string claudeBase;
            if (claudeCmdRaw == "claude")
            {
                string resolved = Services.ClaudeProcessManager.FindClaudePathStatic();
                claudeBase = resolved != null
                    ? "& " + Services.PwshCommandQuoter.QuoteLiteral(resolved)
                    : "claude";
            }
            else
            {
                try
                {
                    claudeBase = Services.PwshCommandQuoter.BuildInvocation(claudeCmdRaw);
                }
                catch (ArgumentException ex)
                {
                    UpdateStatus("Claude launch aborted: " + ex.Message);
                    AbortLaunch(tab);
                    return null;
                }
            }
            // Set CA tab ID so the statusline script can write per-tab status
            string tabEnv = $"$env:CLARIONASSISTANT_TAB='{tab.Id}'";

            string safeAgentName = Services.CaAgentIdentity.EscapeForPowerShellSingleQuote(agentName);
            // NO MULTITERMINAL_DOC_ID (ticket b24bcaf4). A docId (and a launch nonce) identify a pane
            // MultiTerminal itself launched; a CA-hosted session registers by name alone, with the
            // claude.exe pid as its owner so the broker's reaper can retire the row when it dies.
            string mtEnv = $"$env:MULTITERMINAL_NAME='{safeAgentName}'";
            // A resumed session the developer renamed keeps its title: no -n, which Claude Code would
            // write as the title even on --resume. MULTITERMINAL_NAME and the tab label stay CA<n>; the
            // session's own Claude name stays the developer's title, as it was before the tab closed.
            string nameFlag = keepTitle ? "" : $" -n '{safeAgentName}'";
            System.Diagnostics.Debug.WriteLine("[LaunchClaude] MultiTerminal identity: name=" + agentName);

            // Remote Control (ticket b17d528b): when the setting is on, the session is also reachable from
            // claude.ai/code and the Claude app, titled by the -n just before it. A bare flag, placed here
            // because what follows is always a CA "-" flag, so it can never swallow a word as the name.
            string remoteControlFlag = Services.ClaudeRemoteControl.Flag(
                Services.ClaudeRemoteControl.IsOn(_settings.Get(Services.ClaudeRemoteControl.SettingKey)), claudeCmdRaw);
            if (remoteControlFlag.Length > 0)
                System.Diagnostics.Debug.WriteLine("[LaunchClaude] Remote Control on for this session (setting)");

            // Auto-update Claude Code before launching if enabled in settings
            string updatePrefix = "";
            if ((_settings.Get("Claude.AutoUpdate") ?? "").Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                // Resolve claude path for the update command too
                string updateCmd = "claude";
                string resolvedUpdate = Services.ClaudeProcessManager.FindClaudePathStatic();
                if (resolvedUpdate != null)
                    updateCmd = "& '" + resolvedUpdate.Replace("'", "''") + "'";
                updatePrefix = $"Write-Host 'Checking for Claude Code updates...' -ForegroundColor Cyan; {updateCmd} update; ";
            }

            string claudeInvocation = $"{claudeBase}{nameFlag}{remoteControlFlag}{sessionFlag}{mcpArg}{pluginArg}{claudeModelFlag} --strict-mcp-config --allowedTools '{allowedTools}'{extraFlags}";

            if (initialPromptFile != null)
            {
                string safeFile = initialPromptFile.Replace("'", "''");
                claudeInvocation += $" (Get-Content -Raw '{safeFile}')";
            }

            // The shell outlives Claude (-NoExit), so Claude's end is signalled from the command
            // itself rather than by the process exiting (ticket 7792e3e0).
            string claudeCmd = $"cd '{ctx.SafeWorkDir}'; $env:CLARION_ASSISTANT_EMBEDDED='1'; {tabEnv}; {mtEnv}; {colorfgbg}; {updatePrefix}"
                + Services.CaAgentIdentity.WrapWithExitSignal(claudeInvocation, tab.Id);

            return new BuiltBackendCommand { Cmd = claudeCmd, TempFiles = tempFiles, ModelNotice = claudeModelNotice };
        }

        /// <summary>
        /// Copilot-specific command assembly. Side effects: writes per-session
        /// MCP config + AGENTS.md to the Copilot home dir. Returns null if the
        /// user-configured Copilot command or Copilot.ExtraFlags fails validation;
        /// AbortLaunch is called in that case.
        /// </summary>
        private BuiltBackendCommand BuildCopilotCommand(TerminalTab tab, LaunchContext ctx)
        {
            AssignTabShortName(tab, "Copilot");

            string copilotHome = GetCopilotHomeDir();
            string mcpConfig = null;
            try
            {
                if (_mcpServer != null)
                    mcpConfig = _mcpServer.WriteMcpConfigFile(copilotHome, Services.McpServer.McpConfigFormat.Copilot);
            }
            catch { }

            string instructionsDir = DeployCopilotInstructions(copilotHome);

            string safeCopilotHome = copilotHome.Replace("'", "''");
            string safeInstrDir = (instructionsDir ?? "").Replace("'", "''");
            string safeMcpConfig = (mcpConfig ?? "").Replace("'", "''");

            // Build the base invocation from the user-selected Copilot command.
            // For bare "copilot", resolve to the full path; for anything else,
            // tokenize and quote so shell metacharacters in settings can't
            // chain additional commands into the pwsh -Command payload.
            string copilotCmdRaw = _settings.GetDefaultCopilotCommand();
            string copilotBase;
            if (copilotCmdRaw == "copilot")
            {
                string resolved = Services.CopilotProcessManager.FindCopilotPathStatic();
                copilotBase = resolved != null
                    ? "& " + Services.PwshCommandQuoter.QuoteLiteral(resolved)
                    : "copilot";
            }
            else
            {
                try
                {
                    copilotBase = Services.PwshCommandQuoter.BuildInvocation(copilotCmdRaw);
                }
                catch (ArgumentException ex)
                {
                    UpdateStatus("Copilot launch aborted: " + ex.Message);
                    AbortLaunch(tab);
                    return null;
                }
            }

            // Copilot.ExtraFlags is user-controllable; tokenize + quote each
            // token so a settings value like "--verbose; Remove-Item ..." can't
            // break out of the pwsh payload.
            string extraFlagsRaw = _settings.Get("Copilot.ExtraFlags") ?? "";
            string extraFlags;
            try
            {
                string builtFlags = Services.PwshCommandQuoter.BuildFlags(extraFlagsRaw);
                extraFlags = string.IsNullOrEmpty(builtFlags) ? string.Empty : " " + builtFlags;
            }
            catch (ArgumentException ex)
            {
                UpdateStatus("Copilot launch aborted: " + ex.Message);
                AbortLaunch(tab);
                return null;
            }

            string copilotModelNotice;
            string copilotModelVal = GetLaunchModel("Copilot", "Copilot.Model", out copilotModelNotice);
            string modelFlag = string.IsNullOrEmpty(copilotModelVal)
                ? string.Empty
                : $" --model '{copilotModelVal.Replace("'", "''")}'";

            // Codex backend uses the same --model flag pattern; helper is defined
            // below for the future Codex launcher (not yet wired). Empty value or
            // "Auto" means: let the CLI pick.

            string permissionMode = (_settings.Get("Copilot.PermissionMode") ?? "prompt").Trim();
            string permissionFlags = string.Equals(permissionMode, "allow", StringComparison.OrdinalIgnoreCase)
                ? " --allow-all-tools"
                : string.Empty;
            // The '@' prefix on the path tells Copilot CLI to load the MCP
            // config from a file rather than parse the argument as inline
            // JSON. Copilot's own docs are quiet on this sigil; keep this
            // comment if a future CLI upgrade changes the convention.
            string mcpConfigArg = string.IsNullOrEmpty(safeMcpConfig)
                ? string.Empty
                : $" --additional-mcp-config '@{safeMcpConfig}'";

            // Copilot CLI picks up custom instructions via COPILOT_CUSTOM_INSTRUCTIONS_DIRS.
            // For MCP, pass the generated config explicitly because `--config-dir`/COPILOT_HOME
            // did not reliably surface the clarion-assistant server in practice.
            //
            // Note on the `--add-dir` below: Copilot's CWD already covers workDir
            // via the preceding `cd`, but `--add-dir` additionally puts the path
            // on Copilot's allowed-paths list for cross-directory tool operations.
            // The two are intentionally both set, not redundant.
            string copilotInvocation =
                copilotBase +
                $" --config-dir '{safeCopilotHome}'" +
                mcpConfigArg +
                $" --add-dir '{ctx.SafeWorkDir}'" +
                modelFlag +
                permissionFlags +
                extraFlags;
            // Wrapped like Claude's: the -NoExit shell outlives the CLI, so its end is signalled
            // from the command and the tab's CP<n> name is released then (ticket cfb63b58).
            string cmd =
                $"cd '{ctx.SafeWorkDir}'; " +
                "$env:CLARION_ASSISTANT_EMBEDDED='1'; " +
                $"$env:COPILOT_HOME='{safeCopilotHome}'; " +
                (string.IsNullOrEmpty(safeInstrDir) ? "" : $"$env:COPILOT_CUSTOM_INSTRUCTIONS_DIRS='{safeInstrDir}'; ") +
                Services.CaAgentIdentity.WrapWithExitSignal(copilotInvocation, tab.Id);

            System.Diagnostics.Debug.WriteLine("[LaunchCopilot] mcpConfig=" + (mcpConfig ?? "(none)") + ", home=" + copilotHome);
            return new BuiltBackendCommand { Cmd = cmd, ModelNotice = copilotModelNotice };
        }

        // Build the --model flag for the Codex CLI.
        //
        // Empty / "Auto" → fall back to the registry's recommended default. We
        // pass it explicitly rather than letting Codex CLI pick, because Codex
        // honours a top-level `model = "..."` in ~/.codex/config.toml that may
        // pin an older version (e.g. from a previous /models switch). Without
        // an explicit --model, our "Default" choice silently inherits that.
        //
        // Update CodexDefaultModelId together with the matching first entry in
        // Terminal\models.json when the recommended default shifts (Oracle DMs
        // John when this happens — see reference_oracle_model_watch memory).
        private const string CodexDefaultModelId = "gpt-6.1-sol";

        // The saved model for a backend, trimmed, with a retired id swapped for its
        // replacement (saved back) so a model the provider has withdrawn doesn't leave
        // the terminal failing to start. notice is the text announcing the swap, or null;
        // the builder hands it on in BuiltBackendCommand.ModelNotice, which LaunchCmd
        // prints in the terminal.
        private string GetLaunchModel(string backend, string settingsKey, out string notice)
        {
            string retiredFrom;
            string model = (_settings.GetModelRemappingRetired(backend, settingsKey, out retiredFrom) ?? "").Trim();
            notice = retiredFrom == null ? null
                : "model '" + retiredFrom + "' was retired; using "
                    + (model.Length == 0 ? "Default" : "'" + model + "'");
            return model;
        }

        private static string BuildCodexModelFlag(string codexModelVal)
        {
            string val = (codexModelVal ?? "").Trim();
            if (string.IsNullOrEmpty(val) ||
                string.Equals(val, "Auto", StringComparison.OrdinalIgnoreCase))
                val = CodexDefaultModelId;
            return $" --model '{val.Replace("'", "''")}'";
        }

        /// <summary>
        /// Codex-specific command assembly. Side effects:
        /// <list type="bullet">
        ///   <item>Refreshes <c>~/.codex/config.toml</c> so Codex sees CA's MCP server.</item>
        ///   <item>Deploys AGENTS.md to the working dir from the same
        ///         <c>clarion-assistant-prompt.md</c> source CA ships for Claude/Copilot.</item>
        /// </list>
        /// Returns null if the user-configured Codex command fails validation;
        /// AbortLaunch is called in that case. MCP registration failure does NOT abort —
        /// Codex still launches in a usable shell, just without IDE tools (we surface
        /// a status message instead of refusing to start).
        /// </summary>
        private BuiltBackendCommand BuildCodexCommand(TerminalTab tab, LaunchContext ctx)
        {
            AssignTabShortName(tab, "Codex");

            // MCP wiring: write CA's HTTP endpoint + bearer token into ~/.codex/config.toml.
            // Best-effort — if the write fails or the server isn't running yet, Codex
            // launches in a bare shell. The terminal surfaces the specific reason so
            // the user knows whether to install mcp-remote, restart MCP, etc.
            string codexConfigPath = null;
            string mcpFailureReason = null;
            try
            {
                if (_mcpServer != null && _mcpServer.IsRunning)
                {
                    codexConfigPath = Services.CodexConfigService.EnsureMcpRegistration(
                        _mcpServer.McpUrl, _mcpServer.SessionToken, out mcpFailureReason);
                }
                else
                {
                    mcpFailureReason = "ClarionAssistant MCP server not running.";
                }
            }
            catch (Exception ex)
            {
                mcpFailureReason = "config.toml write failed: " + ex.Message;
                System.Diagnostics.Debug.WriteLine("[LaunchCodex] " + mcpFailureReason);
            }

            DeployCodexAgentsMd(ctx.WorkDir);

            // Build the base invocation from the user-selected Codex command.
            // For bare "codex", resolve to the full path; for anything else,
            // tokenize and quote so shell metacharacters in settings can't
            // chain additional commands into the pwsh -Command payload.
            string codexCmdRaw = _settings.GetDefaultCodexCommand();
            string codexBase;
            if (codexCmdRaw == "codex")
            {
                string resolved = Services.CodexProcessManager.FindCodexPathStatic();
                codexBase = resolved != null
                    ? "& " + Services.PwshCommandQuoter.QuoteLiteral(resolved)
                    : "codex";
            }
            else
            {
                try
                {
                    codexBase = Services.PwshCommandQuoter.BuildInvocation(codexCmdRaw);
                }
                catch (ArgumentException ex)
                {
                    UpdateStatus("Codex launch aborted: " + ex.Message);
                    AbortLaunch(tab);
                    return null;
                }
            }

            string codexModelNotice;
            string modelFlag = BuildCodexModelFlag(GetLaunchModel("Codex", "Codex.Model", out codexModelNotice));

            // Codex CLI takes -c / --config key=value pairs to override config.toml
            // entries at launch time. We use this to pin model_reasoning_effort when
            // the user picked one in Settings (low/medium/high). Empty / "Auto"
            // means let Codex pick.
            string effortVal = (_settings.Get("Codex.Effort") ?? "").Trim();
            string effortFlag = string.Empty;
            if (!string.IsNullOrEmpty(effortVal) &&
                !string.Equals(effortVal, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                string safeEffort = effortVal.Replace("'", "''");
                effortFlag = $" -c model_reasoning_effort='{safeEffort}'";
            }

            string mcpStatusMarker;
            if (codexConfigPath != null)
            {
                mcpStatusMarker = string.Empty;
            }
            else
            {
                // Sanitize the reason before splicing into a `Write-Host '...'` literal
                // inside the outer pwsh `-Command "..."` payload. The reason can contain
                // arbitrary text from caught exception messages (File.Replace, File.Move,
                // Directory.CreateDirectory, etc.). Three threats to neutralize:
                //   1. CR/LF — would break out of the single-quoted line and inject pwsh
                //      tokens past the banner.
                //   2. Embedded double quotes — would terminate the outer `-Command "..."`
                //      argument at the CommandLineToArgvW boundary.
                //   3. Single quote — handled by doubling, the standard pwsh-literal escape.
                // Truncate to keep the banner readable when an exception message is verbose.
                string reason = string.IsNullOrEmpty(mcpFailureReason)
                    ? "ClarionAssistant MCP server not registered with Codex; IDE tools unavailable."
                    : mcpFailureReason
                        .Replace("\r", " ")
                        .Replace("\n", " ")
                        .Replace("\"", "'")
                        .Replace("'", "''");
                if (reason.Length > 240) reason = reason.Substring(0, 240) + "…";
                mcpStatusMarker = $"Write-Host 'WARNING: {reason}' -ForegroundColor Yellow; ";
            }

            // Wrapped like Claude's: the -NoExit shell outlives the CLI, so its end is signalled
            // from the command and the tab's CX<n> name is released then (ticket cfb63b58).
            string cmd =
                $"cd '{ctx.SafeWorkDir}'; " +
                "$env:CLARION_ASSISTANT_EMBEDDED='1'; " +
                mcpStatusMarker +
                Services.CaAgentIdentity.WrapWithExitSignal(codexBase + modelFlag + effortFlag, tab.Id);

            System.Diagnostics.Debug.WriteLine("[LaunchCodex] codexConfig=" + (codexConfigPath ?? "(not written)") + ", workDir=" + ctx.WorkDir);
            return new BuiltBackendCommand { Cmd = cmd, ModelNotice = codexModelNotice };
        }

        /// <summary>
        /// Copies the shared CA briefing (<c>Terminal\clarion-assistant-prompt.md</c>)
        /// into the working dir as <c>AGENTS.md</c>. Codex CLI auto-discovers AGENTS.md
        /// in cwd — no flag needed.
        ///
        /// Refuses to overwrite an existing <c>AGENTS.md</c>. Codex CLI's working dir
        /// is typically the user's open Clarion solution, which may already have a
        /// repo-tracked AGENTS.md authoring repo-specific agent policy. Silently
        /// clobbering that file would invert the trust boundary and could land in a
        /// commit. If the user wants CA's briefing, they can delete their AGENTS.md
        /// or add a managed-block convention in a future iteration.
        ///
        /// Best-effort otherwise; if the source is missing or the write fails, Codex
        /// still launches but without the IDE briefing.
        /// </summary>
        private static void DeployCodexAgentsMd(string workDir)
        {
            try
            {
                if (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir)) return;
                string assemblyDir = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                string source = Path.Combine(assemblyDir, "Terminal", "clarion-assistant-prompt.md");
                if (!File.Exists(source)) return;

                string dest = Path.Combine(workDir, "AGENTS.md");
                if (File.Exists(dest))
                {
                    System.Diagnostics.Debug.WriteLine(
                        "[DeployCodexAgentsMd] Existing AGENTS.md preserved at " + dest);
                    return;
                }
                File.Copy(source, dest, overwrite: false);
            }
            catch { }
        }

        private void OnTabRendererDataReceived(TerminalTab tab, byte[] data)
        {
            if (tab.Terminal != null && tab.Terminal.IsRunning)
                tab.Terminal.Write(data);
        }

        /// <summary>
        /// The lowest free CA1, CA2, ... (ticket 7792e3e0; uniqueness from b24bcaf4): the name is
        /// the session's native messaging address, so two sessions sharing one could receive each
        /// other's messages. "Taken" means held by another tab in ANY chat pad of this IDE, or by
        /// a row on MultiTerminal's live roster (another IDE, or an MT-hosted terminal).
        ///
        /// A RELAUNCH IS CHECKED LIKE ANY LAUNCH - no "keep my old name" exemption. Once the
        /// broker's reaper retires this tab's dead row, another IDE may take the name; reusing it
        /// then would put two live sessions on one address (Codex security, pipeline run 2). The
        /// roster exposes no owner pid, so CA cannot prove a row is its own predecessor. Cost: a
        /// tab restarted inside the reaper's ~30s sweep comes back with a new number. Cosmetic,
        /// and safe.
        ///
        /// MultiTerminal being unreachable is ordinary (it may not be installed) and leaves only
        /// the local check. Short timeout because this runs on the launch path; 127.0.0.1 refuses
        /// instantly when nothing is listening. Two IDEs launching the same name in the same
        /// instant can still both pass - the broker rejecting a duplicate name is the backstop
        /// (MT ticket 9a731cda).
        /// </summary>
        private string ResolveUniqueAgentName(TerminalTab tab)
        {
            return ResolveUniqueAgentName(tab, Services.CaAgentIdentity.ClaudePrefix);
        }

        /// <summary>
        /// The lowest free <paramref name="prefix"/>&lt;n&gt; across every tab in this IDE. Only
        /// CA names also check MultiTerminal's roster: Copilot (CP) and Codex (CX) tabs never
        /// register there, so their names need only be unique here (ticket cfb63b58).
        /// </summary>
        private string ResolveUniqueAgentName(TerminalTab tab, string prefix)
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<AssistantChatControl> pads;
            lock (_instances) { pads = new List<AssistantChatControl>(_instances); }
            foreach (var pad in pads)
            {
                if (pad._tabManager == null) continue;
                foreach (var t in pad._tabManager.Tabs)
                    if (!ReferenceEquals(t, tab) && !string.IsNullOrEmpty(t.AgentName))
                        taken.Add(t.AgentName);
            }

            bool rosterAnswered = false;
            if (prefix == Services.CaAgentIdentity.ClaudePrefix)
            {
                try
                {
                    var roster = new Services.MultiTerminalApiClient(timeoutMs: 1500).ListTerminals();
                    if (roster != null && roster.Success && roster.Data != null)
                    {
                        rosterAnswered = true;
                        foreach (var row in roster.Data)
                            if (!string.IsNullOrEmpty(row.Name)) taken.Add(row.Name);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[ResolveAgentName] MT roster check skipped: " + ex.Message);
                }
            }

            // A resumed session keeps the CA name it ran under when that name is free (f9843525). "Free"
            // must include MultiTerminal's roster: another IDE may hold CA1. So with MultiTerminal in
            // this tab's config, the name is kept only when the roster answered; otherwise the lowest
            // free number is taken as usual (pipeline run 1, adversary).
            string preferred = tab.PreferredAgentName;
            tab.PreferredAgentName = null;
            bool rosterNeeded = _mcpServer != null && _mcpServer.MultiTerminalConfigured;
            if (prefix == Services.CaAgentIdentity.ClaudePrefix && Services.ClaudeSessionCatalog.IsCaTabName(preferred)
                && (rosterAnswered || !rosterNeeded) && !taken.Contains(preferred.Trim()))
                return preferred.Trim();

            return Services.CaAgentIdentity.NextFreeName(prefix, taken.Contains);
        }

        private static readonly System.Text.RegularExpressions.Regex StatusLineSessionId =
            new System.Text.RegularExpressions.Regex("\"sessionId\"\\s*:\\s*\"([^\"]+)\"");

        /// <summary>
        /// The Claude session ids open in any CA tab of this IDE (every pad). The Home tab's resume
        /// list leaves them out (ticket f9843525). Per tab, three ids count:
        ///  - the id it launched with (ClaudeSessionId);
        ///  - a resume it was asked for but has not launched yet (ResumeSessionId: the WebView
        ///    starts asynchronously, and without this a second quick click opened the same session
        ///    in a second tab - pipeline run 1, debugger);
        ///  - the id its statusline last reported. /clear and an in-session /resume move a running
        ///    claude to another session, so the launch-time id alone left the session the tab is
        ///    really running on offer (pipeline run 1, adversary).
        /// UI thread.
        /// </summary>
        private List<string> GetLiveClaudeSessionIds()
        {
            var ids = new List<string>();
            List<AssistantChatControl> pads;
            lock (_instances) { pads = new List<AssistantChatControl>(_instances); }
            foreach (var pad in pads)
            {
                if (pad._tabManager == null) continue;
                foreach (var t in pad._tabManager.Tabs)
                {
                    string pending = Services.ClaudeSessionCatalog.NormalizeId(t.ResumeSessionId);
                    if (pending != null) ids.Add(pending);
                    if (string.IsNullOrEmpty(t.ClaudeSessionId)) continue;   // no claude running here
                    ids.Add(t.ClaudeSessionId);
                    try
                    {
                        string status = Path.Combine(Path.GetTempPath(), "ca-statusline-" + t.Id + ".json");
                        if (!File.Exists(status)) continue;
                        var m = StatusLineSessionId.Match(File.ReadAllText(status));
                        string now = m.Success ? Services.ClaudeSessionCatalog.NormalizeId(m.Groups[1].Value) : null;
                        if (now != null) ids.Add(now);
                    }
                    catch { }   // a statusline file mid-write: the launch id still counts
                }
            }
            return ids;
        }

        /// <summary>
        /// The Claude sessions one tab ran, and the folder they ran in, for the Markdown export; null when
        /// the tab runs no claude. Two ids can count, as in <see cref="GetLiveClaudeSessionIds"/>: the one it
        /// launched with, and the one its statusline last reported (/clear and an in-session /resume move a
        /// running claude to another session). A chat that was /clear-ed away earlier is not tracked.
        /// Cheap: no transcript is read.
        /// </summary>
        private static Services.SessionExportRequest SessionExportRequestFor(TerminalTab tab)
        {
            if (tab == null) return null;
            return SessionExportRequestFor(tab.ClaudeSessionId, tab.ClaudeWorkDir, tab.Id);
        }

        // The tab's values are passed in, not the tab: SaveEndedChat reads them on the UI thread and builds the request
        // on a worker, after ReleaseAgentName has cleared ClaudeSessionId.
        private static Services.SessionExportRequest SessionExportRequestFor(string sessionId, string workDir, string tabId)
        {
            if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(workDir)) return null;
            var req = new Services.SessionExportRequest { WorkDir = workDir };
            req.Ids.Add(sessionId);
            try
            {
                string status = Path.Combine(Path.GetTempPath(), "ca-statusline-" + tabId + ".json");
                if (File.Exists(status))
                {
                    var m = StatusLineSessionId.Match(File.ReadAllText(status));
                    string now = m.Success ? Services.ClaudeSessionCatalog.NormalizeId(m.Groups[1].Value) : null;
                    if (now != null && !string.Equals(now, sessionId, StringComparison.OrdinalIgnoreCase)) req.Ids.Add(now);
                }
            }
            catch { }   // a statusline file mid-write: the launch id still counts
            return req;
        }

        // Set once ShutdownService has taken the open chats: SaveEndedChat then has nothing left to save.
        private static volatile bool _shutdownChatsCollected;

        /// <summary>
        /// A tab's claude has ended (it exited, or the tab was closed): write its chat as Markdown to the
        /// solution folder's .CAChats, when the developer turned that on in Options. Off the UI thread: the
        /// transcript is complete by now. Never throws.
        /// </summary>
        private static void SaveEndedChat(TerminalTab tab)
        {
            try
            {
                // ShutdownService already saved every open chat; the pads disposed after it end their tabs too.
                if (_shutdownChatsCollected) return;
                if (tab == null || string.IsNullOrEmpty(tab.ClaudeSessionId) || string.IsNullOrEmpty(tab.ClaudeWorkDir)) return;
                // Read on the UI thread: ReleaseAgentName clears the session id right after this returns.
                string sessionId = tab.ClaudeSessionId, workDir = tab.ClaudeWorkDir, tabId = tab.Id;
                // The settings file and the statusline file are read on the worker too, not on the tab-close path.
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        if (!Services.CaChatTranscriptSettings.Enabled) return;
                        var req = SessionExportRequestFor(sessionId, workDir, tabId);
                        if (req == null) return;
                        Services.SessionTranscriptExporter.ExportAll(Services.ClaudeSessionCatalog.DefaultProjectsRoot(), new[] { req });
                    }
                    catch { }   // ExportAll does not throw; belt and braces on a worker thread
                });
            }
            catch { }
        }

        /// <summary>
        /// The chats still open in any CA tab of this IDE, for ShutdownService to save as Markdown. Called on the
        /// UI thread BEFORE the terminals are killed and the pads disposed: the shutdown path kills the terminals
        /// without raising their exit event, so <see cref="SaveEndedChat"/> never runs for them. Empty when saving
        /// is off. Only lists ids and folders; the transcripts are read later, bounded.
        /// </summary>
        internal static List<Services.SessionExportRequest> CollectSessionsForShutdown()
        {
            var list = new List<Services.SessionExportRequest>();
            if (!Services.CaChatTranscriptSettings.Enabled) return list;
            _shutdownChatsCollected = true;
            List<AssistantChatControl> pads;
            lock (_instances) { pads = new List<AssistantChatControl>(_instances); }
            foreach (var pad in pads)
            {
                if (pad._tabManager == null) continue;
                foreach (var t in pad._tabManager.Tabs)
                {
                    var req = SessionExportRequestFor(t);
                    if (req != null) list.Add(req);
                }
            }
            return list;
        }

        /// <summary>
        /// Give a Copilot or Codex tab its CP&lt;n&gt; / CX&lt;n&gt; name and label it like a Claude
        /// tab ("CP1", or "CP1 · MySolution"), so the tab strip says which assistant is in each
        /// terminal (ticket cfb63b58). Stored in tab.AgentName, so the exit signal and
        /// ReleaseAgentName free it exactly as they do a CA name.
        /// </summary>
        private void AssignTabShortName(TerminalTab tab, string backend)
        {
            string name = ResolveUniqueAgentName(tab, Services.CaAgentIdentity.PrefixForBackend(backend));
            tab.AgentName = name;
            _tabManager.RenameTab(tab, Services.CaAgentIdentity.TabLabel(name, tab.BaseName));
        }

        private static int _dataRecvCount;
        private void OnTabTerminalDataReceived(TerminalTab tab, byte[] data)
        {
            _dataRecvCount++;
            if (_dataRecvCount <= 5)
                System.Diagnostics.Debug.WriteLine("[DataFlow] Terminal→Renderer: " + data.Length + " bytes, renderer=" + (tab.Renderer != null) + ", disposed=" + (tab.Renderer?.IsDisposed) + ", initialized=" + (tab.Renderer?.IsInitialized));
            var renderer = tab.Renderer;
            if (renderer != null && !renderer.IsDisposed)
                renderer.WriteToTerminal(data);

            // The assistant (Claude, Copilot or Codex) ended but the -NoExit shell lives on: the
            // command's finally block retitles the console with this tab's exit marker
            // (CaAgentIdentity.WrapWithExitSignal).
            // ASCII decode: the marker is ASCII, and a multibyte character split across reads
            // must not throw or shift it.
            if (tab.AgentName != null)
            {
                string carry = tab.ExitSignalCarry;
                bool exited = Services.CaAgentIdentity.SeesExitSignal(tab.Id, Encoding.ASCII.GetString(data), ref carry);
                tab.ExitSignalCarry = carry;
                if (exited)
                {
                    tab.ExitSignalCarry = null;
                    string exitedLabel = AssistantExitedLabel(tab.AssistantBackend);
                    Action release = () => { ReleaseAgentName(tab); UpdateStatus(exitedLabel); };
                    if (InvokeRequired) BeginInvoke(release); else release();
                }
            }

            // Auto-send startup command once Claude is ready for human input.
            // Detection: look for the prompt character (> or ❯) at a line boundary,
            // but only after Claude has been running long enough to finish initialization.
            if (!string.IsNullOrEmpty(tab.StartupCommand) && tab.Terminal != null && tab.Terminal.IsRunning)
            {
                try
                {
                    // Skip early output — Claude Code takes several seconds to initialize
                    if (!tab.AssistantLaunched) { /* terminal not ready yet */ }
                    else
                    {
                        string text = Encoding.UTF8.GetString(data);
                        // Strip ANSI escape sequences before checking for prompt
                        string clean = System.Text.RegularExpressions.Regex.Replace(text, @"\x1b\[[0-9;]*[a-zA-Z]|\x1b\][^\x07]*\x07|\x1b[()][0-2]|\x1b\[[\?]?[0-9;]*[hlm]", "");
                        // Look for prompt at line boundary: newline followed by > or ❯ (with optional space)
                        bool hasPrompt = System.Text.RegularExpressions.Regex.IsMatch(clean, @"(^|[\r\n])[\s]*[>\u276f]\s");
                        if (hasPrompt)
                        {
                            string cmd = tab.StartupCommand;
                            tab.StartupCommand = null; // only send once
                            // Delay to ensure Claude is fully ready for input
                            System.Threading.Tasks.Task.Delay(1500).ContinueWith(_ =>
                            {
                                try
                                {
                                    if (tab.Terminal != null && tab.Terminal.IsRunning)
                                        tab.Terminal.Write(Encoding.UTF8.GetBytes(cmd + "\r"));
                                }
                                catch { }
                            });
                        }
                    }
                }
                catch { }
            }
        }

        private void OnTabRendererResized(TerminalTab tab, TerminalSizeEventArgs e)
        {
            if (tab.Terminal != null && tab.Terminal.IsRunning)
                tab.Terminal.Resize(e.Columns, e.Rows);
        }

        private static string AssistantExitedLabel(string backend)
        {
            if (string.Equals(backend, "Copilot", StringComparison.OrdinalIgnoreCase)) return "Copilot CLI exited";
            if (string.Equals(backend, "Codex", StringComparison.OrdinalIgnoreCase)) return "Codex CLI exited";
            return "Claude Code exited";
        }

        private void OnTabTerminalProcessExited(TerminalTab tab)
        {
            tab.AssistantLaunched = false;

            if (_knowledgeService != null && tab.SessionId > 0)
            {
                try { _knowledgeService.EndSession(tab.SessionId, null); }
                catch { }
            }

            string label = AssistantExitedLabel(tab.AssistantBackend);
            if (InvokeRequired)
                BeginInvoke((Action)(() => { ReleaseAgentName(tab); UpdateStatus(label); }));
            else
            {
                ReleaseAgentName(tab);
                UpdateStatus(label);
            }
        }

        /// <summary>
        /// Give up the tab's CA&lt;n&gt; / CP&lt;n&gt; / CX&lt;n&gt; name and its label once no session holds it - an aborted
        /// launch, or the assistant exiting (ticket 7792e3e0). Without this a dead tab keeps
        /// showing CA2, so the developer is sent to message an address nobody answers; once the
        /// broker reaps the row another IDE can take CA2, and two tabs show one name. UI thread
        /// only: it renames the tab strip, and ResolveUniqueAgentName reads AgentName there.
        /// </summary>
        private void ReleaseAgentName(TerminalTab tab)
        {
            // The chat is over: save it as Markdown (when that is turned on) BEFORE the session id is forgotten.
            // Reached when claude exits in the tab and when the tab is closed; the IDE closing is ShutdownService's.
            SaveEndedChat(tab);
            // No session runs here any more, so the Home tab may offer it for resume again (f9843525).
            tab.ClaudeSessionId = null;
            if (tab.AgentName == null) return;
            if (tab.BaseName != null)
                _tabManager.RenameTab(tab, ApplyBackendSuffix(tab.BaseName, tab.AssistantBackend));
            tab.AgentName = null;
        }

        /// <summary>
        /// Work With Open Solution: a new session (no arguments), the newest resumable one
        /// (<paramref name="resumeLast"/>), or the session <paramref name="resumeId"/> picked in the
        /// Home tab's drawer (ticket f9843525). A resume is re-checked here, just before the tab
        /// opens: the list may be minutes old, and the session may have been opened in another tab
        /// or deleted since.
        /// </summary>
        private void OnWorkWithSolution(string resumeId = null, bool resumeLast = false)
        {
            // Detect current solution from the IDE
            DetectFromIde();

            if (string.IsNullOrEmpty(_currentSlnPath) || !File.Exists(_currentSlnPath))
            {
                MessageBox.Show("No solution is currently open in the IDE.\nOpen a solution in Clarion first.",
                    "Work With Solution", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Services.ClaudeSessionInfo resume = null;
            if (resumeId != null || resumeLast)
            {
                string slnDir = Path.GetDirectoryName(_currentSlnPath);
                string root = Services.ClaudeSessionCatalog.DefaultProjectsRoot();
                var live = GetLiveClaudeSessionIds();
                // The button sends the id its tooltip names: one transcript read on the UI thread, and it
                // resumes exactly that session. Re-listed only when the page sent none, or that session can
                // no longer be resumed (opened in a tab, deleted) - then the newest one that still can.
                string shownId = resumeLast ? Services.ClaudeSessionCatalog.NormalizeId(resumeId) : null;
                if (shownId != null)
                    resume = Services.ClaudeSessionCatalog.TryGet(root, slnDir, shownId, live, DateTime.UtcNow,
                                                                   Services.ClaudeSessionCatalog.IsCaTabName);
                if (resumeLast && resume == null)
                {
                    // The drawer's size, not 1: List reads at most ReadBudgetFactor transcripts per wanted
                    // session (capped at MaxReads), so max 1 could miss a CA session behind MultiTerminal ones
                    // that the drawer, and the button's tooltip, did show (pipeline run 1, debugger).
                    var list = Services.ClaudeSessionCatalog.List(root, slnDir, live, DateTime.UtcNow, Math.Max(5, _homeSessionMax),
                                                                  Services.ClaudeSessionCatalog.IsCaTabName);
                    resume = list.Sessions.Count > 0 ? list.Sessions[0] : null;
                }
                else if (!resumeLast)
                {
                    resume = Services.ClaudeSessionCatalog.TryGet(root, slnDir, resumeId, live, DateTime.UtcNow,
                                                                   Services.ClaudeSessionCatalog.IsCaTabName);
                }
                if (resume == null)
                {
                    MessageBox.Show(resumeLast
                            ? "There is no earlier Claude Code session for this solution to resume."
                            : "That session can't be resumed now: it is open in another tab, or its transcript is gone.",
                        "Resume session", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    RefreshHomeSessions();
                    return;
                }
                // Written in the last 2 minutes: another terminal (another IDE, MultiTerminal) may be
                // running it, and two claude processes on one transcript corrupt it. Ask, don't just warn.
                if (resume.PossiblyOpenElsewhere &&
                    MessageBox.Show("This session was active in the last 2 minutes, so it may still be open in another " +
                                    "terminal or IDE. Resuming it there and here at once would mix the two conversations." +
                                    "\n\nResume it anyway?",
                                    "Resume session", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
            }

            // Open a terminal tab for the detected solution
            OpenSolutionInNewTab(_currentSlnPath, resume);
        }

        private void OnNewChat(object sender, EventArgs e)
        {
            // Always open a new terminal tab so the user doesn't lose existing work
            var renderer = new WebViewTerminalRenderer { Dock = DockStyle.Fill };
            var tab = _tabManager.CreateTerminalTab(null, renderer);
            // F4 (9e1bd280 live test): a New Chat tab's tools answer for the IDE's solution, so its label names it
            // - "CA1 · demoleg" from the start, and on every switch or close after (RetitleSolutionTabs). It used to
            // stay a plain "Terminal N", shown as bare "CA1", and was never retitled.
            tab.FollowsIdeSolution = true;
            string ideSln = null;
            try { ideSln = EditorService.GetOpenSolutionPath(); } catch { }
            RetitleFollowingTab(tab, ideSln);
            renderer.DataReceived += data => OnTabRendererDataReceived(tab, data);
            renderer.TerminalResized += (s, ev) => OnTabRendererResized(tab, ev);
            renderer.Initialized += (s, ev) => OnTabRendererInitialized(tab);

            _tabManager.ActivateTab(tab.Id);
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Writes the IDE briefing to &lt;workDir&gt;\.claude\CLAUDE.md when that is safe, and
        /// returns whether it did. The rules live in <see cref="Services.ClaudeMdDeployer"/>:
        /// never the user's global Claude config dir, never a CLAUDE.md the user wrote (GH #227 -
        /// New Chat's %USERPROFILE% fallback used to overwrite ~\.claude\CLAUDE.md).
        /// </summary>
        private bool DeployClaudeMd(string workDir)
        {
            try
            {
                string assemblyDir = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                string source = Path.Combine(assemblyDir, "Terminal", "clarion-assistant-prompt.md");

                var outcome = Services.ClaudeMdDeployer.Deploy(
                    source, workDir,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"));
                System.Diagnostics.Debug.WriteLine("[DeployClaudeMd] " + outcome + " for " + workDir);

                // Deploy statusLine config so Claude Code writes status data for this tab. Same
                // rules as CLAUDE.md: never in the user's config dir (so a New Chat in the profile
                // folder has no CA status line), and never over a file that isn't CA's own.
                if (!string.IsNullOrEmpty(workDir))
                    DeployStatusLineConfig(Path.Combine(workDir, ".claude"), assemblyDir);

                return Services.ClaudeMdDeployer.Delivered(outcome);
            }
            catch { return false; }
        }

        /// <summary>The shipped IDE briefing, or null if it cannot be read.</summary>
        private static string ReadClarionAssistantPrompt()
        {
            try
            {
                string assemblyDir = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                string source = Path.Combine(assemblyDir, "Terminal", "clarion-assistant-prompt.md");
                return File.Exists(source) ? File.ReadAllText(source) : null;
            }
            catch { return null; }
        }

        private void DeployStatusLineConfig(string claudeDir, string assemblyDir)
        {
            try
            {
                string scriptPath = Path.Combine(assemblyDir, "Terminal", "ca-statusline.js");
                if (!File.Exists(scriptPath)) return;

                // Resolve a concrete node.exe path. Standalone Claude Code installs bundle
                // node at ~/.claude/local/node.exe and have no system-wide `node` on PATH,
                // so a bare `node` command breaks the terminal for those users (issue #11).
                string nodeExe = ResolveNodeExe();
                if (nodeExe == null) return;

                string safeScript = scriptPath.Replace("\\", "/");
                string safeNode = nodeExe.Replace("\\", "/");
                string json = "{\"statusLine\":{\"type\":\"command\",\"command\":\"\\\"" + safeNode + "\\\" \\\"" + safeScript + "\\\"\"}}";
                // NO BOM. Claude Code reads this with node's fs.readFileSync + JSON.parse, which
                // does NOT strip a byte-order mark - it fails with "Invalid JSON: expected value at
                // line 1 column 1" and IGNORES THE WHOLE FILE. Since the file's only content is the
                // statusLine command, that meant the Clarion Assistant status line silently never
                // worked for anyone. We could not see it because File.ReadAllText strips BOMs, so
                // every round-trip on our side looked fine (ticket 9b9dbc7d). WriteStatusLineSettings
                // writes with Utf8NoBom, and only where GH #227's rules allow.
                var outcome = Services.ClaudeMdDeployer.WriteStatusLineSettings(
                    claudeDir, json,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"));
                System.Diagnostics.Debug.WriteLine("[DeployStatusLineConfig] " + outcome + " for " + claudeDir);
            }
            catch { }
        }

        private static string ResolveNodeExe()
        {
            try
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string bundled = Path.Combine(userProfile, ".claude", "local", "node.exe");
                if (File.Exists(bundled)) return bundled;
            }
            catch { }

            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                foreach (string dir in pathEnv.Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), "node.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
            }
            catch { }

            return null;
        }

        /// <summary>
        /// Appends host-controlled knowledge and session recap to CLAUDE.md.
        /// Reads from the addin's own SQLite database — no external dependencies.
        /// </summary>
        /// <summary>
        /// Builds the full system prompt injection file containing knowledge + session recap.
        /// Everything goes into the system prompt (invisible to the user).
        /// </summary>
        private string BuildSystemPromptInjection(string workDir, bool includeRecap = true)
        {
            var sb = new System.Text.StringBuilder();

            // 1. Knowledge entries
            if (_knowledgeService != null)
            {
                try
                {
                    string knowledge = _knowledgeService.GetInjectionMarkdown(15);
                    if (!string.IsNullOrEmpty(knowledge))
                    {
                        sb.AppendLine(knowledge);
                        sb.AppendLine();
                    }
                }
                catch { }
            }

            // 2. Session recap from JSONL (primary) or DB (fallback). Not for a resumed session.
            if (includeRecap) try
            {
                string recap = Services.KnowledgeService.GetSessionRecapFromJsonl(workDir, 10);
                if (string.IsNullOrEmpty(recap) && _knowledgeService != null)
                    recap = _knowledgeService.GetLastSessionSummary(workDir);

                if (!string.IsNullOrEmpty(recap))
                {
                    sb.AppendLine("# Last Session Recap");
                    sb.AppendLine("When the session starts, briefly greet the developer and summarize what you were working on last session in 1-2 sentences based on the recap below. Then ask what they'd like to work on.");
                    sb.AppendLine();
                    sb.AppendLine(recap);
                }
            }
            catch { }

            string result = sb.ToString().Trim();
            return result.Length > 5 ? result : null;
        }

        /// <summary>
        /// Builds a clean initial prompt — just a short greeting trigger.
        /// The actual context is in the system prompt file.
        /// </summary>
        private string BuildInitialPrompt(string workDir)
        {
            int hour = DateTime.Now.Hour;
            string[] timeGreetings;

            // The greetings live in ClaudeSessionCatalog, which must recognise them so a
            // resumable session's summary is the developer's first prompt, not this one (f9843525).
            if (hour < 12)
                timeGreetings = Services.ClaudeSessionCatalog.TimeGreetingsMorning;
            else if (hour < 17)
                timeGreetings = Services.ClaudeSessionCatalog.TimeGreetingsAfternoon;
            else
                timeGreetings = Services.ClaudeSessionCatalog.TimeGreetingsEvening;

            string[] funGreetings = Services.ClaudeSessionCatalog.FunGreetings;

            // Combine time-based and fun greetings, pick one randomly
            var all = new System.Collections.Generic.List<string>();
            all.AddRange(timeGreetings);
            all.AddRange(funGreetings);

            var rng = new Random();
            string greeting = all[rng.Next(all.Count)];

            return greeting;
        }

        private string FindPowerShell(bool requirePwsh = false)
        {
            // Clarion loads this addin as an x86 process, so SpecialFolder.ProgramFiles can
            // resolve to "C:\Program Files (x86)" even when pwsh is installed in the 64-bit path.
            // Check both standard locations and then fall back to PATH resolution.
            var candidates = new System.Collections.Generic.List<string>();

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(programFiles))
                candidates.Add(Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe"));

            string programW6432 = Environment.GetEnvironmentVariable("ProgramW6432");
            if (!string.IsNullOrEmpty(programW6432))
                candidates.Add(Path.Combine(programW6432, "PowerShell", "7", "pwsh.exe"));

            string programFilesEnv = Environment.GetEnvironmentVariable("ProgramFiles");
            if (!string.IsNullOrEmpty(programFilesEnv))
                candidates.Add(Path.Combine(programFilesEnv, "PowerShell", "7", "pwsh.exe"));

            foreach (string candidate in candidates)
            {
                if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                    return candidate;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "where",
                    Arguments = "pwsh",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    string output = proc.StandardOutput.ReadLine();
                    proc.WaitForExit(3000);
                    if (!string.IsNullOrEmpty(output) && File.Exists(output))
                        return output;
                }
            }
            catch { }

            return requirePwsh ? null : "powershell.exe";
        }

        private static string GetCopilotHomeDir()
        {
            // Shared across all tabs — the mcp-config.json and instructions/AGENTS.md
            // we write here are launch-identical per-tab, so an earlier per-tab layout
            // just accumulated orphan directories. Keep it flat.
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ClarionAssistant", "copilot");
            if (!Directory.Exists(root)) Directory.CreateDirectory(root);

            // One-shot cleanup of the legacy per-tab layout. Best-effort; ignore
            // failures (another process might be using a dir, or ACLs might
            // block removal — not worth blocking the launch over).
            try
            {
                foreach (string legacy in Directory.GetDirectories(root, "tab-*"))
                {
                    try { Directory.Delete(legacy, recursive: true); }
                    catch { }
                }
            }
            catch { }

            return root;
        }

        private static string DeployCopilotInstructions(string copilotHome)
        {
            try
            {
                // Single source of truth: clarion-assistant-prompt.md is the
                // authoritative IDE / MCP / tool-usage instructions shared by both
                // backends. Claude reads it directly via --append-system-prompt-file;
                // Copilot expects an AGENTS.md file inside its instructions dir, so
                // we copy-rename at deploy time.
                string assemblyDir = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                string source = Path.Combine(assemblyDir, "Terminal", "clarion-assistant-prompt.md");
                if (!File.Exists(source)) return null;

                string instrDir = Path.Combine(copilotHome, "instructions");
                if (!Directory.Exists(instrDir)) Directory.CreateDirectory(instrDir);

                string dest = Path.Combine(instrDir, "AGENTS.md");
                File.Copy(source, dest, true);
                return instrDir;
            }
            catch { }
            return null;
        }

        // GH #214: shared marketplace, then the active profile, then the newest cached version.
        private static string GetClarionAssistantPluginPath()
        {
            return ClaudePluginLocator.FindClarionAssistantPlugin();
        }


        private void UpdateStatus(string text)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => UpdateStatus(text))); return; }
            string css = "";
            if (text.Contains("port")) css = "connected";
            else if (text.Contains("failed") || text.Contains("exited")) css = "error";
            _header.SetStatus(text, css);
        }

        #endregion

        /// <summary>Dispose every live AssistantChatControl on the UI thread before native IDE teardown.
        /// Called from ShutdownService.Terminate(). Disposing the control tears down its WebView2s
        /// (_header/HUD, _homeView) and tab content. Idempotent + exception-swallowing per instance.</summary>
        public static void DisposeAllForShutdown()
        {
            List<AssistantChatControl> snapshot;
            lock (_instances) { snapshot = new List<AssistantChatControl>(_instances); }
            foreach (var inst in snapshot)
            {
                try { inst.Dispose(); } catch { }
            }
        }

        protected override void Dispose(bool disposing)
        {
            lock (_instances) { _instances.Remove(this); }
            if (disposing)
            {
                // NO MultiTerminal disconnect here, or on tab close or process exit (ticket b24bcaf4,
                // retiring 9a0ce0de's). The broker's disconnect is keyed by NAME and takes the first
                // row with that name, so with two IDEs holding the same CA-<slug> one tab's exit tore
                // down the other's registration and wiped its messaging credentials. Release now
                // belongs to MultiTerminal: the plugin's SessionEnd on a clean exit, and the ownerPid
                // liveness reaper for a kill - the ordinary way a CA tab dies - which targets the
                // exact row and re-checks its owner.
                // Close timing (4d63b995): one line before each step, so the gaps show where the time goes.
                Services.ShutdownLog.Close("pad dispose: tabs");
                if (_tabManager != null) _tabManager.Dispose();
                Services.ShutdownLog.Close("pad dispose: mcp server");
                if (_mcpServer != null) _mcpServer.Dispose();
                Services.ShutdownLog.Close("pad dispose: knowledge service");
                if (_knowledgeService != null) _knowledgeService.Dispose();
                Services.ShutdownLog.Close("pad dispose: timers and diagnostics form");
                if (_lspUiTimer != null) { _lspUiTimer.Stop(); _lspUiTimer.Dispose(); }
                if (_diagForm != null) { try { _diagForm.Close(); _diagForm.Dispose(); } catch { } }
                if (_instanceStateTimer != null) { _instanceStateTimer.Stop(); _instanceStateTimer.Dispose(); }
                UnhookIdeVersionChanges();
                if (_statusLineTimer != null) { _statusLineTimer.Stop(); _statusLineTimer.Dispose(); }
                Services.ShutdownLog.Close("pad dispose: instance coordination");
                if (_instanceCoord != null) _instanceCoord.Dispose();
                Services.ShutdownLog.Close("pad dispose: home view");
                if (_homeView != null) _homeView.Dispose();
                Services.ShutdownLog.Close("pad dispose: schema view" + (_schemaView != null ? "" : " (never created)"));
                if (_schemaView != null) { _schemaView.Dispose(); _schemaView = null; }
                Services.ShutdownLog.Close("pad dispose: header");
                if (_header != null) _header.Dispose();
                Services.ShutdownLog.Close("pad dispose: done");
            }
            base.Dispose(disposing);
        }

        // ---------------------------------------------------------------------------------
        // IWorkspaceContext / IUiDispatcher  (ticket d051fbd1)
        //
        // The seam that lets McpToolRegistry compile outside the addin. Everything below is a
        // thin forward to members this class already had; nothing new is computed here, and
        // the addin behaves exactly as before. The value is on the OTHER side of the
        // interface, where a standalone host supplies these from CLI args / cwd / config
        // instead of from a running IDE.
        // ---------------------------------------------------------------------------------

        /// <summary>
        /// IWorkspaceContext: the solution the HOST believes is open. Forwards to the static
        /// EditorService.GetOpenSolutionPath() the build tools used to call directly. Kept
        /// distinct from CurrentSolutionPath because those tools deliberately preferred the
        /// IDE's answer and fell back to ours - collapsing the two would change which
        /// solution they build.
        /// </summary>
        string Services.IWorkspaceContext.GetHostOpenSolutionPath()
        {
            try { return Services.EditorService.GetOpenSolutionPath(); }
            catch { return null; }
        }

        /// <summary>IWorkspaceContext: root of the Clarion installation.</summary>
        string Services.IWorkspaceContext.GetClarionInstallPath()
        {
            try { return Services.EditorService.GetClarionInstallPath(); }
            catch { return null; }
        }

        /// <summary>IUiDispatcher: inside the IDE there is always a real UI thread.</summary>
        bool Services.IUiDispatcher.HasUiThread { get { return true; } }

        /// <summary>
        /// IUiDispatcher: marshal to the control, as the registry did directly before.
        /// IsHandleCreated is checked because BeginInvoke throws if the handle is not up yet -
        /// reachable during startup and shutdown, and a throw here would surface as a tool
        /// failing for reasons that have nothing to do with the tool.
        /// </summary>
        void Services.IUiDispatcher.BeginInvokeOnUi(Action action)
        {
            if (action == null) return;
            if (IsHandleCreated && !IsDisposed)
            {
                try { BeginInvoke(action); return; }
                catch (System.ComponentModel.InvalidAsynchronousStateException) { }
                catch (ObjectDisposedException) { }
            }
            // No handle (or it died under us): running inline is better than dropping the work.
            action();
        }
    }

}
