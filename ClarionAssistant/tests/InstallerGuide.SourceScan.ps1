# InstallerGuide.SourceScan.ps1 - the add-in's Documentation button needs the user guide beside the add-in.
#
# 6.5.0 test install: a Custom install with the optional "docs" (User Guide) component unticked put no
# ClarionAssistant-Guide.html in any Clarion's accessory\addins\ClarionAssistant\docs, and the Documentation
# button (AssistantChatControl.OnDocs) said "Documentation file not found". The per-Clarion copies now ship
# with each add-in component.
#
# G1  each of the four per-Clarion guide lines in installer\ClarionAssistant.iss names its add-in component
#     alone (clarion10 / clarion11 / clarion111 / clarion12), not "and docs".
# G2  OnDocs still opens <add-in folder>\docs\ClarionAssistant-Guide.html, and when it is missing it says to
#     run the installer again.
#
# PROVES IT CAN FAIL: each check runs again on a copy with the old text planted, and must go red.
# Exit: 0 pass, 1 fail, 2 could-not-run.

param(
    [string]$Iss  = (Join-Path $PSScriptRoot '..\..\installer\ClarionAssistant.iss'),
    [string]$Chat = (Join-Path $PSScriptRoot '..\AssistantChatControl.cs')
)
$ErrorActionPreference = 'Stop'
foreach ($f in $Iss, $Chat) { if (-not (Test-Path $f)) { Write-Host "COULD NOT RUN: missing $f" -ForegroundColor Red; exit 2 } }

function Invoke-Scan([string]$issText, [string]$chatText) {
    $fails = New-Object System.Collections.Generic.List[string]
    $wanted = @{ 'GetC10Path' = 'clarion10'; 'GetC11Path' = 'clarion11'; 'GetC111Path' = 'clarion111'; 'GetC12Path' = 'clarion12' }
    foreach ($fn in $wanted.Keys) {
        $rx = 'Source: "\{#SrcDocs\}\\ClarionAssistant-Guide\.html"; DestDir: "\{code:' + $fn + '\}\\accessory\\addins\\ClarionAssistant\\docs"; Components: ([^;]+);'
        $m = [regex]::Matches($issText, $rx)
        if ($m.Count -ne 1) { $fails.Add("G1 expected one guide line for $fn, found $($m.Count)"); continue }
        $comp = $m[0].Groups[1].Value.Trim()
        if ($comp -ne $wanted[$fn]) { $fails.Add("G1 the $fn guide copy ships with '$comp', not with $($wanted[$fn]) alone") }
    }
    $i = $chatText.IndexOf('private void OnDocs()')
    if ($i -lt 0) { $fails.Add('G2 OnDocs not found') }
    else {
        $body = $chatText.Substring($i, [Math]::Min(1200, $chatText.Length - $i))
        if ($body -notmatch 'Path\.Combine\(basePath, "docs", "ClarionAssistant-Guide\.html"\)') { $fails.Add('G2 OnDocs no longer opens docs\ClarionAssistant-Guide.html beside the add-in') }
        if ($body -notmatch 'installer again') { $fails.Add('G2 the missing-guide message does not say to run the installer again') }
    }
    return , $fails
}

$iss = [IO.File]::ReadAllText($Iss); $chat = [IO.File]::ReadAllText($Chat)
$real = Invoke-Scan $iss $chat
if ($real.Count -gt 0) { Write-Host "FAIL - the real sources:" -ForegroundColor Red; $real | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }; exit 1 }
Write-Host "  PASS  G1-G2 on the real sources (the guide ships with each add-in; the button says how to add it)"

$proofFailed = $false
$proofs = @(
    @{ Label = 'C12 guide tied to the docs component again'; Iss = $iss.Replace('Components: clarion12; Flags: ignoreversion', 'Components: clarion12 and docs; Flags: ignoreversion'); Chat = $chat },
    @{ Label = 'C10 guide line removed'; Iss = ($iss -replace '(?m)^Source: "\{#SrcDocs\}\\ClarionAssistant-Guide\.html"; DestDir: "\{code:GetC10Path\}[^\r\n]*\r?\n', ''); Chat = $chat },
    @{ Label = 'old bare message back'; Iss = $iss; Chat = $chat.Replace('Run the Clarion Assistant installer again to add it.', '') }
)
foreach ($p in $proofs) {
    if ($p.Iss -eq $iss -and $p.Chat -eq $chat) { Write-Host "  FAIL  proof '$($p.Label)': mutation anchor not found" -ForegroundColor Red; $proofFailed = $true; continue }
    $r = Invoke-Scan $p.Iss $p.Chat
    if ($r.Count -gt 0) { Write-Host "  PASS  proof '$($p.Label)' goes red: $($r[0])" } else { Write-Host "  FAIL  proof '$($p.Label)' stayed green" -ForegroundColor Red; $proofFailed = $true }
}
if ($proofFailed) { exit 1 }
exit 0
