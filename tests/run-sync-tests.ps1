$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) { throw 'The .NET Framework C# compiler was not found.' }

$tempExe = Join-Path $env:TEMP ('codex-usage-hud-sync-tests-' + [Guid]::NewGuid().ToString('N') + '.exe')
$sources = @(
    'Insights.cs', 'Metrics.cs', 'Sessions.cs', 'DesktopSessions.cs', 'HudState.cs', 'Dashboard.cs', 'BarForm.cs',
    'TrayApp.cs', 'HudUpdate.cs', 'AppSettings.cs', 'SettingsForm.cs', 'SessionLibrary.cs', 'Program.cs'
) | ForEach-Object { Join-Path $root ('src\' + $_) }
$sources += Join-Path $root 'tests\SyncTests.cs'
$cscArgs = @(
    "/resource:$root\src\Insights.html,InsightsHtml"
    "/resource:$root\assets\mark.png,Mark"
    '/nologo', '/target:exe', '/platform:anycpu', '/optimize+', '/langversion:5', '/codepage:65001',
    '/main:CcckyHud.SyncTests', "/out:$tempExe",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll'
) + $sources

try {
    & $csc $cscArgs
    if ($LASTEXITCODE -ne 0) { throw "Sync test compilation failed with exit code $LASTEXITCODE." }
    $failed = @()
    foreach ($scenario in @('selection', 'history', 'switch', 'truncate')) {
        & $tempExe $scenario
        if ($LASTEXITCODE -ne 0) { $failed += $scenario }
    }
    if ($failed.Count -gt 0) { throw ('Sync scenarios failed: ' + ($failed -join ', ')) }
} finally {
    if (Test-Path -LiteralPath $tempExe) { Remove-Item -LiteralPath $tempExe -Force }
}
