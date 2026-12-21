# Rebuild the Windows distribution and its update manifest together.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
& (Join-Path $root 'build.ps1')
$dest = Join-Path $root 'Windows'
$lines = foreach ($pair in @(
    @{ source='product-name'; name='cccky-Codex-HUD.exe' },
    @{ source='installer-name'; name='cccky-Codex-Setup.exe' }
)) {
    $stem = (Get-Content -LiteralPath (Join-Path $root "assets\$($pair.source).txt") -Encoding UTF8 -Raw).Trim()
    $file = Join-Path $dest $pair.name
    Copy-Item -LiteralPath (Join-Path $root "dist\$stem.exe") -Destination $file -Force
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($pair.source -eq 'product-name') {
        $version = [Reflection.AssemblyName]::GetAssemblyName($file).Version.ToString(3)
        $manifest = "$version $hash"
    }
    "$hash  $($pair.name)"
}
$lines | Set-Content -LiteralPath (Join-Path $dest 'SHA256SUMS.txt') -Encoding ASCII
$manifest | Set-Content -LiteralPath (Join-Path $dest 'update.txt') -Encoding ASCII
Write-Output "Packaged Windows $version"
