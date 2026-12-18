# HeaderTabs.SourceScan.ps1 - 82938fc7: the host side of the CA pane header's tabs.
#
# header-tabs.test.js drives header.html; this checks the C# it talks to, which cannot run outside the IDE.
#
# H1  fixed height: no Splitter / OnSplitterMoved / "Header.Height" in AssistantChatControl, no dead tab-bar
#     plumbing (SyncTabBarToHeader, HeaderWebView.SetTabs / SetActiveTab / TabDescriptor), and the header's
#     height comes from its FullCss / StripCss heights (measured, falling back to the CssFullHeight /
#     CssStripHeight constants), not a literal.
# H2  ONE solution-level panel: no AttachSchemaSourcesView, no TerminalTab.SchemaSourcesView, exactly one
#     `new SchemaSourcesView(`, disposed in Dispose, theme not applied per tab.
# H3  every method that assigns _currentSlnPath then calls RefreshSolutionSettings() or LoadSolutionHistory(),
#     LoadSolutionHistory itself calls RefreshSolutionSettings(), and OnSolutionChanged (the IDE switched
#     solution; d4e941e3 retired the header dropdown that used to drive it) goes through DetectFromIde().
# H4  OnSchemaSourcesReady runs once: wired only to the view's Ready event; no "schemaSourcesReady" case.
# H5  worker-thread results (HandleIndexSource, HandleTestConnection) go through PostToSchemaView, which
#     checks IsDisposed; the modal still grows the panel to 580 and restores the pane height.
# H6  LSP diagnostics bar never visible: no toggleDiagBar / OnToggleDiagnosticsBar, no `Visible = true` in
#     LspStatusBar.cs, nothing sets _lspStatusBar.Visible, and it is created hidden.
# H7  copy: the "copySolutionPath" case passes no page data, and the handler copies _currentSlnPath with
#     Clipboard.SetText inside a try.
# H8  RED: the "openRedFile" case passes no page data; the handler reads _redFileService.RedFilePath, is
#     gated on RedFileOpenable (which excludes "warning"), and opens it through IdeUi.DeferWithMainFormActivated,
#     which activates the workbench window INSIDE a BeginInvoke before running the work.
# H9  no cross-solution writes (pipeline run 1, P1): the modal (SetGlobalSources) and the repo fields
#     (setSolutionRepo) are stamped with the solution they were drawn for; HandleApplySelection and
#     HandleSetSolutionRepo check IsStaleSolutionAction BEFORE any link/unlink/SetSolutionRepo write and
#     return after re-sending the view and a staleRefused note; the check needs BOTH the echoed solution and
#     generation to match (SolutionStamp - run 2 R1, the A->B->A case; tests\SolutionStamp.Test.cs covers its
#     semantics); an actual solution change advances the generation and redraws an open modal.
# H10 P2: ONE activate-then-defer helper (IdeUi) used by OnOpenRedFile and ModernDataPad.DeferExplorer, with
#     no inline copy left; the panel shares the header's zoom key (no "schemaSources" key); the modal height
#     is scaled by zoom and DPI; both views re-apply their height on a DPI change; one light background
#     (#eff1f5) in both pages and both host BackColors.
# H11 GH #234 (panes clipped at some Windows scaling): header.html posts its measured "headerSize" and
#     schema-sources.html its "contentSize"; the views handle them without forwarding them to the host's
#     action handler; the header's ToPixels applies the learned _scaleCorrection, which the host passes to
#     the panel; the panel grows to its content (ApplyPaneHeight, capped at MAX_PANE_HEIGHT).
# H12 GH #339 (collapse): while collapsed the header is the title row's height; the saved state is restored
#     before the page loads and sent once it has; the page's headerCollapsed updates the header, then the host
#     hides or restores the panel and saves the setting; the panel is never shown while collapsed.
#
# PROVES IT CAN FAIL: after the real scan passes, the same scan runs on temp copies with one planted
# mutation each (listed at the bottom); every one must go red.
#
# Exit: 0 pass, 1 fail, 2 could-not-run.

param(
    [string]$Chat = (Join-Path $PSScriptRoot '..\AssistantChatControl.cs'),
    [string]$Header = (Join-Path $PSScriptRoot '..\Terminal\HeaderWebView.cs'),
    [string]$Schema = (Join-Path $PSScriptRoot '..\Terminal\SchemaSourcesView.cs'),
    [string]$Tab = (Join-Path $PSScriptRoot '..\Terminal\TerminalTab.cs'),
    [string]$Bar = (Join-Path $PSScriptRoot '..\Terminal\LspStatusBar.cs'),
    [string]$Ide = (Join-Path $PSScriptRoot '..\Terminal\IdeUi.cs'),
    [string]$DataPad = (Join-Path $PSScriptRoot '..\Terminal\ModernDataPad.cs'),
    [string]$HdrHtml = (Join-Path $PSScriptRoot '..\Terminal\header.html'),
    [string]$SsHtml = (Join-Path $PSScriptRoot '..\Terminal\schema-sources.html')
)

$ErrorActionPreference = 'Stop'
foreach ($f in $Chat, $Header, $Schema, $Tab, $Bar, $Ide, $DataPad, $HdrHtml, $SsHtml) {
    if (-not (Test-Path $f)) { Write-Host "COULD NOT RUN: missing $f" -ForegroundColor Red; exit 2 }
}

# The text from $start's opening brace to its matching close brace (brace counting; the bodies scanned
# here hold no unbalanced braces inside strings).
function Get-BodyAt([string]$src, [int]$start) {
    $open = $src.IndexOf('{', $start)
    if ($open -lt 0) { return $null }
    $depth = 0
    for ($j = $open; $j -lt $src.Length; $j++) {
        if ($src[$j] -eq '{') { $depth++ }
        elseif ($src[$j] -eq '}') { $depth--; if ($depth -eq 0) { return $src.Substring($start, $j - $start + 1) } }
    }
    return $null
}
function Get-Body([string]$src, [string]$signature) {
    $i = $src.IndexOf($signature, [StringComparison]::Ordinal)
    if ($i -lt 0) { return $null }
    return Get-BodyAt $src $i
}
# The method that encloses $pos: its name and the text from $pos to the end of its body.
function Get-EnclosingMethod([string]$src, [int]$pos) {
    $before = $src.Substring(0, $pos)
    $m = [regex]::Matches($before, '(?m)^\s*(?:public|private|protected|internal)[^\r\n(=]*\s(\w+)\s*\(')
    if ($m.Count -eq 0) { return $null }
    $last = $m[$m.Count - 1]
    $body = Get-BodyAt $src $last.Index
    if (-not $body -or ($last.Index + $body.Length) -le $pos) { return $null }
    return @{ Name = $last.Groups[1].Value; Rest = $src.Substring($pos, $last.Index + $body.Length - $pos) }
}

function Invoke-Scan($p) {
    $fails = New-Object System.Collections.Generic.List[string]
    $chat = [IO.File]::ReadAllText($p.Chat); $hdr = [IO.File]::ReadAllText($p.Header)
    $sv = [IO.File]::ReadAllText($p.Schema); $tab = [IO.File]::ReadAllText($p.Tab); $bar = [IO.File]::ReadAllText($p.Bar)
    $ide = [IO.File]::ReadAllText($p.Ide); $pad = [IO.File]::ReadAllText($p.DataPad)
    $hh = [IO.File]::ReadAllText($p.HdrHtml); $sh = [IO.File]::ReadAllText($p.SsHtml)

    # H1
    foreach ($bad in @('Splitter', 'OnSplitterMoved', 'SyncTabBarToHeader')) {
        if ($chat.Contains($bad)) { $fails.Add("H1 AssistantChatControl still has $bad") }
    }
    if ($chat -match '(Get|Set)\("Header\.Height"') { $fails.Add('H1 AssistantChatControl still reads or saves the Header.Height setting') }
    foreach ($bad in @('SetTabs(', 'SetActiveTab(', 'TabDescriptor')) {
        if ($hdr.Contains($bad)) { $fails.Add("H1 HeaderWebView still has $bad") }
    }
    if ($hdr -notmatch 'public const int CssFullHeight = \d+;' -or $hdr -notmatch 'public const int CssStripHeight = \d+;') {
        $fails.Add('H1 HeaderWebView has no CssFullHeight / CssStripHeight constants')
    }
    if ($hdr -match '(?m)^\s*Height\s*=\s*\d+\s*;') { $fails.Add('H1 HeaderWebView sets a literal Height') }
    $apply = Get-Body $hdr 'private void ApplyHeight('
    if (-not $apply -or -not $apply.Contains('ToPixels(_activeTab == "solution" ? FullCss : StripCss)')) {
        $fails.Add('H1 ApplyHeight does not size from FullCss / StripCss')
    }
    if ($hdr -notmatch 'private int StripCss \{[^}]*: CssStripHeight; \}' -or $hdr -notmatch 'private int FullCss \{[^}]*: CssFullHeight; \}') {
        $fails.Add('H1 StripCss / FullCss do not fall back to the constants')
    }

    # H2
    if ($chat.Contains('AttachSchemaSourcesView')) { $fails.Add('H2 AttachSchemaSourcesView is back') }
    if ($chat -match '\.SchemaSourcesView\b' -or $tab.Contains('SchemaSourcesView')) { $fails.Add('H2 a per-tab SchemaSourcesView is back') }
    $news = ([regex]::Matches($chat, 'new SchemaSourcesView\b')).Count
    if ($news -ne 1) { $fails.Add("H2 expected exactly one new SchemaSourcesView, found $news") }
    $disp = Get-Body $chat 'protected override void Dispose(bool disposing)'
    if (-not $disp -or -not $disp.Contains('_schemaView.Dispose()')) { $fails.Add('H2 Dispose does not dispose _schemaView') }
    $theme = Get-Body $chat 'private void OnThemeChanged('
    if (-not $theme -or ([regex]::Matches($theme, '_schemaView\.SetTheme')).Count -ne 1) { $fails.Add('H2 OnThemeChanged does not theme the panel exactly once') }

    # H3
    $assigns = [regex]::Matches($chat, '_currentSlnPath\s*=\s*[^=]')
    if ($assigns.Count -eq 0) { $fails.Add('H3 found no _currentSlnPath assignments (scan broken?)') }
    foreach ($a in $assigns) {
        $m = Get-EnclosingMethod $chat $a.Index
        if (-not $m) { $fails.Add('H3 could not find the method around a _currentSlnPath assignment'); continue }
        if (-not ($m.Rest.Contains('RefreshSolutionSettings();') -or $m.Rest.Contains('LoadSolutionHistory();'))) {
            $fails.Add('H3 ' + $m.Name + ' changes _currentSlnPath without RefreshSolutionSettings / LoadSolutionHistory after it')
        }
    }
    $lsh = Get-Body $chat 'private void LoadSolutionHistory('
    if (-not $lsh -or -not $lsh.Contains('RefreshSolutionSettings();')) { $fails.Add('H3 LoadSolutionHistory does not call RefreshSolutionSettings()') }
    $osc = Get-Body $chat 'private void OnSolutionChanged('
    if (-not $osc -or -not $osc.Contains('DetectFromIde();')) { $fails.Add('H3 OnSolutionChanged does not go through DetectFromIde()') }
    $refresh = Get-Body $chat 'private void RefreshSolutionSettings('
    if (-not $refresh -or -not $refresh.Contains('SendSchemaSources();') -or -not $refresh.Contains('SendRepoData();')) {
        $fails.Add('H3 RefreshSolutionSettings does not send both the sources and the repo data')
    }
    $sss = Get-Body $chat 'private void SendSchemaSources('
    if (-not $sss -or -not $sss.Contains('_currentSlnPath') -or -not $sss.Contains('SetSchemaCount(')) {
        $fails.Add('H3 SendSchemaSources is not keyed on _currentSlnPath or does not send the badge count')
    }

    # H4
    if (([regex]::Matches($chat, 'Ready \+= OnSchemaSourcesReady')).Count -ne 1) { $fails.Add('H4 OnSchemaSourcesReady is not wired exactly once') }
    if ($chat.Contains('case "schemaSourcesReady"')) { $fails.Add('H4 the page''s schemaSourcesReady post still runs OnSchemaSourcesReady (twice)') }

    # H5
    foreach ($sig in @('private void HandleIndexSource(', 'private void HandleTestConnection(')) {
        $b = Get-Body $chat $sig
        if (-not $b -or -not $b.Contains('PostToSchemaView(') -or $b -match '\btab\.') { $fails.Add("H5 $sig does not post through PostToSchemaView") }
    }
    $post = Get-Body $chat 'private void PostToSchemaView('
    if (-not $post -or -not $post.Contains('IsDisposed')) { $fails.Add('H5 PostToSchemaView is not guarded against disposal') }
    if ($sv -notmatch 'MODAL_HEIGHT = 580;') { $fails.Add('H5 the Manage Sources modal height is not 580') }
    if ($sv -notmatch '"modalOpened"\)\s*\{[^}]*Height = ModalPixelHeight;') { $fails.Add('H5 modalOpened does not grow to the scaled modal height') }
    if ($sv -notmatch '"modalClosed"\)\s*\{[^}]*ApplyPaneHeight\(\);') { $fails.Add('H5 modalClosed does not restore the pane height') }

    # H6
    foreach ($bad in @('toggleDiagBar', 'OnToggleDiagnosticsBar')) { if ($chat.Contains($bad)) { $fails.Add("H6 $bad is back") } }
    if ($bar -match 'Visible\s*=\s*true') { $fails.Add('H6 LspStatusBar.cs sets Visible = true') }
    if ($chat -match '_lspStatusBar\s*\.\s*(Visible\s*=|Show\s*\()') { $fails.Add('H6 AssistantChatControl shows _lspStatusBar') }
    if ($chat -notmatch 'new Terminal\.LspStatusBar \{ Visible = false \}') { $fails.Add('H6 _lspStatusBar is not created hidden') }

    # H7
    if ($chat -notmatch 'case "copySolutionPath": OnCopySolutionPath\(\); break;') { $fails.Add('H7 copySolutionPath case missing or passes page data') }
    $copy = Get-Body $chat 'private void OnCopySolutionPath('
    if (-not $copy -or $copy -notmatch 'string path = _currentSlnPath;' -or $copy -notmatch 'try \{ Clipboard\.SetText\(path\);') {
        $fails.Add('H7 OnCopySolutionPath does not copy _currentSlnPath with Clipboard.SetText in a try')
    }

    # H8
    if ($chat -notmatch 'case "openRedFile": OnOpenRedFile\(\); break;') { $fails.Add('H8 openRedFile case missing or passes page data') }
    $red = Get-Body $chat 'private void OnOpenRedFile('
    if (-not $red) { $fails.Add('H8 OnOpenRedFile not found') }
    else {
        if (-not $red.Contains('if (!RedFileOpenable) return;')) { $fails.Add('H8 OnOpenRedFile is not gated on RedFileOpenable') }
        if ($red -notmatch 'string path = _redFileService\.RedFilePath;') { $fails.Add('H8 OnOpenRedFile does not use _redFileService.RedFilePath') }
        if ($red -notmatch 'IdeUi\.DeferWithMainFormActivated\(this, \(\) => _editorService\.OpenFileOnly\(path\)') {
            $fails.Add('H8 OnOpenRedFile does not open the .red through IdeUi.DeferWithMainFormActivated')
        }
    }
    $defer = Get-Body $ide 'public static void DeferWithMainFormActivated('
    if (-not $defer) { $fails.Add('H10 IdeUi.DeferWithMainFormActivated not found') }
    else {
        $bi = $defer.IndexOf('owner.BeginInvoke(', [StringComparison]::Ordinal)
        $act = $defer.IndexOf('.Activate()', [StringComparison]::Ordinal)
        $run = $defer.IndexOf('Run(work, logTag);', $([Math]::Max($act, 0)), [StringComparison]::Ordinal)
        if ($bi -lt 0 -or $act -lt $bi -or $run -lt $act) { $fails.Add('H10 IdeUi does not run the work inside BeginInvoke after activating the main window') }
    }

    # H9
    if ($sv -notmatch 'public void SetGlobalSources\(string jsonArray, string linkedIdsJson, string slnPath, long gen\)' -or $sv -notmatch '\\"sln\\":' -or $sv -notmatch '\\"gen\\":" \+ gen') {
        $fails.Add('H9 setGlobalSources is not stamped with the solution and generation')
    }
    $gs = Get-Body $chat 'private void SendGlobalSourcesToModal('
    if (-not $gs -or -not $gs.Contains('SetGlobalSources(sb.ToString(), idSb.ToString(), slnPath, _solutionStamp.Gen)')) { $fails.Add('H9 SendGlobalSourcesToModal does not stamp slnPath and the generation') }
    $rd = Get-Body $chat 'private void SendRepoData('
    if (-not $rd -or -not $rd.Contains('\"sln\":\"" + EscJson(slnPath)') -or -not $rd.Contains('\"gen\":" + _solutionStamp.Gen')) { $fails.Add('H9 SendRepoData does not stamp the solution and generation into setSolutionRepo') }
    foreach ($w in @(@{ Sig = 'private void HandleApplySelection('; Act = 'applySourceSelection'; Writes = @('LinkSourceToSolution(', 'UnlinkSourceFromSolution(') },
                     @{ Sig = 'private void HandleSetSolutionRepo('; Act = 'setSolutionRepo'; Writes = @('SetSolutionRepo(slnPath') })) {
        $b = Get-Body $chat $w.Sig
        if (-not $b) { $fails.Add("H9 $($w.Sig) not found"); continue }
        $chk = $b.IndexOf('if (IsStaleSolutionAction("' + $w.Act + '"', [StringComparison]::Ordinal)
        if ($chk -lt 0) { $fails.Add("H9 $($w.Sig) does not check IsStaleSolutionAction"); continue }
        $blk = Get-BodyAt $b $chk
        if (-not $blk -or -not $blk.Contains('return;')) { $fails.Add("H9 $($w.Sig) does not return on a stale solution") }
        if (-not $blk -or -not $blk.Contains('SendStaleRefused();')) { $fails.Add("H9 $($w.Sig) refuses silently (no staleRefused note)") }
        foreach ($wr in $w.Writes) {
            $wi = $b.IndexOf($wr, [StringComparison]::Ordinal)
            if ($wi -lt 0) { $fails.Add("H9 $($w.Sig) has no $wr (scan broken?)") }
            elseif ($wi -lt $chk) { $fails.Add("H9 $($w.Sig) writes ($wr) before the stale check") }
        }
    }
    $stale = Get-Body $chat 'private bool IsStaleSolutionAction('
    if (-not $stale -or -not $stale.Contains('_solutionStamp.Matches(shownSln, shownGen, _currentSlnPath)') -or -not $stale.Contains('TryGetValue("gen"') -or -not $stale.Contains('[schema] stale action=')) {
        $fails.Add('H9 IsStaleSolutionAction does not require the echoed solution AND generation, or does not log')
    }
    $note = Get-Body $chat 'private void SendStaleRefused('
    if (-not $note -or -not $note.Contains('staleRefused')) { $fails.Add('H9 SendStaleRefused does not send staleRefused') }
    $rs = Get-Body $chat 'private void RefreshSolutionSettings('
    if (-not $rs -or $rs -notmatch '_schemaView\.ModalOpen\) SendGlobalSourcesToModal\(\);') { $fails.Add('H9 a solution change does not redraw an open modal') }
    if (-not $rs -or -not $rs.Contains('_solutionStamp.Advance();')) { $fails.Add('H9 a solution change does not advance the generation') }

    # H10
    if (-not $pad.Contains('IdeUi.DeferWithMainFormActivated(_panel, work,')) { $fails.Add('H10 ModernDataPad.DeferExplorer does not use IdeUi') }
    foreach ($src in @(@{ N = 'AssistantChatControl'; T = $chat }, @{ N = 'ModernDataPad.DeferExplorer'; T = (Get-Body $pad 'private void DeferExplorer(') })) {
        if ($src.T -and $src.N -ne 'AssistantChatControl' -and $src.T.Contains('.Activate()')) { $fails.Add("H10 $($src.N) still has its own activate-then-defer copy") }
    }
    if ((Get-Body $chat 'private void OnOpenRedFile(') -match 'WorkbenchSingleton') { $fails.Add('H10 OnOpenRedFile still has its own activate-then-defer copy') }
    if ($sv.Contains('"schemaSources"')) { $fails.Add('H10 the panel still has its own "schemaSources" zoom key') }
    if (([regex]::Matches($sv, 'GetZoom\(HeaderWebView\.ZoomKey\)')).Count -ne 1) { $fails.Add('H10 the panel does not load the header''s zoom') }
    if ($sv -notmatch 'MODAL_HEIGHT \* ZoomFactor \* DeviceDpi / 96\.0') { $fails.Add('H10 the modal height is not scaled by zoom and DPI') }
    $hdpi = Get-Body $hdr 'protected override void OnDpiChangedAfterParent('
    if (-not $hdpi -or -not $hdpi.Contains('ApplyHeight();')) { $fails.Add('H10 the header does not re-apply its height on a DPI change') }
    if (-not (Get-Body $sv 'protected override void OnDpiChangedAfterParent(')) { $fails.Add('H10 the panel does not re-apply the modal height on a DPI change') }
    if ($hh -notmatch 'body\.light \{ background: #eff1f5;' -or $sh -notmatch 'body\.light \{ background: #eff1f5;') { $fails.Add('H10 the two pages do not share the light background #eff1f5') }
    foreach ($h in @(@{ N = 'HeaderWebView'; T = $hdr }, @{ N = 'SchemaSourcesView'; T = $sv })) {
        if ($h.T -notmatch 'Color\.FromArgb\(239, 241, 245\)') { $fails.Add("H10 $($h.N) light BackColor is not #eff1f5") }
    }
    $openable = Get-Body $chat 'private bool RedFileOpenable'
    if (-not $openable -or -not $openable.Contains('_redFileCss != "warning"')) { $fails.Add('H8 RedFileOpenable does not exclude the warning state') }

    # H11
    if (-not $hh.Contains("send('headerSize'") -or -not $hh.Contains('new ResizeObserver(reportSize)')) { $fails.Add('H11 header.html does not report its measured size') }
    if (-not $sh.Contains("send('contentSize'") -or -not $sh.Contains('new ResizeObserver(reportSize)')) { $fails.Add('H11 schema-sources.html does not report its content size') }
    if (-not $hdr.Contains('if (action == "headerSize") { OnHeaderSize(data); return; }')) { $fails.Add('H11 HeaderWebView does not consume headerSize') }
    if (-not $sv.Contains('if (action == "contentSize") { OnContentSize(data); return; }')) { $fails.Add('H11 SchemaSourcesView does not consume contentSize') }
    $tp = Get-Body $hdr 'private int ToPixels('
    if (-not $tp -or -not $tp.Contains('* _scaleCorrection')) { $fails.Add('H11 ToPixels ignores the measured scale correction') }
    $ohs = Get-Body $hdr 'private void OnHeaderSize('
    if (-not $ohs -or -not $ohs.Contains('_scaleCorrection = correction;') -or -not $ohs.Contains('ApplyHeight();')) { $fails.Add('H11 OnHeaderSize does not learn the scale and re-apply the height') }
    if (([regex]::Matches($chat, '_schemaView\.ScaleCorrection = _header\.ScaleCorrection;|ScaleCorrection = _header\.ScaleCorrection,')).Count -ne 2) { $fails.Add('H11 the host does not pass the header''s scale correction to the panel (created and on LayoutChanged)') }
    $app = Get-Body $sv 'private void ApplyPaneHeight('
    if (-not $app -or -not $app.Contains('Math.Max(_paneHeight, Math.Min(_contentPixelHeight, max))') -or -not $app.Contains('MAX_PANE_HEIGHT')) { $fails.Add('H11 the panel does not grow to its content up to the cap') }

    # H12
    if (-not $apply -or -not $apply.Contains('if (_collapsed) Height = ToPixels(TitleCss);')) { $fails.Add('H12 ApplyHeight does not size the collapsed header to the title row') }
    if ($hdr -notmatch 'private int TitleCss \{[^}]*: CssTitleHeight; \}') { $fails.Add('H12 TitleCss does not fall back to the constant') }
    if (-not $hdr.Contains('if (action == "headerCollapsed") Collapsed = data == "true";')) { $fails.Add('H12 HeaderWebView does not follow the page''s headerCollapsed') }
    if (-not $chat.Contains('_header.Collapsed = string.Equals(_settings.Get(HeaderCollapsedKey), "true"')) { $fails.Add('H12 the saved collapsed state is not restored') }
    $ready = Get-Body $chat 'private void OnHeaderReady('
    if (-not $ready -or -not $ready.Contains('_header.SendCollapsed();')) { $fails.Add('H12 the page is not told the saved collapsed state') }
    if (-not $chat.Contains('case "headerCollapsed": OnHeaderCollapsed(); break;')) { $fails.Add('H12 headerCollapsed is not handled') }
    $ohc = Get-Body $chat 'private void OnHeaderCollapsed('
    if (-not $ohc -or -not $ohc.Contains('OnHeaderTab(_header.ActiveTab);') -or -not $ohc.Contains('_settings.Set(HeaderCollapsedKey, _header.Collapsed ? "true" : "false");')) { $fails.Add('H12 OnHeaderCollapsed does not update the panel and save the state') }
    $oht = Get-Body $chat 'private void OnHeaderTab('
    if (-not $oht -or -not $oht.Contains('_schemaView.Visible = show && !_header.Collapsed;')) { $fails.Add('H12 the panel can show while the header is collapsed') }

    return , $fails
}

$paths = @{ Chat = $Chat; Header = $Header; Schema = $Schema; Tab = $Tab; Bar = $Bar; Ide = $Ide; DataPad = $DataPad; HdrHtml = $HdrHtml; SsHtml = $SsHtml }
$real = Invoke-Scan $paths
if ($real.Count -gt 0) {
    Write-Host "FAIL - the real sources:" -ForegroundColor Red
    $real | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    exit 1
}
Write-Host "  PASS  H1-H12 on the real sources (measured height, one panel, solution-change refresh, ready once, disposal-guarded posts, hidden LSP bar, copy + RED intents, no cross-solution writes, shared defer helper, one zoom, DPI, one light background, fit-to-content panes, collapse)"

# ---- prove the scan can fail ----
$tmp = Join-Path $env:TEMP ("ca-headerscan-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $tmp | Out-Null
$proofFailed = $false
function Test-Mutation([string]$label, [string]$which, [string]$find, [string]$replace) {
    $p = $paths.Clone()
    $src = [IO.File]::ReadAllText($p[$which])
    if (-not $src.Contains($find)) { Write-Host "  FAIL  proof '$label': mutation anchor not found" -ForegroundColor Red; $script:proofFailed = $true; return }
    $mut = Join-Path $tmp ($which + [IO.Path]::GetExtension($p[$which]))
    [IO.File]::WriteAllText($mut, $src.Replace($find, $replace))
    $p[$which] = $mut
    $r = Invoke-Scan $p
    if ($r.Count -gt 0) { Write-Host "  PASS  proof '$label' goes red: $($r[0])" }
    else { Write-Host "  FAIL  proof '$label' stayed green" -ForegroundColor Red; $script:proofFailed = $true }
}
try {
    Test-Mutation 'splitter field restored' 'Chat' 'private HeaderWebView _header;' 'private HeaderWebView _header; private Splitter _splitter;'
    Test-Mutation 'saved header height restored' 'Chat' '_header.HeaderReady += OnHeaderReady;' '_header.HeaderReady += OnHeaderReady; string heightStr = _settings.Get("Header.Height");'
    Test-Mutation 'header height back to a literal' 'Header' 'Height = ToPixels(CssFullHeight);' 'Height = 110;'
    Test-Mutation 'per-tab SchemaSourcesView property restored' 'Tab' 'public string StartupCommand { get; set; }' 'public string StartupCommand { get; set; } public SchemaSourcesView SchemaSourcesView { get; set; }'
    Test-Mutation 'panel not disposed' 'Chat' 'if (_schemaView != null) { _schemaView.Dispose(); _schemaView = null; }' ''
    Test-Mutation 'OpenSolutionInNewTab no longer refreshes' 'Chat' "_currentSlnPath = slnPath;`r`n            AddToSolutionHistory(slnPath);`r`n            LoadSolutionHistory();" "_currentSlnPath = slnPath;`r`n            AddToSolutionHistory(slnPath);"
    Test-Mutation 'OnSolutionChanged skips DetectFromIde' 'Chat' "            DetectFromIde();`r`n            if (!string.Equals(_currentSlnPath, path" "            if (!string.Equals(_currentSlnPath, path"
    Test-Mutation 'LoadSolutionHistory no longer refreshes' 'Chat' "            RefreshSolutionSettings();`r`n`r`n            // NO auto-index here" "`r`n            // NO auto-index here"
    Test-Mutation 'OnSchemaSourcesReady run twice' 'Chat' 'case "getGlobalSources":' "case `"schemaSourcesReady`": OnSchemaSourcesReady(null, EventArgs.Empty); break;`r`n                case `"getGlobalSources`":"
    Test-Mutation 'test-connection result posted without the guard' 'Chat' 'PostToSchemaView(view => view.SendMessage(resultJson));' 'BeginInvoke(new Action(() => _schemaView.SendMessage(resultJson)));'
    Test-Mutation 'modal no longer restores' 'Schema' "_modalOpen = false;`r`n                    ApplyPaneHeight();" "_modalOpen = false;"
    Test-Mutation 'header back to fixed constants' 'Header' 'Height = ToPixels(_activeTab == "solution" ? FullCss : StripCss);' 'Height = ToPixels(_activeTab == "solution" ? CssFullHeight : CssStripHeight);'
    Test-Mutation 'header page stops reporting' 'HdrHtml' "send('headerSize', data);" ''
    Test-Mutation 'panel page stops reporting' 'SsHtml' "send('contentSize', data);" ''
    Test-Mutation 'headerSize forwarded to the host handler' 'Header' 'if (action == "headerSize") { OnHeaderSize(data); return; }' ''
    Test-Mutation 'scale correction ignored' 'Header' ' * _scaleCorrection);' ');'
    Test-Mutation 'panel not given the correction' 'Chat' '_schemaView.ScaleCorrection = _header.ScaleCorrection;' ''
    Test-Mutation 'panel ignores its content' 'Schema' 'Math.Max(_paneHeight, Math.Min(_contentPixelHeight, max))' '_paneHeight'
    Test-Mutation 'LSP bar shown by SetDiagnostics again' 'Bar' '// Retired from view (82938fc7)' 'Visible = true; // Retired from view (82938fc7)'
    Test-Mutation 'LSP bar created visible' 'Chat' 'new Terminal.LspStatusBar { Visible = false }' 'new Terminal.LspStatusBar()'
    Test-Mutation 'copy takes the path from the page' 'Chat' 'case "copySolutionPath": OnCopySolutionPath(); break;' 'case "copySolutionPath": OnCopySolutionPath(e.Data); break;'
    Test-Mutation 'copy uses another path' 'Chat' 'string path = _currentSlnPath;' 'string path = CurrentDbPath;'
    Test-Mutation 'RED opened synchronously' 'Chat' 'IdeUi.DeferWithMainFormActivated(this, () => _editorService.OpenFileOnly(path), "AssistantChatControl");' '_editorService.OpenFileOnly(path);'
    Test-Mutation 'IdeUi runs the work before activating' 'Ide' "                    catch { }`r`n                    Run(work, logTag);" "                    catch { }"
    Test-Mutation 'apply selection skips the stale check' 'Chat' 'if (IsStaleSolutionAction("applySourceSelection", payload))' 'if (false)'
    Test-Mutation 'apply selection writes before the stale check' 'Chat' "                // {sln, gen, ids}" "                Services.SchemaGraphService.LinkSourceToSolution(_currentSlnPath, `"x`");`r`n                // {sln, gen, ids}"
    Test-Mutation 'stale apply falls through to the write' 'Chat' "                    SendGlobalSourcesToModal();   // redraw for the current solution; nothing is written`r`n                    SendStaleRefused();`r`n                    return;" "                    SendGlobalSourcesToModal();   // redraw for the current solution; nothing is written`r`n                    SendStaleRefused();"
    Test-Mutation 'repo save skips the stale check' 'Chat' 'if (IsStaleSolutionAction("setSolutionRepo", payload))' 'if (false)'
    Test-Mutation 'modal not stamped' 'Chat' 'SetGlobalSources(sb.ToString(), idSb.ToString(), slnPath, _solutionStamp.Gen)' 'SetGlobalSources(sb.ToString(), idSb.ToString(), _currentSlnPath, _solutionStamp.Gen)'
    Test-Mutation 'repo fields not stamped' 'Chat' '\"sln\":\"" + EscJson(slnPath)' '\"sln\":\"" + EscJson("")'
    Test-Mutation 'generation ignored (A->B->A)' 'Chat' '_solutionStamp.Matches(shownSln, shownGen, _currentSlnPath)' '_solutionStamp.Matches(shownSln, _solutionStamp.Gen, _currentSlnPath)'
    Test-Mutation 'generation never advances' 'Chat' '            _solutionStamp.Advance();' ''
    Test-Mutation 'repo fields without the generation' 'Chat' '\"gen\":" + _solutionStamp.Gen + ",\"accountId' '\"gen\":0,\"accountId'
    Test-Mutation 'refusal is silent' 'Chat' "                    SendStaleRefused();`r`n                    return;`r`n                }`r`n                string slnPath = _currentSlnPath;`r`n`r`n" "                    return;`r`n                }`r`n                string slnPath = _currentSlnPath;`r`n`r`n"
    Test-Mutation 'open modal not redrawn on a switch' 'Chat' 'if (SchemaViewReady && _schemaView.ModalOpen) SendGlobalSourcesToModal();' ''
    Test-Mutation 'DeferExplorer keeps its own copy' 'DataPad' 'Terminal.IdeUi.DeferWithMainFormActivated(_panel, work, "ModernDataPad");' '_panel.BeginInvoke((Action)(() => { var f = ICSharpCode.SharpDevelop.Gui.WorkbenchSingleton.Workbench as Form; if (f != null) f.Activate(); work(); }));'
    Test-Mutation 'panel keeps its own zoom key' 'Schema' 'GetZoom(HeaderWebView.ZoomKey)' 'GetZoom("schemaSources")'
    Test-Mutation 'modal height unscaled' 'Schema' 'Height = ModalPixelHeight;' 'Height = MODAL_HEIGHT;'
    Test-Mutation 'header ignores a DPI change' 'Header' "            base.OnDpiChangedAfterParent(e);`r`n            ApplyHeight();" "            base.OnDpiChangedAfterParent(e);"
    Test-Mutation 'light seam back' 'SsHtml' 'body.light { background: #eff1f5;' 'body.light { background: #dce0e8;'
    Test-Mutation 'collapsed header keeps its full height' 'Header' 'if (_collapsed) Height = ToPixels(TitleCss);' 'if (_collapsed) Height = ToPixels(FullCss);'
    Test-Mutation 'header ignores the chevron' 'Header' 'if (action == "headerCollapsed") Collapsed = data == "true";' ''
    Test-Mutation 'collapsed state not restored' 'Chat' '_header.Collapsed = string.Equals(_settings.Get(HeaderCollapsedKey), "true", StringComparison.OrdinalIgnoreCase);' ''
    Test-Mutation 'page not told the saved state' 'Chat' '            _header.SendCollapsed();' ''
    Test-Mutation 'collapsed state not saved' 'Chat' '_settings.Set(HeaderCollapsedKey, _header.Collapsed ? "true" : "false");' ''
    Test-Mutation 'panel shown while collapsed' 'Chat' '_schemaView.Visible = show && !_header.Collapsed;' '_schemaView.Visible = show;'
    Test-Mutation 'RED clickable in the warning state' 'Chat' 'return _redFileCss != "warning" && _redFileService != null' 'return _redFileService != null'
}
finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }

if ($proofFailed) { exit 1 }
exit 0
