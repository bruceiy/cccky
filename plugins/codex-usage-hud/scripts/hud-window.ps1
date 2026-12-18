#requires -version 5
<#
.SYNOPSIS
  Always-on-top Codex usage bar: token rate, TTFT, cache-hit rate, context occupancy.

.DESCRIPTION
  A borderless topmost bar that follows the newest active Codex session. It reads
  numbers from the local usage-hud server (which in turn reads only ~/.codex/sessions),
  so nothing leaves the machine beyond 127.0.0.1.

  Drag anywhere on the bar to move it. Right-click for a menu, double-click to close.

  This file is deliberately pure ASCII: Windows PowerShell 5.1 decodes .ps1 files
  using the system ANSI codepage, so every user-visible string is served by
  hud-server.mjs instead of being written as a literal here.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File hud-window.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File hud-window.ps1 -Anchor BottomRight
  powershell -NoProfile -ExecutionPolicy Bypass -File hud-window.ps1 -Stop
#>
[CmdletBinding()]
param(
  [int]$Port = 8724,
  [string]$Lang = 'zh',
  [ValidateSet('TopRight', 'BottomRight', 'TopLeft', 'BottomLeft')]
  [string]$Anchor = 'TopRight',
  [int]$Width = 820,
  [int]$Height = 60,
  # How long the left button must be held before dragging arms.
  [int]$DragHoldMs = 350,
  [switch]$Stop,
  [switch]$Restart,
  [switch]$Ensure,
  [switch]$OpenDashboard
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$serverScript = Join-Path $scriptDir 'hud-server.mjs'
$pidFile = Join-Path $env:TEMP 'codex-usage-hud.pid'
$baseUrl = "http://127.0.0.1:$Port"

function Stop-Hud {
  if (Test-Path $pidFile) {
    $ids = (Get-Content $pidFile -ErrorAction SilentlyContinue) -split '\s+' | Where-Object { $_ }
    foreach ($id in $ids) {
      $proc = Get-Process -Id ([int]$id) -ErrorAction SilentlyContinue
      if ($proc) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    }
    Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
  }
  try {
    $conn = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
      Select-Object -First 1
    if ($conn) { Stop-Process -Id $conn.OwningProcess -Force -ErrorAction SilentlyContinue }
  } catch { }
}

if ($Stop -or $Restart) {
  Stop-Hud
  if ($Stop) { Write-Output 'usage hud stopped'; return }
}

# -Ensure is the double-click path: if the bar is already up, just bring the
# dashboard forward instead of tearing the running instance down and rebuilding
# it (which would also drop the server other tabs may be streaming from).
if ($Ensure) {
  $windowAlive = $false
  if (Test-Path $pidFile) {
    $ids = (Get-Content $pidFile -ErrorAction SilentlyContinue) -split '\s+' | Where-Object { $_ }
    if ($ids.Count -ge 2) {
      $windowAlive = $null -ne (Get-Process -Id ([int]$ids[-1]) -ErrorAction SilentlyContinue)
    }
  }
  if ($windowAlive) {
    if (Test-Port $Port) { Start-Process $baseUrl }
    Write-Output 'usage hud already running'
    return
  }
}

function Test-Port([int]$p) {
  try {
    $client = New-Object System.Net.Sockets.TcpClient
    $client.Connect('127.0.0.1', $p)
    $client.Close()
    return $true
  } catch { return $false }
}

$serverPid = $null
if (-not (Test-Port $Port)) {
  $node = (Get-Command node -ErrorAction SilentlyContinue).Source
  if (-not $node) { throw 'node not found on PATH; install Node.js and retry.' }
  $nodeArgs = @("`"$serverScript`"", '--port', "$Port", '--lang', $Lang)
  $serverPid = (Start-Process -FilePath $node -ArgumentList $nodeArgs -WindowStyle Hidden -PassThru).Id
  for ($i = 0; $i -lt 40 -and -not (Test-Port $Port); $i++) { Start-Sleep -Milliseconds 250 }
}

# Record both pids so -Stop can clean up the whole thing; an externally launched
# server is reused and never adopted.
$previous = @()
if (Test-Path $pidFile) {
  $previous = (Get-Content $pidFile -ErrorAction SilentlyContinue) -split '\s+' | Where-Object { $_ }
}
$ownedServer = if ($serverPid) { $serverPid } else { ($previous | Select-Object -First 1) }
Set-Content -Path $pidFile -Value ("{0}`n{1}" -f $ownedServer, $PID) -Encoding ASCII

# ---------------------------------------------------------------- form plumbing

[System.Windows.Forms.Application]::EnableVisualStyles()

$form = New-Object System.Windows.Forms.Form
$form.FormBorderStyle = 'None'
$form.ShowInTaskbar = $false
$form.TopMost = $true
$form.StartPosition = 'Manual'
$form.Width = $Width
$form.Height = $Height
$form.BackColor = [System.Drawing.Color]::FromArgb(24, 26, 31)
$form.Text = 'Codex Usage HUD'
$form.AutoScaleMode = [System.Windows.Forms.AutoScaleMode]::None
try {
  $setStyle = [System.Windows.Forms.Control].GetMethod('SetStyle',
    [System.Reflection.BindingFlags]'NonPublic,Instance')
  $style = [System.Windows.Forms.ControlStyles]::OptimizedDoubleBuffer -bor
  [System.Windows.Forms.ControlStyles]::AllPaintingInWmPaint -bor
  [System.Windows.Forms.ControlStyles]::UserPaint
  $setStyle.Invoke($form, @($style, $true)) | Out-Null
} catch { }

function Get-RoundedPath([int]$w, [int]$h, [int]$r) {
  $path = New-Object System.Drawing.Drawing2D.GraphicsPath
  $d = $r * 2
  $path.AddArc(0, 0, $d, $d, 180, 90)
  $path.AddArc($w - $d, 0, $d, $d, 270, 90)
  $path.AddArc($w - $d, $h - $d, $d, $d, 0, 90)
  $path.AddArc(0, $h - $d, $d, $d, 90, 90)
  $path.CloseFigure()
  return $path
}

$form.Region = New-Object System.Drawing.Region (Get-RoundedPath $Width $Height 12)

$screen = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$margin = 16
switch ($Anchor) {
  'TopRight' { $x = $screen.Right - $Width - $margin; $y = $screen.Top + $margin }
  'BottomRight' { $x = $screen.Right - $Width - $margin; $y = $screen.Bottom - $Height - $margin }
  'TopLeft' { $x = $screen.Left + $margin; $y = $screen.Top + $margin }
  'BottomLeft' { $x = $screen.Left + $margin; $y = $screen.Bottom - $Height - $margin }
}

# Where the user last dragged the bar wins over -Anchor, as long as that spot is
# still on a connected screen (a saved position can outlive a monitor unplug).
$posDir = Join-Path $env:LOCALAPPDATA 'codex-usage-hud'
$posFile = Join-Path $posDir 'window.json'
if (Test-Path $posFile) {
  try {
    $saved = Get-Content $posFile -Raw | ConvertFrom-Json
    if ($null -ne $saved.left -and $null -ne $saved.top) {
      $candidate = New-Object System.Drawing.Rectangle ([int]$saved.left), ([int]$saved.top), $Width, $Height
      foreach ($s in [System.Windows.Forms.Screen]::AllScreens) {
        if ($s.WorkingArea.IntersectsWith($candidate)) {
          $x = [int]$saved.left
          $y = [int]$saved.top
          break
        }
      }
    }
  } catch { }
}
$form.Location = New-Object System.Drawing.Point $x, $y

function Save-Position {
  try {
    if (-not (Test-Path $posDir)) { New-Item -ItemType Directory -Force -Path $posDir | Out-Null }
    $json = '{"left":' + $form.Left + ',"top":' + $form.Top + '}'
    [System.IO.File]::WriteAllText($posFile, $json, (New-Object System.Text.ASCIIEncoding))
  } catch { }
}

$fontFamily = 'Consolas'
foreach ($candidate in @('Cascadia Mono', 'Consolas', 'Courier New')) {
  try {
    $test = New-Object System.Drawing.FontFamily $candidate
    $fontFamily = $candidate
    $test.Dispose()
    break
  } catch { }
}

$fontSmall = New-Object System.Drawing.Font($fontFamily, 8.5)
$fontModel = New-Object System.Drawing.Font($fontFamily, 9.5, [System.Drawing.FontStyle]::Bold)
$fontBig = New-Object System.Drawing.Font($fontFamily, 15, [System.Drawing.FontStyle]::Bold)

$colFg = [System.Drawing.Color]::FromArgb(232, 234, 240)
$colDim = [System.Drawing.Color]::FromArgb(139, 147, 167)
$colRate = [System.Drawing.Color]::FromArgb(126, 226, 168)
$colWarn = [System.Drawing.Color]::FromArgb(245, 158, 11)
$colBlue = [System.Drawing.Color]::FromArgb(77, 107, 254)
$colModel = [System.Drawing.Color]::FromArgb(159, 176, 255)
$colIdleDot = [System.Drawing.Color]::FromArgb(95, 102, 120)
$brushTrack = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(42, 46, 57))
$brushBlue = New-Object System.Drawing.SolidBrush $colBlue
$brushWarn = New-Object System.Drawing.SolidBrush $colWarn

$flags = [System.Windows.Forms.TextFormatFlags]::NoPadding -bor
[System.Windows.Forms.TextFormatFlags]::SingleLine -bor
[System.Windows.Forms.TextFormatFlags]::NoPrefix

$script:snapshot = $null
$script:lastError = $null
$script:labels = @{
  rateUnit  = 'tok/s'
  ttft      = 'TTFT'
  cache     = 'Cache'
  context   = 'Context'
  idle      = 'idle'
  reading   = 'Reading session...'
  offline   = 'HUD offline'
  refresh   = 'Refresh'
  dashboard = 'Open dashboard'
  copyLine  = 'Copy stats line'
  close     = 'Close bar'
  noSession = 'No Codex sessions found.'
}

function Get-Snapshot {
  try {
    $resp = Invoke-RestMethod -Uri "$baseUrl/api/stats" -TimeoutSec 4
    $script:snapshot = $resp
    $script:lastError = $null
    # Labels ride the snapshot: top level when there is no session, otherwise
    # alongside the other pre-formatted display fields.
    $labels = if ($resp.display -and $resp.display.labels) { $resp.display.labels } else { $resp.labels }
    if ($labels) { $script:labels = $labels }
  } catch {
    $script:lastError = $_.Exception.Message
  }
}

function Measure-W([string]$text, $font) {
  $size = [System.Windows.Forms.TextRenderer]::MeasureText($text, $font,
    (New-Object System.Drawing.Size 2000, 60), $flags)
  return $size.Width
}

function Draw-T($g, [string]$text, $font, $color, [int]$px, [int]$py) {
  [System.Windows.Forms.TextRenderer]::DrawText($g, $text, $font,
    (New-Object System.Drawing.Point $px, $py), $color, $flags)
}

$form.Add_Paint({
    param($sender, $e)
    $g = $e.Graphics
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit

    $snap = $script:snapshot
    $L = $script:labels

    if ($null -eq $snap -or -not $snap.ok) {
      $msg = if ($script:lastError) { "$($L.offline): $($script:lastError)" }
      elseif ($snap) { $snap.message }
      else { $L.reading }
      if ($msg.Length -gt 64) { $msg = $msg.Substring(0, 64) + '...' }
      Draw-T $g $msg $fontSmall $colDim 14 21
      return
    }

    # ---- line 1: which model is being called, plus session identity and load
    # The model is the headline: it is what the user asked to watch, and it
    # flashes briefly whenever the switch event lands.
    $dotColor = if ($snap.raw.turnOpen) { $colRate } elseif ($snap.raw.streaming) { $colBlue } else { $colIdleDot }
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $dotBrush = New-Object System.Drawing.SolidBrush $dotColor
    $g.FillEllipse($dotBrush, 15, 13, 8, 8)
    $dotBrush.Dispose()

    $cx = 29
    $model = [string]$snap.display.modelBadge
    $justSwitched = ($null -ne $snap.raw.modelChangedAgoMs) -and ($snap.raw.modelChangedAgoMs -lt 10000)
    $modelColor = if ($justSwitched) { $colWarn } else { $colModel }
    Draw-T $g $model $fontModel $modelColor $cx 7
    $cx += (Measure-W $model $fontModel) + 10

    # Fill in the session summary only when it will not collide with the
    # right-aligned status text.
    $status = [string]$snap.display.statusText
    $statusWidth = Measure-W $status $fontSmall
    $statusX = $Width - 14 - $statusWidth
    $rest = "| $($snap.display.header)"
    if (($cx + (Measure-W $rest $fontSmall)) -lt ($statusX - 14)) {
      Draw-T $g $rest $fontSmall $colDim $cx 9
    }
    $statusColor = if ($snap.raw.turnOpen) { $colRate } else { $colDim }
    Draw-T $g $status $fontSmall $statusColor $statusX 9

    # ---- line 2: the numbers
    $cx = 14
    $rate = [string]$snap.display.rate
    Draw-T $g $rate $fontBig $colRate $cx 26
    $cx += (Measure-W $rate $fontBig) + 5
    Draw-T $g $L.rateUnit $fontSmall $colDim $cx 34
    $cx += (Measure-W $L.rateUnit $fontSmall) + 16

    Draw-T $g $L.ttft $fontSmall $colDim $cx 34
    $cx += (Measure-W $L.ttft $fontSmall) + 6
    $ttft = [string]$snap.display.ttft
    Draw-T $g $ttft $fontSmall $colFg $cx 34
    $cx += (Measure-W $ttft $fontSmall) + 16

    Draw-T $g $L.cache $fontSmall $colDim $cx 34
    $cx += (Measure-W $L.cache $fontSmall) + 6
    $cache = "$($snap.display.cache)%"
    Draw-T $g $cache $fontSmall $colFg $cx 34
    $cx += (Measure-W $cache $fontSmall) + 16

    # ---- context bar, right aligned; shrink it rather than overlap the numbers
    $pct = 0
    if ($null -ne $snap.raw.contextPercent) { $pct = [int]$snap.raw.contextPercent }
    $pctText = "$pct%"
    $pctWidth = Measure-W $pctText $fontSmall
    $barRight = $Width - 14 - $pctWidth - 8
    $barW = [Math]::Min(110, $barRight - $cx)
    if ($barW -ge 24) {
      $barX = $barRight - $barW
      $barY = 37
      $barH = 7
      $g.FillRectangle($brushTrack, $barX, $barY, $barW, $barH)
      $fillW = [int]($barW * ($pct / 100.0))
      if ($fillW -gt 0) {
        $fillBrush = if ($pct -ge 85) { $brushWarn } else { $brushBlue }
        $g.FillRectangle($fillBrush, $barX, $barY, $fillW, $barH)
      }
    }
    Draw-T $g $pctText $fontSmall $colFg ($Width - 14 - $pctWidth) 34

    # Armed for dragging: outline the bar so the long press is visible feedback.
    if ($script:dragArmed) {
      $pen = New-Object System.Drawing.Pen $colModel, 1.5
      $outline = Get-RoundedPath ($Width - 1) ($Height - 1) 12
      $g.DrawPath($pen, $outline)
      $outline.Dispose()
      $pen.Dispose()
    }
  })

# ---------------------------------------------------------------- interaction

# Long-press to drag. A plain click must never shift the bar, so dragging only
# arms after the left button has been held for $DragHoldMs without the pointer
# wandering; releasing the button disarms immediately.
$script:dragArmed = $false
$script:pressOrigin = $null
$script:dragFromCursor = $null
$script:dragFromForm = $null

$pressTimer = New-Object System.Windows.Forms.Timer
$pressTimer.Interval = [Math]::Max(1, $DragHoldMs)
$pressTimer.Add_Tick({
    $pressTimer.Stop()
    if ($null -eq $script:pressOrigin) { return }
    # MouseButtons.Left is 0x100000, not 1, and PowerShell binds comparison
    # operators tighter than -band, so group the mask explicitly.
    $buttons = [System.Windows.Forms.Control]::MouseButtons
    $leftDown = ($buttons -band [System.Windows.Forms.MouseButtons]::Left) -eq
      [System.Windows.Forms.MouseButtons]::Left
    if (-not $leftDown) { $script:pressOrigin = $null; return }
    $script:dragArmed = $true
    $script:dragFromCursor = [System.Windows.Forms.Cursor]::Position
    $script:dragFromForm = $form.Location
    $form.Invalidate()
  })

function End-Press {
  $pressTimer.Stop()
  if ($script:dragArmed) { Save-Position }
  $script:dragArmed = $false
  $script:pressOrigin = $null
  $script:dragFromCursor = $null
  $script:dragFromForm = $null
  $form.Invalidate()
}

$form.Add_MouseDown({
    param($sender, $e)
    if ($e.Button -ne [System.Windows.Forms.MouseButtons]::Left) { return }
    $script:pressOrigin = [System.Windows.Forms.Cursor]::Position
    $script:dragArmed = $false
    $pressTimer.Stop()
    $pressTimer.Start()
  })

$form.Add_MouseMove({
    param($sender, $e)
    $now = [System.Windows.Forms.Cursor]::Position
    if ($script:dragArmed) {
      $nx = $script:dragFromForm.X + ($now.X - $script:dragFromCursor.X)
      $ny = $script:dragFromForm.Y + ($now.Y - $script:dragFromCursor.Y)
      $form.Location = New-Object System.Drawing.Point $nx, $ny
      return
    }
    # The pointer moved before the hold completed, so this was not a long press.
    if ($null -ne $script:pressOrigin) {
      if ([Math]::Abs($now.X - $script:pressOrigin.X) -gt 4 -or
          [Math]::Abs($now.Y - $script:pressOrigin.Y) -gt 4) {
        $pressTimer.Stop()
        $script:pressOrigin = $null
      }
    }
  })

$menu = New-Object System.Windows.Forms.ContextMenuStrip
$menuItemRefresh = New-Object System.Windows.Forms.ToolStripMenuItem
$menuItemDash = New-Object System.Windows.Forms.ToolStripMenuItem
$menuItemCopy = New-Object System.Windows.Forms.ToolStripMenuItem
$menuItemClose = New-Object System.Windows.Forms.ToolStripMenuItem
$menuItemRefresh.Add_Click({ Get-Snapshot; $form.Invalidate() })
$menuItemDash.Add_Click({ Start-Process "$baseUrl/" })
$menuItemCopy.Add_Click({
    if ($script:snapshot -and $script:snapshot.ok) {
      [System.Windows.Forms.Clipboard]::SetText($script:snapshot.display.line)
    }
  })
$menuItemClose.Add_Click({ $form.Close() })
$menu.Items.Add($menuItemRefresh) | Out-Null
$menu.Items.Add($menuItemDash) | Out-Null
$menu.Items.Add($menuItemCopy) | Out-Null
$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator)) | Out-Null
$menu.Items.Add($menuItemClose) | Out-Null
$form.ContextMenuStrip = $menu

$form.Add_MouseUp({
    param($sender, $e)
    if ($e.Button -eq [System.Windows.Forms.MouseButtons]::Right) {
      $menu.Show($form, $e.Location)
      return
    }
    End-Press
  })
# No double-click-to-close: a stray click pair would kill the bar, and it also
# collides with arming a long-press drag. The right-click menu closes it.

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 1000
$timer.Add_Tick({
    Get-Snapshot
    $L = $script:labels
    $menuItemRefresh.Text = $L.refresh
    $menuItemDash.Text = $L.dashboard
    $menuItemCopy.Text = $L.copyLine
    $menuItemClose.Text = $L.close
    $form.Invalidate()
  })
$timer.Start()

$form.Add_Shown({
    Get-Snapshot
    $form.Invalidate()
    if ($OpenDashboard) { Start-Process $baseUrl }
  })
$form.Add_FormClosed({ $timer.Stop(); Save-Position })

# When a process is launched hidden (Start-Process -WindowStyle Hidden, a job
# runner, a scheduled task), the startup show-state can leak onto the first
# window the process creates and WinForms will honour it. Force the bar visible
# and topmost explicitly so the launcher's show-state never matters.
Add-Type -Namespace UsageHud -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int X, int Y, int cx, int cy, uint flags);
'@

$SW_SHOW = 5
$HWND_TOPMOST = [IntPtr](-1)
$SWP_SHOWWINDOW = 0x0040
$SWP_NOACTIVATE = 0x0010

[void]$form.Show()
[void][UsageHud.Native]::ShowWindow($form.Handle, $SW_SHOW)
[void][UsageHud.Native]::SetWindowPos($form.Handle, $HWND_TOPMOST,
  $form.Location.X, $form.Location.Y, $form.Width, $form.Height,
  ($SWP_SHOWWINDOW -bor $SWP_NOACTIVATE))

[System.Windows.Forms.Application]::Run()
