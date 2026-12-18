$ErrorActionPreference='Stop'
$asm=[Reflection.Assembly]::LoadFile((Get-ChildItem dist\*窗.exe).FullName)
$env:CODEX_HOME=Join-Path $env:TEMP ([guid]::NewGuid().ToString())
$folder=New-Item -ItemType Directory -Path "$env:CODEX_HOME\sessions" -Force
$file=Join-Path $folder 'rollout-test.jsonl'
$utf=New-Object System.Text.UTF8Encoding($false)
function AddRecord($type,$p,$time=(Get-Date)){
 $record=@{type=$type;payload=$p;timestamp=$time.ToUniversalTime().ToString('o')} | ConvertTo-Json -Depth 6 -Compress
 [IO.File]::AppendAllText($file,$record+"`n",$utf)
}
function AssertValue($val,$expected){ if($val -ne $expected){throw "Expected $expected, got $val"} }
$port=Get-Random -Minimum 25220 -Maximum 35900
$service=New-Object CcckyHud.Dashboard((New-Object CcckyHud.HudState),$port)
try{
 AddRecord session_meta @{id='test'}
 AddRecord event_msg @{type='task_started';turn_id='a'}
 AddRecord token_usage_record @{model='A';usage=@{input_tokens=60;cached_input_tokens=50;output_tokens=20}} (Get-Date).AddDays(-1)
 AddRecord event_msg @{type='item_completed';item=@{type='McpToolCall';server='demo';tool='render';status='failed';arguments='OMIT_PAYLOAD'};started_at_ms=300;completed_at_ms=430}
 AddRecord event_msg @{type='skill_invoked';name='sample'}
 AddRecord event_msg @{type='item_completed';item=@{type='AgentMessage'};started_at_ms=550;completed_at_ms=1550}
 AddRecord token_usage_record @{model='B';usage=@{input_tokens=70;cached_input_tokens=55;output_tokens=12}}
 AssertValue $service.Start() $true
 $base="http://127.0.0.1:$port"
 $page=(Invoke-WebRequest -UseBasicParsing $base).Content
 AssertValue ($page.Contains('analysisPanel')) $true
 $r=Invoke-RestMethod "$base/api/insights"
 AssertValue $r.errors 0
 AssertValue $r.persistent $true
 $rows=$r.files[0].rows
 AssertValue $rows.Count 4
 AssertValue ($rows|Where-Object label -eq B).decoded 12
 AssertValue ($rows|Where-Object label -eq B).ms 1000
 AssertValue ($rows|Where-Object kind -eq tool).failed 1
 AssertValue ($rows|Where-Object kind -eq tool).ms 130
 AssertValue ($rows|Where-Object kind -eq skill).calls 1
 AssertValue (($r|ConvertTo-Json -Depth 8).Contains('OMIT_PAYLOAD')) $false
 AssertValue (Invoke-RestMethod "$base/api/insights").scanned 0
 AddRecord token_usage_record @{model='B';usage=@{output_tokens=5}}
 Start-Sleep -Milliseconds 1100
 $r=Invoke-RestMethod "$base/api/insights"
 AssertValue ($r.files[0].rows|Where-Object label -eq B).output 17
 [IO.File]::WriteAllText($file,'',$utf)
 AddRecord token_usage_record @{model='C';usage=@{output_tokens=3}}
 Start-Sleep -Milliseconds 1100
 $r=Invoke-RestMethod "$base/api/insights"
 AssertValue $r.files[0].rows.Count 1
 AssertValue $r.files[0].rows[0].output 3
 Write-Output 'PASS HTTP, model split, decode time, tool failure, skill, privacy, cache, append, truncation'
} finally {
 $service.Stop()
 Remove-Item -LiteralPath $file
 Remove-Item -LiteralPath $folder.FullName
 Remove-Item -LiteralPath $env:CODEX_HOME
}
