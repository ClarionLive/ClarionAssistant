# Regression guard: a db_path the caller names goes through the path policy (GH #266) before SQLite opens it, and SQL
# the caller writes cannot ATTACH another database file.
#
# THE DEFECT. query_codegraph, the SchemaGraph read tools (query_schema, search_tables, get_table, search_columns,
# get_relationships, validate_names, schema_stats) and ingest_sql_database took db_path and opened it with SQLite as
# given: a UNC path (an SMB connection that hands the share the user's NTLM credentials) or any SQLite file outside the
# allowed roots was read, and ingest_sql_database created or rewrote a database anywhere. read_file and write_file
# refuse all of these. Separately, query_codegraph, query_schema and query_traces run the caller's SQL as one command
# text, and a read-only connection still runs ATTACH: "PRAGMA foreign_keys = OFF; ATTACH DATABASE '<path>' AS x;
# SELECT ... FROM x.<table>" passes the SELECT/WITH/PRAGMA prefix check and reads any SQLite file, past any db_path gate.
#
# HOW. The real clarion-mcp-server.exe (standalone, --solution A) over stdio. A SchemaGraph database is ingested inside
# A (tests\fixtures\schemagraph-gh267\attrs.dctx), then copied to a folder outside every allowed root:
#   Q1  query_codegraph db_path = A's database through the \\localhost\<drive>$ admin share -> refused as UNC, quickly,
#       audited as a DENY.
#   Q2  query_codegraph db_path = the copy outside every root -> refused.
#   Q3  query_codegraph db_path = A's database -> answers (any SQLite file inside the roots, as before).
#   S1  each of the 7 SchemaGraph read tools, db_path = the copy outside -> refused, and the refusal names that tool.
#   S2  query_schema db_path = UNC -> refused as UNC.
#   S3  query_schema db_path = A's database -> answers, stamped "chosen by: db_path argument".
#   I1  ingest_sql_database db_path outside every root -> refused, no file created.
#   I2  ingest_sql_database db_path in a temporary folder under %APPDATA%\ClarionAssistant (readable, never writable)
#       -> refused, no file created.
#   A1-A3  query_codegraph, query_schema (db_path = A's database) and query_traces with the PRAGMA-led ATTACH of the
#       outside copy -> "too many attached databases", and the outside file's path never comes back.
#   A4  the same three with VACUUM INTO a file outside -> refused, no file written.
#   A5  the same three with PRAGMA temp_store_directory -> "not authorized", the folder is never looked at.
#   A6  PRAGMA table_info still answers.
#   N1  query_schema without db_path still finds A's database.
#
# MUST BE ABLE TO GO RED: without the fix Q1, Q2, S1, S2, I1, I2 and A1-A5 fail.
#
# Run:  powershell -ExecutionPolicy Bypass -File ClarionAssistant\tests\DbPathGate.StandaloneE2ETest.ps1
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
$work     = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ("Temp\ca-dbpg-" + [System.Guid]::NewGuid().ToString("N").Substring(0, 8))
$tag      = [System.IO.Path]::GetFileName($work)
$bin      = Join-Path $work 'bin'
$solA     = Join-Path $work 'SolA'
$outside  = Join-Path $work 'Elsewhere\Db'
$readOnly = Join-Path ([Environment]::GetFolderPath('ApplicationData')) "ClarionAssistant\$tag"
$slnA     = Join-Path $solA "DbpA-$tag.sln"
$fixture  = Join-Path $PSScriptRoot 'fixtures\schemagraph-gh267\attrs.dctx'
$dctxA    = Join-Path $solA "DictA-$tag.dctx"
$dbA      = Join-Path $solA "DictA-$tag.schemagraph.db"
$dbOut    = Join-Path $outside "DictOut-$tag.schemagraph.db"
$newOut   = Join-Path $outside "New-$tag.schemagraph.db"
$newRo    = Join-Path $readOnly "New-$tag.schemagraph.db"
$drive    = $dbA.Substring(0, 1)
$uncA     = "\\localhost\$drive`$\" + $dbA.Substring(3)
$auditLog = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'ClarionAssistant\mcp-path-audit.log'

# The server also reads the developer's own Mcp.AllowedRoots from settings.txt. A root that covers this test's work
# folder would make the "outside" database allowed, so that is "could not run", not a failure.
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
        Copy-Item $fixture $dctxA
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
    function Refused([string]$tool) { return "Error: $tool refused by the Clarion Assistant path policy*" }

    [void](Send 'initialize' @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'db-path-gate-e2e'; version = '1' } })
    [void](Send 'notifications/initialized' @{} -notify)

    # ---- set-up through the server: A's database, and a copy of it outside every root ----
    $ing = Tool 'ingest_schema' @{ dctx_path = $dctxA }
    if (-not ($ing -like 'Schema ingested successfully*') -or -not (Test-Path $dbA)) {
        Write-Host "COULD NOT RUN: ingest_schema of A's dictionary failed: $ing" -ForegroundColor Red; exit 2
    }
    Get-ChildItem $solA -Filter "DictA-$tag.schemagraph.db*" | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $outside ($_.Name -replace "^DictA-", "DictOut-"))
    }
    if (-not (Test-Path $dbOut)) { Write-Host "COULD NOT RUN: copy to $dbOut failed." -ForegroundColor Red; exit 2 }

    # ---- Q: query_codegraph ----
    $sql = "SELECT name FROM tables ORDER BY name"
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $q1 = Tool 'query_codegraph' @{ sql = $sql; db_path = $uncA }
    $sw.Stop()
    Show 'Q1 UNC' $q1
    Assert-That ($q1 -like (Refused 'query_codegraph') -and $q1 -match 'UNC') "Q1: query_codegraph refuses a UNC db_path (got: $q1)"
    Assert-That ($sw.ElapsedMilliseconds -lt 5000) "Q1: refused without waiting on the network ($($sw.ElapsedMilliseconds) ms)"
    Assert-That (@(AuditLines 'query_codegraph' | Where-Object { $_ -match "`tDENY`t" -and $_.Contains('\\localhost\') }).Count -gt 0) "Q1: the refusal is in the path audit log as a DENY of the UNC path"

    $q2 = Tool 'query_codegraph' @{ sql = $sql; db_path = $dbOut }
    Show 'Q2 outside' $q2
    Assert-That ($q2 -like (Refused 'query_codegraph') -and $q2 -match 'outside every allowed root') "Q2: query_codegraph refuses a db_path outside every allowed root (got: $q2)"
    Assert-That (-not ($q2 -match 'Customer')) "Q2: nothing was read from it"

    $q3 = Tool 'query_codegraph' @{ sql = $sql; db_path = $dbA }
    Show 'Q3 inside' $q3
    Assert-That ($q3 -match 'Customer') "Q3: query_codegraph still answers for a database inside the roots (got: $q3)"

    # ---- S: the SchemaGraph read tools ----
    $schemaCalls = [ordered]@{
        query_schema      = @{ sql = $sql }
        search_tables     = @{ pattern = 'Cust' }
        get_table         = @{ name = 'Customer' }
        search_columns    = @{ pattern = 'Name' }
        get_relationships = @{ table = 'Customer' }
        validate_names    = @{ names = 'Customer' }
        schema_stats      = @{ }
    }
    foreach ($tool in $schemaCalls.Keys) {
        $a = @{} + $schemaCalls[$tool]; $a.db_path = $dbOut
        $s1 = Tool $tool $a
        Show "S1 $tool" $s1
        Assert-That ($s1 -like (Refused $tool) -and $s1 -match 'outside every allowed root') "S1: $tool refuses a db_path outside every allowed root, naming itself (got: $s1)"
        Assert-That (-not $s1.Contains('SchemaGraph db:')) "S1: $tool read nothing from it"
    }

    $s2 = Tool 'query_schema' @{ sql = $sql; db_path = $uncA }
    Show 'S2 UNC' $s2
    Assert-That ($s2 -like (Refused 'query_schema') -and $s2 -match 'UNC') "S2: query_schema refuses a UNC db_path (got: $s2)"

    $s3 = Tool 'query_schema' @{ sql = $sql; db_path = $dbA }
    Show 'S3 inside' $s3
    Assert-That ($s3 -match 'chosen by: db_path argument' -and $s3 -match 'Customer') "S3: query_schema still answers for a database inside the roots (got: $s3)"

    # ---- I: ingest_sql_database (writes) ----
    # A server nothing listens on: with no gate, the tool creates the database first and only then fails to connect.
    $conn = 'Server=127.0.0.1,1;Database=none;Connect Timeout=2;Integrated Security=True;'
    $i1 = Tool 'ingest_sql_database' @{ connection_string = $conn; db_path = $newOut }
    Show 'I1 outside' $i1
    Assert-That ($i1 -like (Refused 'ingest_sql_database') -and $i1 -match 'outside every allowed root') "I1: ingest_sql_database refuses a db_path outside every allowed root (got: $i1)"
    Assert-That (-not (Test-Path $newOut)) "I1: no database was created there (no $newOut)"

    $i2 = Tool 'ingest_sql_database' @{ connection_string = $conn; db_path = $newRo }
    Show 'I2 read-only' $i2
    Assert-That ($i2 -like (Refused 'ingest_sql_database')) "I2: ingest_sql_database refuses a db_path in a root that may be read but not written (got: $i2)"
    Assert-That (-not (Test-Path $newRo)) "I2: no database was created there (no $newRo)"

    # ---- A: ATTACH in the caller's SQL ----
    $attach = "PRAGMA foreign_keys = OFF; ATTACH DATABASE '" + $dbOut.Replace("'", "''") + "' AS x; SELECT file FROM pragma_database_list WHERE name = 'x'"
    $outName = [System.IO.Path]::GetFileName($dbOut)
    $a1 = Tool 'query_codegraph' @{ sql = $attach; db_path = $dbA }
    Show 'A1 codegraph' $a1
    Assert-That ($a1 -match 'too many attached databases' -and -not $a1.Contains($outName)) "A1: query_codegraph cannot ATTACH another file (got: $a1)"
    $a2 = Tool 'query_schema' @{ sql = $attach; db_path = $dbA }
    Show 'A2 schema' $a2
    Assert-That ($a2 -match 'too many attached databases' -and -not $a2.Contains($outName)) "A2: query_schema cannot ATTACH another file (got: $a2)"
    $a3 = Tool 'query_traces' @{ sql = $attach }
    Show 'A3 traces' $a3
    Assert-That ($a3 -match 'too many attached databases' -and -not $a3.Contains($outName)) "A3: query_traces cannot ATTACH another file (got: $a3)"

    # VACUUM INTO writes a copy of the database to any path, even from a read-only connection.
    $vacOut = Join-Path $outside "Vacuum-$tag.db"
    $vacuum = "PRAGMA foreign_keys = OFF; VACUUM INTO '" + $vacOut.Replace("'", "''") + "'; SELECT 1"
    foreach ($t in @(@('query_codegraph', @{ sql = $vacuum; db_path = $dbA }), @('query_schema', @{ sql = $vacuum; db_path = $dbA }), @('query_traces', @{ sql = $vacuum }))) {
        $a4 = Tool $t[0] $t[1]
        Show "A4 $($t[0])" $a4
        Assert-That ($a4 -match 'too many attached databases' -and -not (Test-Path $vacOut)) "A4: $($t[0]) cannot VACUUM INTO another file (got: $a4)"
    }

    # PRAGMA temp_store_directory checks the folder it is given (a UNC path is an SMB connection) and changes it for the
    # whole process. A missing local folder shows whether it was looked at: "not a writable directory" means it was.
    $noDir = Join-Path $outside 'no-such-dir'
    $tempDir = "PRAGMA temp_store_directory = '" + $noDir.Replace("'", "''") + "'"
    foreach ($t in @(@('query_codegraph', @{ sql = $tempDir; db_path = $dbA }), @('query_schema', @{ sql = $tempDir; db_path = $dbA }), @('query_traces', @{ sql = $tempDir }))) {
        $a5 = Tool $t[0] $t[1]
        Show "A5 $($t[0])" $a5
        Assert-That ($a5 -match 'not authorized' -and -not ($a5 -match 'writable directory')) "A5: $($t[0]) refuses PRAGMA temp_store_directory before it touches the folder (got: $a5)"
    }

    # The reading pragmas still work under the guard.
    $a6 = Tool 'query_schema' @{ sql = 'PRAGMA table_info(tables)'; db_path = $dbA }
    Show 'A6 table_info' $a6
    Assert-That ($a6 -match '\bname\b' -and $a6 -match 'rows\)') "A6: PRAGMA table_info still answers (got: $a6)"

    # ---- N: without db_path the tools find their database as before ----
    $n1 = Tool 'query_schema' @{ sql = $sql }
    Show 'N1 no db_path' $n1
    Assert-That ($n1.Contains("DictA-$tag.schemagraph.db") -and $n1 -match 'Customer') "N1: query_schema without db_path still finds A's database (got: $n1)"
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
if ($failures.Count -eq 0) { Write-Host "PASS  DbPathGate.StandaloneE2ETest ($assertions assertions)"; exit 0 }
Write-Host "FAIL  DbPathGate.StandaloneE2ETest: $($failures.Count) of $assertions failed" -ForegroundColor Red
exit 1
