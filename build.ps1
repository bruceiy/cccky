# Builds the standalone single-file executable.
#
# Deliberately pure ASCII: Windows PowerShell 5.1 decodes .ps1 files using the
# system ANSI codepage, so the product name is read from a UTF-8 text file
# instead of being written as a literal here.
$ErrorActionPreference = 'Stop'

# This file must stay pure ASCII: Windows PowerShell 5.1 decodes .ps1 using the
# system ANSI codepage, so a Chinese literal here silently becomes mojibake in
# whatever it names. Every user-visible string comes from a UTF-8 file instead.
# The guard below fails the build rather than producing a mangled file name.
$self = Get-Content -LiteralPath $PSCommandPath -Raw -Encoding UTF8
if ($self -match '[^\x00-\x7F]') {
    throw 'build.ps1 contains non-ASCII characters; move the text into assets\*.txt (UTF-8) instead'
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$nameFile = Join-Path $root 'assets\product-name.txt'
if (-not (Test-Path $nameFile)) { throw "missing assets\product-name.txt" }
$productName = [System.IO.File]::ReadAllText($nameFile, [System.Text.Encoding]::UTF8).Trim()
if ($productName.Length -eq 0) { throw "assets\product-name.txt is empty" }

$installerNameFile = Join-Path $root 'assets\installer-name.txt'
if (-not (Test-Path $installerNameFile)) { throw "missing assets\installer-name.txt" }
$installerName = [System.IO.File]::ReadAllText($installerNameFile, [System.Text.Encoding]::UTF8).Trim()
if ($installerName.Length -eq 0) { throw "assets\installer-name.txt is empty" }

# The C# compiler ships with .NET Framework 4.x, which is present on every
# supported Windows install -- no SDK, no npm, no network.
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'C# compiler not found; .NET Framework 4.x is required' }

$icon = Join-Path $root 'assets\cccky-hud.ico'
if (-not (Test-Path $icon)) {
    Write-Output '[build] generating icon...'
    & powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tools\make-icon.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'icon generation failed' }
}

$dist = Join-Path $root 'dist'
if (-not (Test-Path $dist)) { New-Item -ItemType Directory -Force -Path $dist | Out-Null }
$out = Join-Path $dist ($productName + '.exe')

$sources = @('Insights.cs', 'Metrics.cs', 'Sessions.cs', 'DesktopSessions.cs', 'HudState.cs', 'Dashboard.cs', 'BarForm.cs',
    'TrayApp.cs', 'HudUpdate.cs', 'AppSettings.cs', 'SettingsForm.cs', 'SessionLibrary.cs', 'Program.cs') |
    ForEach-Object { Join-Path $root ('src\' + $_) }

$cscArgs = @(
    "/resource:$root\src\Insights.html,InsightsHtml"
    "/resource:$root\assets\mark.png,Mark"
    '/nologo', '/target:exe', '/platform:anycpu', '/optimize+', '/langversion:5', '/codepage:65001'
    "/out:$out"
    "/win32icon:$icon"
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll'
    '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll'
) + $sources

Write-Output "[build] compiling $($sources.Count) sources..."
& $csc $cscArgs
if ($LASTEXITCODE -ne 0) { throw "compile failed with exit code $LASTEXITCODE" }

$item = Get-Item $out
Write-Output ("[build] ok -> {0} ({1:N0} bytes)" -f $item.Name, $item.Length)

# ---- installer: one self-contained exe with the app embedded as a resource ----
$setupOut = Join-Path $dist ($installerName + '.exe')
$setupArgs = @(
    '/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/langversion:5', '/codepage:65001'
    "/out:$setupOut"
    "/win32icon:$icon"
    "/resource:$out,AppExe"
    "/resource:$root\assets\mark.png,Mark"
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll'
    (Join-Path $root 'src\Setup.cs')
)
Write-Output '[build] building installer...'
& $csc $setupArgs
if ($LASTEXITCODE -ne 0) { throw "installer compile failed with exit code $LASTEXITCODE" }
$setupItem = Get-Item $setupOut
Write-Output ("[build] ok -> {0} ({1:N0} bytes)" -f $setupItem.Name, $setupItem.Length)
