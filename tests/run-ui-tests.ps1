$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) { throw 'The .NET Framework C# compiler was not found.' }

$tempExe = Join-Path $env:TEMP ('codex-usage-hud-ui-tests-' + [Guid]::NewGuid().ToString('N') + '.exe')
$sources = @(
    'Insights.cs', 'Metrics.cs', 'Sessions.cs', 'DesktopSessions.cs', 'HudState.cs', 'Dashboard.cs', 'BarForm.cs',
    'TrayApp.cs', 'HudUpdate.cs', 'AppSettings.cs', 'SettingsForm.cs', 'SessionLibrary.cs', 'Program.cs'
) | ForEach-Object { Join-Path $root ('src\' + $_) }
$sources += Join-Path $root 'tests\UiTests.cs'
$cscArgs = @(
    "/resource:$root\src\Insights.html,InsightsHtml"
    "/resource:$root\assets\mark.png,Mark"
    '/nologo', '/target:exe', '/platform:anycpu', '/optimize+', '/langversion:5', '/codepage:65001',
    '/main:CcckyHud.UiTests', "/out:$tempExe",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll'
) + $sources

try {
    & $csc $cscArgs
    if ($LASTEXITCODE -ne 0) { throw "UI test compilation failed with exit code $LASTEXITCODE." }
    if ($args.Count -gt 0 -and $args[0] -eq 'export') {
        if ($args.Count -ne 2) { throw 'Usage: run-ui-tests.ps1 export <directory>' }
        & $tempExe export $args[1]
        if ($LASTEXITCODE -ne 0) { throw "UI page export failed with exit code $LASTEXITCODE." }
        return
    }
    $failed = @()
    $scenarios = if ($args.Count -gt 0) { $args } else { @('dashboard', 'compact', 'settings', 'bar') }
    foreach ($scenario in $scenarios) {
        & $tempExe $scenario
        if ($LASTEXITCODE -ne 0) { $failed += $scenario }
    }
    if ($failed.Count -gt 0) { throw ('UI scenarios failed: ' + ($failed -join ', ')) }
} finally {
    if (Test-Path -LiteralPath $tempExe) { Remove-Item -LiteralPath $tempExe -Force }
}