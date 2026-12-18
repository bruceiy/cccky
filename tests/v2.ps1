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
try{
 AddRecord session_meta @{id='test'}
 AddRecord event_msg @{type='task_started';turn_id='a'}
 AddRecord response_item @{type='function_call';name='exec_command'}
 $f=New-Object CcckyHud.RolloutFollower
 $f.SwitchTo($file)
 function MeasurePhase { $null=$f.Poll(); [CcckyHud.Metrics]::Compute($f.Events) }
 AssertValue (MeasurePhase).Phase '执行命令'
 AssertValue (MeasurePhase).Activity(180001) '暂无新记录'
 AddRecord response_item @{type='function_call_output'}
 AssertValue (MeasurePhase).Phase '工具已返回'
 AddRecord event_msg @{type='task_complete'}
 AssertValue (MeasurePhase).Phase '已完成'
 AddRecord token_usage_record @{usage=@{output_tokens=21}} (Get-Date).AddDays(-1)
 AddRecord token_usage_record @{usage=@{output_tokens=7}}
 $today=$asm.GetType('CcckyHud.DailyTotals').GetMethod('Read')
 AssertValue ($today.Invoke($null,$null)|ConvertFrom-Json).dout 7
 AddRecord token_usage_record @{usage=@{output_tokens=5}}
 Start-Sleep -Milliseconds 1100
 AssertValue ($today.Invoke($null,$null)|ConvertFrom-Json).dout 12
 AssertValue ($today.Invoke($null,$null)|ConvertFrom-Json).dout 12
 Write-Output 'PASS phase, inactivity, completion, midnight, append, repeat'
} finally {
 Remove-Item -LiteralPath $file
 Remove-Item -LiteralPath $folder.FullName
 Remove-Item -LiteralPath $env:CODEX_HOME
}
