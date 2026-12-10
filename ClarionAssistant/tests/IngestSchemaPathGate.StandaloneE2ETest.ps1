# Regression guard: ingest_schema's dctx_path goes through the path policy (GH #266) BEFORE any I/O on it, and the
# .schemagraph.db it writes beside the dictionary is judged for WRITE - the same rule index_codegraph follows.
#
# THE DEFECT. ingest_schema took dctx_path and called File.Exists on it, then parsed it and created
# <name>.schemagraph.db in the same folder. File.Exists on a UNC path is an SMB connection that hands the share the
# user's NTLM credentials; a dictionary outside every allowed root was read, and a database was written beside it,
# even in a folder the policy keeps read-only. read_file and write_file refuse all three.
#
# HOW. The real clarion-mcp-server.exe (standalone, --solution A) over stdio. The same dictionary
# (tests\fixtures\schemagraph-gh267\attrs.dctx) is placed in A, in a folder outside every root, and in a temporary
# subfolder of %APPDATA%\ClarionAssistant - a root the policy lets every server READ but never WRITE (removed at the end):
#   S1  dctx_path = A's copy spelled through the \\localhost\<drive>$ admin share -> refused as UNC, the read_file
#       refusal convention, audited as a DENY, quickly, and no database appears beside A.
#   S2  dctx_path = the copy outside every allowed root -> refused (outside every allowed root), no database there.
#   S3  dctx_path = the %APPDATA%\ClarionAssistant copy (may be READ) -> refused because its database may not be
#       written there; the refusal names the database, not the dictionary, and no database appears.
#   S4  dctx_path = A's copy (inside the solution folder) -> ingested, A's database written.
#
# MUST BE ABLE TO GO RED: without the gate S1, S2 and S3 fail (each dictionary is ingested and its database written).
#
# Run:  powershell -ExecutionPolicy Bypass -File ClarionAssistant\tests\IngestSchemaPathGate.StandaloneE2ETest.ps1
# Exit: 0 pass, 1 fail, 2 could-not-run (the suite counts 2 as a failure, never as green).

$ErrorActionPreference = 'Stop'
$failures = New-Object System.Collections.Generic.List[string]
$assertions = 0
function Assert-That([bool]$condition, [string]$message) {
    $script:assertions++
    if ($condition) { Write-Host "  ok   $message" }
    else { Write-Host "  FAIL $message" -ForegroundColor Red; $script:failures.Add($message) }
}

# ---------------------------------------------------------------- build
$repo    = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$msbuild = $null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path $vswhere) {
    $msbuild = & $vswhere -version '[17.0,18.0)' -products * -requires Microsoft.Component.MSBuild `
                          -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
}
if (-not $msbuild -or -not (Test-Path $msbuild)) { Write-Host "COULD NOT RUN: MSBuild not found." -ForegroundColor Red; exit 2 }
& $msbuild (Join-Path $repo 'mcp-server\ClarionMcpServer.csproj') /t:Restore`;Build /p:Configuration=Debug /p:Platform=x86 /v:quiet /nologo | Out-Host
if ($LASTEXITCODE -ne 0) { Write-Host "COULD NOT RUN: build of ClarionMcpServer.csproj failed." -ForegroundColor Red; exit 2 }
$mcpBin = Join-Path $repo 'mcp-server\bin\Debug'

# ---------------------------------------------------------------- private bin, solution A, outside, read-only
# A LONG path, not $env:TEMP (that can be the 8.3 form, and answers are compared as strings).
$work    = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ("Temp\ca-isgpg-" + [System.Guid]::NewGuid().ToString("N").Substring(0, 8))
$tag     = [System.IO.Path]::GetFileName($work)
$bin     = Join-Path $work 'bin'
$solA    = Join-Path $work 'SolA'
$outside = Join-Path $work 'Elsewhere\Dict'
$readOnly = Join-Path ([Environment]::GetFolderPath('ApplicationData')) "ClarionAssistant\$tag"
$slnA     = Join-Path $solA "IsgA-$tag.sln"
$fixture  = Join-Path $PSScriptRoot 'fixtures\schemagraph-gh267\attrs.dctx'
$dctxA    = Join-Path $solA "DictA-$tag.dctx"
$dctxOut  = Join-Path $outside "DictOut-$tag.dctx"
$dctxRo   = Join-Path $readOnly "DictRo-$tag.dctx"
$dbA      = Join-Path $solA "DictA-$tag.schemagraph.db"
$dbOut    = Join-Path $outside "DictOut-$tag.schemagraph.db"
$dbRo     = Join-Path $readOnly "DictRo-$tag.schemagraph.db"
$drive    = $dctxA.Substring(0, 1)
$uncA     = "\\localhost\$drive`$\" + $dctxA.Substring(3)
$auditLog = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'ClarionAssistant\mcp-path-audit.log'

# The server also reads the developer's own Mcp.AllowedRoots from settings.txt. A root that covers this test's work
# folder would make S2's "outside" dictionary allowed, so that is "could not run", not a failure.
$settings = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'ClarionAssistant\settings.txt'
if (Test-Path $settings) {
    $rootsLine = @(Get-Content $settings | Where-Object { $_ -match '^\s*Mcp\.AllowedRoots\s*=' }) | Select-Object -First 1
    if ($rootsLine) {
        foreach ($root in (($rootsLine -replace '^\s*Mcp\.AllowedRoots\s*=', '') -split ';')) {
            $r = $root.Trim().TrimEnd('\')
            if ($r -and ($work + '\').StartsWith($r + '\', [StringComparison]::OrdinalIgnoreCase)) {
                Write-Host "COULD NOT RUN: Mcp.AllowedRoots in settings.txt covers $work ($r)." -ForegroundColor Red; exit 2
            }
        }
    }
}

$p = $null
try {
    # Set-up inside the try, so a failure here still removes the folder under %APPDATA%\ClarionAssistant.
    try {
        New-Item -ItemType Directory -Force $bin, $solA, $outside, $readOnly | Out-Null
        Copy-Item (Join-Path $mcpBin '*') $bin -Recurse -Force
        Copy-Item (Join-Path $PSScriptRoot 'fixtures\lsp-semantic-pass\*') $solA -Force
        Move-Item (Join-Path $solA 'ctrl.sln') $slnA
        foreach ($d in @($dctxA, $dctxOut, $dctxRo)) { Copy-Item $fixture $d }
    }
    catch { Write-Host "COULD NOT RUN: set-up failed: $($_.Exception.Message)" -ForegroundColor Red; exit 2 }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName  = Join-Path $bin 'clarion-mcp-server.exe'
    $psi.Arguments = "--stdio --solution `"$slnA`""
    $psi.WorkingDirectory       = $solA
    $psi.UseShellExecute        = $false
    $psi.RedirectStandardInput  = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError  = $true
    $psi.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardErrorEncoding  = New-Object System.Text.UTF8Encoding($false)
    # No extra roots from the environment variable (settings.txt is checked above).
    $psi.EnvironmentVariables.Remove('CLARION_MCP_ALLOWED_ROOTS')
    $p = [System.Diagnostics.Process]::Start($psi)
    $stderrTask = $p.StandardError.ReadToEndAsync()
    $script:nextId = 1

    function Send([string]$method, $params, [switch]$notify) {
        $msg = @{ jsonrpc = '2.0'; method = $method; params = $params }
        if (-not $notify) { $msg.id = $script:nextId; $script:nextId++ }
        $p.StandardInput.WriteLine(($msg | ConvertTo-Json -Compress -Depth 6))
        $p.StandardInput.Flush()
        if ($notify) { return $null }
        $deadline = [DateTime]::UtcNow.AddSeconds(120)
        while ([DateTime]::UtcNow -lt $deadline) {
            $line = $p.StandardOutput.ReadLine()
            if ($null -eq $line) { throw "server closed stdout" }
            try { $r = $line | ConvertFrom-Json } catch { continue }
            if ($r.id -eq $msg.id) {
                if ($r.result -and $r.result.content) { return [string]$r.result.content[0].text }
                return "JSON-RPC error: " + $r.error.message
            }
        }
        throw "no answer to request $($msg.id)"
    }
    function Tool([string]$name, [hashtable]$arguments) { return Send 'tools/call' @{ name = $name; arguments = $arguments } }
    function Show([string]$label, $value) {
        $flat = ([string]$value -replace '\s+', ' '); if ($flat.Length -gt 240) { $flat = $flat.Substring(0, 240) + '...' }
        Write-Host ("  {0,-22} {1}" -f $label, $flat) -ForegroundColor DarkGray
    }
    function AuditLines([string]$needle) {
        if (-not (Test-Path $auditLog)) { return @() }
        $fs = New-Object System.IO.FileStream($auditLog, 'Open', 'Read', 'ReadWrite')
        try { $text = (New-Object System.IO.StreamReader($fs)).ReadToEnd() } finally { $fs.Dispose() }
        return @($text -split "`r?`n" | Where-Object { $_ -match "pid=$($p.Id)\b" -and $_.Contains($needle) })
    }

    [void](Send 'initialize' @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'isg-path-gate-e2e'; version = '1' } })
    [void](Send 'notifications/initialized' @{} -notify)

    $refused = 'Error: ingest_schema refused by the Clarion Assistant path policy*'

    # ---- S1: UNC (A's own dictionary, through the admin share) ----
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $s1 = Tool 'ingest_schema' @{ dctx_path = $uncA }
    $sw.Stop()
    Show 'S1 UNC' $s1
    Assert-That ($s1 -like $refused) "S1: a UNC dctx_path is refused with the read_file/write_file refusal convention (got: $s1)"
    Assert-That ($s1 -match 'UNC') "S1: the refusal names the UNC rule"
    Assert-That ($s1.Contains("'$uncA'") -and -not $s1.Contains(".schemagraph.db'")) "S1: the READ gate refused it (the refusal names the dictionary, not the database)"
    Assert-That ($sw.ElapsedMilliseconds -lt 5000) "S1: refused without waiting on the network ($($sw.ElapsedMilliseconds) ms)"
    Assert-That (-not (Test-Path $dbA)) "S1: nothing was ingested through the share (no $dbA)"
    Assert-That (@(AuditLines 'ingest_schema' | Where-Object { $_ -match "`tDENY`t" -and $_.Contains('\\localhost\') }).Count -gt 0) "S1: the refusal is in the path audit log as a DENY of the UNC path"

    # ---- S2: outside every allowed root ----
    $s2 = Tool 'ingest_schema' @{ dctx_path = $dctxOut }
    Show 'S2 outside' $s2
    Assert-That ($s2 -like $refused -and $s2 -match 'outside every allowed root') "S2: a dictionary outside every allowed root is refused (got: $s2)"
    Assert-That ($s2.Contains("DictOut-$tag.dctx'") -and -not $s2.Contains(".schemagraph.db'")) "S2: the READ gate refused it (the refusal names the dictionary, not the database)"
    Assert-That (-not (Test-Path $dbOut)) "S2: no database was written beside it (no $dbOut)"

    # ---- S3: readable, but its database may not be written there ----
    $s3read = Tool 'read_file' @{ path = $dctxRo }
    Assert-That ($s3read -match '<Dictionary ') "S3: the dictionary itself may be read (read_file returns it), so S3 tests the WRITE gate"
    $s3 = Tool 'ingest_schema' @{ dctx_path = $dctxRo }
    Show 'S3 read-only' $s3
    Assert-That ($s3 -like $refused) "S3: a dictionary whose database may not be written beside it is refused (got: $s3)"
    Assert-That ($s3.Contains("DictRo-$tag.schemagraph.db'") -and -not $s3.Contains("DictRo-$tag.dctx'")) "S3: the refusal names the database, not the dictionary"
    Assert-That (-not (Test-Path $dbRo)) "S3: no database was written there (no $dbRo)"

    # ---- S4: inside the solution folder ----
    $s4 = Tool 'ingest_schema' @{ dctx_path = $dctxA }
    Show 'S4 inside' $s4
    Assert-That ($s4 -like 'Schema ingested successfully*' -and $s4 -match 'Tables: [1-9]') "S4: A's own dictionary (inside the roots) is ingested (got: $s4)"
    Assert-That (Test-Path $dbA) "S4: its database is written beside it ($dbA)"
}
finally {
    if ($p -and -not $p.HasExited) {
        try { $p.StandardInput.Close() } catch { }
        if (-not $p.WaitForExit(30000)) { try { $p.Kill() } catch { } }
    }
    try { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    try { Remove-Item $readOnly -Recurse -Force -ErrorAction SilentlyContinue } catch { }
}

Write-Host ""
if ($failures.Count -eq 0) { Write-Host "PASS  IngestSchemaPathGate.StandaloneE2ETest ($assertions assertions)"; exit 0 }
Write-Host "FAIL  IngestSchemaPathGate.StandaloneE2ETest: $($failures.Count) of $assertions failed" -ForegroundColor Red
exit 1
