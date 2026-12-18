# Run in a dedicated Windows PowerShell 5.1 process after building.
$ErrorActionPreference='Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
$exe=(Get-ChildItem dist\*窗.exe).FullName
$asm=[Reflection.Assembly]::LoadFile($exe)
$dir=(New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([Guid]::NewGuid().ToString()))).FullName
$env:CODEX_HOME=$dir
function RedirectField($type,$name,$value){
 $f=$asm.GetType("CcckyHud.$type").GetField($name,[Reflection.BindingFlags]'Static,NonPublic,Public')
 $f.SetValue($null,$value)
 if($f.GetValue($null) -ne $value){throw $name}
}
RedirectField BarForm PosDir $dir
RedirectField BarForm PosFile "$dir\window.json"
RedirectField AppSettings Dir $dir
RedirectField AppSettings File "$dir\settings.json"
RedirectField Log Path "$dir\hud.log"
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
function AssertHud($condition,$message){if(!$condition){throw $message}}
function ResizeHud([bool]$small){$bar.GetType().GetMethod('ResizeBar',$flags).Invoke($bar,@($small))}
function SaveHud {$bar.GetType().GetMethod('SavePosition',$flags).Invoke($bar,$null)}
$state=New-Object CcckyHud.HudState
$s=New-Object CcckyHud.AppSettings
$s.ShowBar=$false
$s.Save()
$a=[Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$bar=New-Object CcckyHud.BarForm($state,8724,$s.Anchor,820,350)
try{
 foreach($anchor in 'TopLeft','TopRight','BottomLeft','BottomRight'){
  $s.Anchor=$anchor
  $bar.ApplySettings($s)
  $pos=$bar.Location
  AssertHud ($bar.Width -eq 352 -and $bar.Height -eq 38) 'mini'
  foreach($width in 420,600,820,1600){
   $s.Width=$width
   $bar.ApplySettings($s)
   ResizeHud $false
   AssertHud ($bar.Width -eq [Math]::Min($width,$a.Width) -and $bar.Height -eq 94 -and $a.Contains($bar.Bounds)) 'bounds'
   SaveHud
   $p=Get-Content "$dir\window.json"|ConvertFrom-Json
   AssertHud ($p.left -eq $pos.X -and $p.top -eq $pos.Y -and $p.mini) 'save while open'
   ResizeHud $true
   AssertHud ($bar.Location -eq $pos) 'restore'
  }
 }
 $bar.Location=New-Object Drawing.Point(($a.X+91),($a.Y+81))
 $pos=$bar.Location
 $s.HoldMs=500
 $bar.ApplySettings($s)
 AssertHud ($bar.Location -eq $pos) 'settings'
 $copy=New-Object CcckyHud.BarForm($state,8724,$s.Anchor,820,350)
 AssertHud ($copy.Location -eq $pos) 'restart'
 $copy.Dispose()
 'PASS 4 anchors x 4 widths, save, settings and restart'
 $s.Width=820
 $bar.ApplySettings($s)
 $origin=$bar.Bounds
 $method=$bar.GetType().GetMethod('ResizeBarCore',$flags)
 $tick=$bar.GetType().GetMethod('MotionTick',$flags)
 $moving=$bar.GetType().GetField('moving',$flags)
 $frames=0
 foreach($fold in $false,$true,$false,$true){
  $method.Invoke($bar,@($fold,$true))
  $prior=$bar.Width
  while($moving.GetValue($bar)){
   [Threading.Thread]::Sleep(15)
   $tick.Invoke($bar,$null)
   AssertHud (($fold -and $bar.Width -le $prior) -or (!$fold -and $bar.Width -ge $prior)) 'monotonic motion'
   $image=New-Object Drawing.Bitmap($bar.Width,$bar.Height)
   $bar.DrawToBitmap($image,$bar.ClientRectangle)
   $image.Dispose()
   $prior=$bar.Width
   $frames++
   AssertHud ($frames -lt 200) 'timeout'
  }
  if($fold){AssertHud ($bar.Bounds -eq $origin) 'animation position'}
 }
 "PASS animation frames: $frames"
 $method.Invoke($bar,@($false,$true))
 $bar.ApplySettings($s)
 AssertHud (!$moving.GetValue($bar) -and $bar.Bounds -eq $origin) 'interrupted'
 'PASS interrupted transition'
 $h=$bar.Handle
 AssertHud (!$bar.Visible) 'hidden startup'
 'Ctrl+Alt+U registered: '+$bar.GetType().GetField('_hotkeyRegistered',$flags).GetValue($bar)
 $ctx=New-Object CcckyHud.HudContext($bar,$null,$state,$s,$exe)
 foreach($expected in $true,$false){
  $m=[Windows.Forms.Message]::Create($h,0x312,[IntPtr]0xB1C,[IntPtr]0)
  $bar.GetType().GetMethod('WndProc',$flags).Invoke($bar,@($m))
  AssertHud ($bar.Visible -eq $expected -and !$s.ShowBar -and ![CcckyHud.AppSettings]::Load().ShowBar) 'toggle'
 }
 'PASS hidden startup, simulated WM_HOTKEY show/hide, persisted preference'
}finally{
 if($ctx){$ctx.Quit()}
 $bar.Dispose()
 foreach($name in 'hud.log','window.json','settings.json'){Remove-Item -LiteralPath "$dir\$name" -ErrorAction SilentlyContinue}
 [IO.Directory]::Delete($dir)
}
