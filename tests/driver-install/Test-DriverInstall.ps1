# 使い捨てのGitHub Actions環境で、ビルド済みドライバーの導入、録音、削除を試す。
# 証明書とドライバーを入れるため、普段使うPCでは実行しない。
param(
    [Parameter(Mandatory)] [string] $PackageRoot,  # .sys、.inf、.catを探すフォルダー
    [Parameter(Mandatory)] [string] $HardwareId,
    [Parameter(Mandatory)] [string] $Devcon,
    [Parameter(Mandatory)] [string] $Tools,        # hwrec、hwprobe、hwtone、hwmicsendのあるフォルダー
    [ValidateSet('Debug', 'Release')] [string] $Configuration,
    [string] $SecondHardwareId,
    [switch] $VirtualMic                           # 送信プログラムを使う条件も行う
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or -not $env:RUNNER_TEMP) {
    throw 'GitHubが用意する使い捨ての環境でだけ実行できる'
}

if ($VirtualMic -and ($HardwareId -ne 'ROOT\HwSoundMixVirtualMic' -or
    $SecondHardwareId -ne 'ROOT\HwSoundMixVirtualMic2' -or -not $Configuration)) {
    throw '2本のハードウェアIDとビルド構成が必要'
}
$micIds = @{ 1 = $HardwareId; 2 = $SecondHardwareId }
$selectedMic = 1
$rebootPending = $false
$children = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
$results = [System.Collections.Generic.List[object]]::new()
# $Passedは、合格が$true、不合格が$false、この環境で判定できないものが$null。
function Add-Result([string] $Name, [Nullable[bool]] $Passed, [string] $Detail) {
    $verdict = if ($null -eq $Passed) { '未判定' } elseif ($Passed) { '合格' } else { '不合格' }
    $script:results.Add([pscustomobject]@{ Name = $Name; Verdict = $verdict; Detail = $Detail })
    Write-Host "[$verdict] $Name : $Detail"
}
function Get-Endpoints { @(Get-PnpDevice -Class AudioEndpoint -PresentOnly -ErrorAction SilentlyContinue | ForEach-Object FriendlyName | Sort-Object) }
function Get-PackageName { @(Get-WindowsDriver -Online | Where-Object { (Split-Path $_.OriginalFileName -Leaf) -eq $inf.Name } | ForEach-Object Driver) }
function Get-DriverState { (Get-CimInstance Win32_SystemDriver | Where-Object { $_.PathName -like "*\$($sys.Name)" }).State }
function Get-TestDevice { Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains $HardwareId -or ($VirtualMic -and $_.HardwareID -contains $SecondHardwareId) } }
function Try-GetRecordingNames {
    $lines = @(& "$Tools\hwrec.exe" list 2>$null)
    [pscustomobject]@{ Ok = ($LASTEXITCODE -eq 0); Names = @($lines | Where-Object { $_ }) }
}
function Get-RecordingNames {
    $res = Try-GetRecordingNames
    if (-not $res.Ok) { throw '録音デバイスの一覧を取得できない' }
    $res.Names
}

$recordings = New-Item -ItemType Directory -Force "$env:RUNNER_TEMP\recordings"
function Start-Tool([string] $Exe, [string[]] $Arguments, [switch] $Recorder) {
    $info = [System.Diagnostics.ProcessStartInfo]::new("$Tools\$Exe")
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $Arguments | ForEach-Object { $info.ArgumentList.Add($_) }
    $process = [System.Diagnostics.Process]::Start($info)
    $script:children.Add($process)
    # 終了待ちの間に長いJSONやエラー出力でパイプを塞がない。録音だけは開始通知を分ける。
    $process | Add-Member StderrTask ($process.StandardError.ReadToEndAsync())
    if ($Recorder) {
        $process | Add-Member StartTask ($process.StandardOutput.ReadLineAsync())
    } else {
        $process | Add-Member StdoutTask ($process.StandardOutput.ReadToEndAsync())
    }
    $process
}
function Receive-ToolOutput($Process) {
    $null = $Process.StderrTask.GetAwaiter().GetResult()
    $Process.StdoutTask.GetAwaiter().GetResult()
}
function Wait-Tool($Process, [int] $TimeoutSeconds = 90) {
    if (-not $Process.WaitForExit($TimeoutSeconds * 1000)) { $Process.Kill(); throw 'プログラムが時間内に終わらない' }
    $text = (Receive-ToolOutput $Process).Trim()
    try { $json = $text | ConvertFrom-Json }
    catch { throw 'プログラムの出力がJSONではない' }
    Write-Host "  exit $($Process.ExitCode) $($json.result) $($json.error)"
    [pscustomobject]@{ Code = $Process.ExitCode; Json = $json }
}
# 録音が実際に始まるまで待つ。録音プログラムは、開始した時刻を最初の行に出す。
function Start-Recording([string] $Name, [int] $Seconds, [int] $Mic = $script:selectedMic, [switch] $NoWait) {
    $target = if ($VirtualMic) { $micNames[$Mic] } else { $script:micName }
    $process = Start-Tool 'hwrec.exe' @('record', $target, "$Seconds", "$recordings\$Name.wav") -Recorder
    if ($NoWait) { return $process }
    Wait-RecordingStart $process
}
function Wait-RecordingStart($Process) {
    $line = $process.StartTask
    if (-not $line.Wait(15000)) { throw '録音が始まらない' }
    $process | Add-Member StdoutTask ($process.StandardOutput.ReadToEndAsync())
    try { $first = $line.Result | ConvertFrom-Json }
    catch { throw '録音開始通知がJSONではない' }
    $started = $first.startedUtc
    if (-not $started -or $first.result) { throw '録音を始められない' }
    $process | Add-Member StartedUtc ([DateTime]$started).ToUniversalTime()
    $process
}
function Test-Tone([string] $Name, [int] $Repeat = 1) {
    $options = @('analyze', "$recordings\$Name.wav", '--min-tail', '2.5', '--json')
    if ($Repeat -gt 1) { $options += '--repeat', "$Repeat" }
    Wait-Tool (Start-Tool 'hwtone.exe' $options)
}
function Start-Sender([int] $Delay, [int] $Repeat, [int] $Mic = $script:selectedMic) { Start-Tool 'hwmicsend.exe' @('--mic', "$Mic", '--delay', "$Delay", '--wait', '30', '--repeat', "$Repeat", '--json') }

# 導入し、読み込みと録音デバイスの表示まで確かめる。
function Install-Driver([string] $Label) {
    & $Devcon install $inf.FullName $HardwareId | Out-Host
    $devconCode = $LASTEXITCODE
    Start-Sleep 5
    $script:device = Get-TestDevice | Select-Object -First 1
    $problem = if ($device) { (Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName DEVPKEY_Device_ProblemCode).Data }
    Add-Result $Label ($devconCode -eq 0 -and $device.Status -eq 'OK') "devcon $devconCode, 状態 $($device.Status), 問題コード $problem"
    $state = Get-DriverState
    Add-Result "$($Label): 読み込み" ($state -eq 'Running') "$($sys.Name) $state"
    if ($device.Status -ne 'OK') {
        Get-Content "$env:windir\INF\setupapi.dev.log" -Tail 120 | Out-Host
        Get-WinEvent -LogName Microsoft-Windows-CodeIntegrity/Operational -MaxEvents 10 -ErrorAction SilentlyContinue | Format-List Id, Message | Out-Host
    }
    $script:micName = Wait-Microphone
    Write-Host "音声デバイス: $((Get-Endpoints) -join ' / ')"
    Add-Result "$($Label): 録音デバイスの表示" ([bool]$micName) $micName
    if (-not $micName) { throw '録音デバイスが現れないため、録音の試験へ進めない' }
}
function Wait-Microphone {
    for ($i = 0; $i -lt 20; $i++) {
        $res = Try-GetRecordingNames
        if ($res.Ok) {
            $name = $res.Names | Where-Object { $_ -notin $beforeNames } | Select-Object -First 1
            if ($name) { return $name }
        }
        Start-Sleep 1
    }
}
function Wait-MicrophoneGone([string] $Name = $script:micName) {
    for ($i = 0; $i -lt 40; $i++) {
        $res = Try-GetRecordingNames
        if ($res.Ok -and $Name -notin $res.Names) { return $true }
        Start-Sleep -Milliseconds 500
    }
    $false
}
function Uninstall-Driver([string] $Label, [switch] $Cleanup) {
    $codes = @()
    $devices = @(Get-TestDevice)
    $packages = @(Get-PackageName)
    if ($VirtualMic -and -not $Cleanup -and ($devices.Count -ne 2 -or $packages.Count -ne 1)) {
        throw "$Label 削除前の台数またはパッケージ数が不正"
    }
    foreach ($item in $devices) {
        pnputil /remove-device $item.InstanceId | Out-Null
        $codes += $LASTEXITCODE
        if ($VirtualMic -and -not $Cleanup -and $LASTEXITCODE -ne 0) { throw "$Label デバイス削除 $LASTEXITCODE" }
    }
    if ($VirtualMic -and -not $Cleanup -and @(Get-TestDevice).Count -ne 0) {
        throw "$Label パッケージ削除前にデバイスが残っている"
    }
    foreach ($name in $packages) {
        if ($VirtualMic -and -not $Cleanup) { pnputil /delete-driver $name | Out-Null }
        else { pnputil /delete-driver $name /uninstall | Out-Null }
        $codes += $LASTEXITCODE
        if ($VirtualMic -and -not $Cleanup -and $LASTEXITCODE -ne 0) { throw "$Label パッケージ削除 $LASTEXITCODE" }
    }
    Start-Sleep 5
    $left = @(Get-TestDevice).Count
    $package = @(Get-PackageName).Count
    $state = Get-DriverState
    $rec = Try-GetRecordingNames
    $same = $rec.Ok -and -not (Compare-Object @($before) @(Get-Endpoints)) -and -not (Compare-Object @($beforeNames) @($rec.Names))
    $passed = -not ($codes | Where-Object { $_ -ne 0 }) -and $left -eq 0 -and $package -eq 0 -and ($null -eq $state -or $state -eq 'Stopped') -and $same
    # 録音中に無効化や削除をすると、Windowsの再起動まで完了しない。この環境では再起動できない。
    if ($rebootPending -and -not ($codes | Where-Object { $_ -notin 0, 3010 })) { $passed = $null }
    Add-Result $Label $passed "$(if ($rebootPending) { '再起動待ち。' })pnputil $($codes -join ','), 残ったデバイス $left, 残ったパッケージ $package, ドライバー $(if ($state) { $state } else { 'なし' }), 音声デバイスの一覧は導入前と$(if ($same) { '同じ' } else { '違う' })"
    if ($VirtualMic -and -not $Cleanup -and -not $passed) { throw "$Label 導入前の状態に戻っていない" }
}
# サンプルは正弦波、仮想マイクは送信していないので無音になる。
function Test-Recording([string] $Label, [string] $File) {
    $record = Wait-Tool (Start-Recording $File 6)
    $json = $record.Json
    if ($VirtualMic) {
        Add-Result $Label ($record.Code -eq 0 -and $json.frames -eq 288000 -and $json.maxAbs -eq 0) "最大値 $($json.maxAbs)"
        return
    }
    # サンプルのマイクは、RAWモードで1000 Hz、それ以外で2000 Hzを出す。
    $near = @(1000, 2000 | Where-Object { [Math]::Abs($json.lastSecondHz - $_) -le 5 }).Count
    Add-Result $Label ($record.Code -eq 0 -and $json.maxAbs -gt 0.1 -and $near) "$($json.lastSecondHz) Hz, $($json.rmsDbfs) dBFS, $($json.frames) フレーム"
}
function Test-Interrupted([string] $Action) {
    $seconds = 10
    $recorder = Start-Recording "case22_$Action" $seconds
    Start-Sleep 4
    pnputil "/$Action" $device.InstanceId | Out-Host
    $pnp = $LASTEXITCODE
    $record = Wait-Tool $recorder
    $frames = $record.Json.frames
    # サンプルで録音が最後まで続いたなら、デバイスは止まっていない。
    $stopped = $frames -gt 0 -and $frames -lt $seconds * 48000
    $completed = $record.Code -eq 0 -and $frames -eq $seconds * 48000
    $passed = $pnp -eq 0 -and $stopped
    if ($pnp -eq 3010) {
        $script:rebootPending = $true
        if ($completed -or $stopped) { $passed = $null }
    }
    Add-Result "録音中の $Action" $passed "pnputil $pnp、録音 $frames フレーム"
}
function Test-Sent($Sent) { Test-CleanSend $Sent 1 }
function Format-Sent($Sent) { "$($Sent.Json.result) $($Sent.Json.error), 送信 $($Sent.Json.sentFrames), 不足 $($Sent.Json.silenceFrames), あふれ $($Sent.Json.overrunFrames)" }
function Test-Normal([string] $Label, [string] $File, [int] $Mic = $script:selectedMic) {
    $sender = Start-Sender 3 1 $Mic
    Start-Sleep 1
    $recorder = Start-Recording $File 14 $Mic
    $sent = Wait-Tool $sender
    $record = Wait-Tool $recorder
    $tone = Test-Tone $File
    Add-Result $Label ((Test-Sent $sent) -and $record.Code -eq 0 -and $tone.Code -eq 0) "$(Format-Sent $sent), 録音 $($record.Json.result), 判定 $($tone.Json.result) $($tone.Json.channels.codes -join ',')"
}
# 受け入れテストの条件16、18〜21。
function Test-Sender([string] $Suffix) {
    Test-Normal "条件16$Suffix" "case16$Suffix"

    # 録音開始の1秒後から、440 Hz、無音、880 Hz、無音を1秒ずつ繰り返す。5.5秒は440 Hzの途中。
    $sender = Start-Sender 1 10
    Start-Sleep 1
    $recorder = Start-Recording "case18$Suffix" 12
    $wait = 5500 - ([DateTime]::UtcNow - $recorder.StartedUtc).TotalMilliseconds
    Start-Sleep -Milliseconds ([Math]::Max(0, [int]$wait))
    $running = -not $sender.HasExited
    $killedMs = ([DateTime]::UtcNow - $recorder.StartedUtc).TotalMilliseconds
    $sender.Kill()
    $exited = $sender.WaitForExit(5000)
    if ($exited) { $null = Receive-ToolOutput $sender }
    $record = Wait-Tool $recorder
    # 強制終了時点で録音側のバッファーへ渡済みの音は取り消せない。
    # 5回の実行（計10件）の実測は 0〜5 ms。hwrec の waveIn 1ブロック（50 ms）と
    # 共有モードの周期・終了処理の余裕（50 ms）を足した 100 ms を上限とする。
    $late = $record.Json.lastSoundMs - $killedMs
    Add-Result "条件18$Suffix" ($running -and $exited -and $record.Code -eq 0 -and $null -ne $record.Json.lastSoundMs -and $late -gt -150 -and $late -lt 100) `
        "強制終了から最後の音まで $([Math]::Round($late)) ms, 録音 $($record.Json.result) $($record.Json.frames) フレーム"

    Test-Normal "条件19$Suffix" "case19$Suffix"

    $sender = Start-Sender 3 1
    Start-Sleep 1
    $recorder = Start-Recording "case20$Suffix" 14
    $second = Wait-Tool (Start-Sender 1 1)
    $sent = Wait-Tool $sender
    $record = Wait-Tool $recorder
    $tone = Test-Tone "case20$Suffix"
    Add-Result "条件20$Suffix" ($second.Code -eq 3 -and $second.Json.error -eq 'IN_USE' -and (Test-Sent $sent) -and $record.Code -eq 0 -and $tone.Code -eq 0) `
        "2つ目 $($second.Json.error), 1つ目 $(Format-Sent $sent), 録音 $($record.Json.result), 判定 $($tone.Json.result) $($tone.Json.channels.codes -join ',')"

    $sender = Start-Sender 1 5
    Start-Sleep 1
    $first = Wait-Tool (Start-Recording "case21_1$Suffix" 4)
    $sent = Wait-Tool $sender
    $record = Wait-Tool (Start-Recording "case21_2$Suffix" 5)
    Add-Result "条件21$Suffix" ($first.Code -eq 0 -and $sent.Code -eq 1 -and $sent.Json.error -eq 'INTERRUPTED' -and $sent.Json.sentFrames -gt 0 -and
        $record.Code -eq 0 -and $record.Json.frames -eq 240000 -and $record.Json.maxAbs -eq 0) `
        "$(Format-Sent $sent), 2回目の録音 $($record.Json.frames) フレーム, 最大値 $($record.Json.maxAbs)"
}
# 受け入れテストの条件23。録音していないときと録音中に、仕様外の要求と乱数の入力を送る。
function Test-Invalid([string] $Suffix, [int] $Mic) {
    $idle = Wait-Tool (Start-Tool 'hwprobe.exe' @('idle', '10', "$Mic"))
    Add-Result "条件23$Suffix 録音なし" ($idle.Code -eq 0 -and $idle.Json.failureCount -eq 0) (Format-Probe $idle)

    $seconds = 40
    $recorder = Start-Recording "case23$Suffix" $seconds $Mic
    $probe = Wait-Tool (Start-Tool 'hwprobe.exe' @('capture', '10', "$Mic"))
    $during = -not $recorder.HasExited
    $record = Wait-Tool $recorder
    Add-Result "条件23$Suffix 録音中" ($probe.Code -eq 0 -and $probe.Json.failureCount -eq 0 -and $during -and $record.Code -eq 0 -and $record.Json.frames -eq $seconds * 48000) `
        "$(Format-Probe $probe), 録音 $($record.Json.result) $($record.Json.frames) フレーム"

    Test-Normal "条件23$Suffix の後の通常録音" "case23_after$Suffix" $Mic
}
function Format-Probe($Probe) {
    $json = $Probe.Json
    "$($json.result) $($json.error), 決まった検査 $($json.cases)件, 乱数 $($json.randomCalls)件, 期待と違う結果 $($json.failureCount)件 $($json.failures -join ' / ')"
}
# 2本版。インスタンス番号や列挙順でマイクを決めない。
function Get-MicDevice([int] $Mic) {
    @(Get-TestDevice) | Where-Object { $_.HardwareID -contains $micIds[$Mic] }
}
function Get-HealthyMic([int] $Mic) {
    $found = @(Get-MicDevice $Mic)
    if ($found.Count -ne 1 -or $found[0].Status -ne 'OK' -or
        (Get-PnpDeviceProperty -InstanceId $found[0].InstanceId -KeyName DEVPKEY_Device_ProblemCode).Data -ne 0) {
        throw "Mic $Mic が1台だけ正常に動作する条件を満たさない"
    }
    $found[0]
}
function Wait-Pair {
    # hwrec は名前を再検索してから番号で開く。順番を含めて3回連続で同じ一覧を待つ。
    $stable = 0
    $previous = $null
    for ($i = 0; $i -lt 50; ++$i) {
        $res = Try-GetRecordingNames
        $one = @($res.Names | Where-Object { $_ -match 'HW Mix Mic 1(?!\d)' })
        $two = @($res.Names | Where-Object { $_ -match 'HW Mix Mic 2(?!\d)' })
        $key = $res.Names -join [char]0
        if ($res.Ok -and $res.Names.Count -eq ($beforeNames.Count + 2) -and
            $one.Count -eq 1 -and $two.Count -eq 1 -and $one[0] -cne $two[0]) {
            if ($key -ceq $previous) { ++$stable } else { $stable = 1 }
            if ($stable -ge 3) {
                $script:micNames = @{ 1 = $one[0]; 2 = $two[0] }
                return
            }
        } else { $stable = 0 }
        $previous = $key
        Start-Sleep -Milliseconds 500
    }
    throw '2本の録音端点を一意に識別できないか、一覧が安定しない'
}
function Invoke-Pnp([string] $Action, [string] $Instance, [switch] $FinalDisable) {
    pnputil "/$Action" $Instance | Out-Null
    $code = $LASTEXITCODE
    if ($FinalDisable -and $code -eq 3010) { $script:rebootPending = $true }
    elseif ($code -ne 0) { throw "pnputil $Action 失敗 ($code)" }
    $code
}
function Add-Mic([int] $Mic) {
    & $Devcon install $inf.FullName $micIds[$Mic] | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Mic $Mic の導入に失敗 (devcon $LASTEXITCODE)" }
}
function Install-Pair([int[]] $Order, [string] $Label) {
    foreach ($mic in $Order) { Add-Mic $mic }
    Wait-Pair
    foreach ($mic in $Order) { $null = Get-HealthyMic $mic }
    $rest = @(Get-RecordingNames | Where-Object { $_ -notin $micNames.Values })
    $ok = -not (Compare-Object $beforeNames $rest) -and (Get-DriverState) -eq 'Running' -and @(Get-PackageName).Count -eq 1 -and
        @(Get-Endpoints).Count -eq ($before.Count + 2)
    Add-Result "M2 条件8 $Label" $ok "導入順 $($Order -join ' → ')、$($micNames[1]) / $($micNames[2])"
    if (-not $ok) { throw '導入状態が不正' }
}
function Test-Complete($Record, [int] $Seconds) {
    $Record.Code -eq 0 -and $Record.Json.frames -eq (48000 * $Seconds)
}
function Test-CleanSend($Sent, [int] $Repeat) {
    $Sent.Code -eq 0 -and $Sent.Json.result -ceq 'ok' -and $null -eq $Sent.Json.error -and
        (Test-CountValue $Sent.Json.sentFrames) -and $Sent.Json.sentFrames -eq (192000 * $Repeat - 48000) -and
        (Test-CountValue $Sent.Json.silenceFrames) -and $Sent.Json.silenceFrames -eq 0 -and
        (Test-CountValue $Sent.Json.overrunFrames) -and $Sent.Json.overrunFrames -eq 0
}
function Test-PairTone([int] $Mic, [string] $Tag, [switch] $Both) {
    $other = 3 - $Mic
    $case = if ($Both) { 10 } else { 9 }
    $file = "pair$($case)_$($Tag)_$Mic"
    for ($attempt = 1; $attempt -le 3; ++$attempt) {
        Wait-Pair
        $a = Start-Sender 3 1 $Mic
        if ($Both) { $b = Start-Sender 4 1 $other }
        Start-Sleep 1
        # 両方を起動してから開始通知を読む。条件9でも送信区間の全体を両方で録音する。
        $ra = Start-Recording $file 12 $Mic -NoWait
        $rb = Start-Recording "$($file)_peer" 12 $other -NoWait
        $ra = Wait-RecordingStart $ra
        $rb = Wait-RecordingStart $rb
        $delta = [Math]::Abs(($ra.StartedUtc - $rb.StartedUtc).TotalMilliseconds)
        Write-Host "条件$case 試行 $attempt 録音開始差 $delta ms"
        $sa = Wait-Tool $a
        if ($Both) { $sb = Wait-Tool $b }
        $wa = Wait-Tool $ra
        $wb = Wait-Tool $rb
        if ($delta -gt 500) {
            if ($attempt -eq 3) { throw "条件$case 録音開始差が3回とも500 msを超えた" }
            continue
        }
        $ok = (Test-Complete $wa 12) -and (Test-Complete $wb 12) -and
            (Test-Sent $sa) -and (Test-Tone $file).Code -eq 0
        $detail = "開始差 $delta ms、Mic $Mic $(Format-Sent $sa)"
        if ($Both) {
            $ok = $ok -and (Test-Sent $sb) -and (Test-Tone "$($file)_peer").Code -eq 0
            $detail += "、Mic $other $(Format-Sent $sb)"
        } else {
            $ok = $ok -and $wb.Json.maxAbs -eq 0
            $detail += "、Mic $other 最大値 $($wb.Json.maxAbs)"
        }
        Add-Result "M2 条件$case $Tag" $ok $detail
        return
    }
}
# JSONの欠落や文字列を数値の0として扱わない。
function Test-CountValue($Value) {
    ($Value -is [long] -or $Value -is [int]) -and $Value -ge 0
}
function Test-OverrunStatistics($Json) {
    $stats = $Json.overrun
    if (-not (Test-CountValue $Json.overrunFrames) -or $Json.overrunFrames -gt 1440 -or
        -not (Test-CountValue $stats.events) -or $stats.events -gt 3 -or
        -not (Test-CountValue $stats.maxEventFrames) -or
        -not (Test-CountValue $stats.maxBurstFrames) -or $stats.maxBurstFrames -gt 960 -or
        $stats.truncated -isnot [bool] -or $stats.truncated -or
        $stats.items -isnot [array] -or $stats.events -ne $stats.items.Count -or
        $null -eq $stats.PSObject.Properties['firstMs'] -or $null -eq $stats.PSObject.Properties['lastMs'] -or
        ($stats.startedUtc -isnot [datetime] -and $stats.startedUtc -isnot [string])) { return $false }
    try { $null = [DateTimeOffset]$stats.startedUtc } catch { return $false }
    if ($stats.events -eq 0) {
        return $Json.overrunFrames -eq 0 -and $stats.maxEventFrames -eq 0 -and $stats.maxBurstFrames -eq 0 -and
            $null -eq $stats.firstMs -and $null -eq $stats.lastMs
    }
    if (-not (Test-CountValue $stats.firstMs) -or -not (Test-CountValue $stats.lastMs)) { return $false }
    $total = $largest = $burst = $maxBurst = $left = $previous = 0
    foreach ($item in $stats.items) {
        if (-not (Test-CountValue $item.frames) -or $item.frames -eq 0 -or $item.frames -gt 960 -or
            -not (Test-CountValue $item.atMs) -or $item.atMs -lt $previous -or
            -not (Test-CountValue $item.pollGapMs) -or $item.pollGapMs -gt ($item.atMs - $previous) -or
            -not (Test-CountValue $item.progressFrames) -or $item.operation -cnotin 'status','write') { return $false }
        $previous = $item.atMs
        $total += $item.frames
        if ($item.frames -gt $largest) { $largest = $item.frames }
        # MicSenderと同じ100 ms窓 (t - 100, t] で明細から最大値を再計算する。
        while ($stats.items[$left].atMs -le ($item.atMs - 100)) {
            $burst -= $stats.items[$left].frames
            ++$left
        }
        $burst += $item.frames
        if ($burst -gt $maxBurst) { $maxBurst = $burst }
    }
    $Json.overrunFrames -eq $total -and $stats.maxEventFrames -eq $largest -and
        $stats.maxBurstFrames -eq $maxBurst -and $stats.firstMs -eq $stats.items[0].atMs -and
        $stats.lastMs -eq $stats.items[-1].atMs
}
function Test-ContinuingSend($Sent, $Record, $Tone, $Peer) {
    $json = $Sent.Json
    $completed = ($Sent.Code -eq 0 -and $json.result -ceq 'ok' -and $null -eq $json.error -and $json.overrunFrames -eq 0) -or
        ($Sent.Code -eq 1 -and $json.result -ceq 'error' -and $json.error -ceq 'OVERRUN' -and $json.overrunFrames -gt 0)
    if (-not $completed -or -not (Test-CountValue $json.sentFrames) -or $json.sentFrames -ne (192000 * $Peer.Repeat - 48000) -or
        -not (Test-CountValue $json.silenceFrames) -or $json.silenceFrames -ne 0 -or -not (Test-OverrunStatistics $json) -or
        -not (Test-CountValue $Record.Json.frames) -or -not (Test-Complete $Record $Peer.Seconds) -or
        $Record.Json.result -cne 'ok' -or $Record.Json.error -or
        -not (Test-CountValue $Record.Json.lastSoundMs) -or $Record.Json.lastSoundMs -lt (4000 * $Peer.Repeat - 300) -or
        $Tone.Code -ne 0 -or $Tone.Json.result -cne 'pass' -or $Tone.Json.error -or $Tone.Json.sampleRate -ne 48000 -or
        $Tone.Json.channels -isnot [array] -or $Tone.Json.channels.Count -eq 0) { return $false }
    foreach ($channel in $Tone.Json.channels) {
        $loss = $channel.loss
        if ($channel.codes -isnot [array] -or $channel.codes.Count -ne 0 -or
            -not (Test-CountValue $loss.compressedFrames) -or
            -not (Test-CountValue $loss.silencedFrames) -or -not (Test-CountValue $loss.observedFrames) -or
            $loss.observedFrames -ne ($loss.compressedFrames + $loss.silencedFrames) -or
            $loss.observedFrames -gt $json.overrunFrames) { return $false }
    }
    return $true
}
# 操作しない側には操作の前から終了後まで連続送信する。
function Start-Peer([int] $Mic, [int] $Repeat, [string] $File) {
    $seconds = 4 * $Repeat + 5
    if ($seconds -gt 120) { throw '継続側の録音がWAV解析の上限を超える' }
    Wait-Pair
    $send = Start-Sender 1 $Repeat $Mic
    Start-Sleep 1
    $rec = Start-Recording $File $seconds $Mic
    Start-Sleep 2
    [pscustomobject]@{ Send = $send; Rec = $rec; Seconds = $seconds; Repeat = $Repeat; Mic = $Mic; File = $File }
}
function Confirm-Peer($Peer, [string] $Label) {
    $during = -not $Peer.Send.HasExited -and -not $Peer.Rec.HasExited
    $sent = Wait-Tool $Peer.Send 130
    $record = Wait-Tool $Peer.Rec 130
    # あふれ0や送信失敗でも、録音済みのWAVを解析して両方の結果を残す。
    $tone = Test-Tone $Peer.File $Peer.Repeat
    $ok = (Test-ContinuingSend $sent $record $tone $Peer) -and $during
    $stats = $sent.Json.overrun
    $detail = "$(Format-Sent $sent)、録音 $($record.Json.frames) フレーム、操作中の送信 $during"
    $detail += "、events=$($stats.events) overrunFrames=$($sent.Json.overrunFrames) maxBurstFrames=$($stats.maxBurstFrames)"
    $detail += " firstMs=$($stats.firstMs) lastMs=$($stats.lastMs) truncated=$($stats.truncated)"
    $detail += "、hwtone=$($tone.Json.result) $($tone.Json.error)"
    foreach ($channel in $tone.Json.channels) {
        $loss = $channel.loss
        $detail += " [compressedFrames=$($loss.compressedFrames) silencedFrames=$($loss.silencedFrames) observedFrames=$($loss.observedFrames) $($channel.codes -join ',')]"
    }
    Add-Result "$Label 継続側 Mic $($Peer.Mic)" $ok $detail
}
function Test-KillAndReconnect([int] $Mic, [string] $Tag) {
    $peer = Start-Peer (3 - $Mic) 7 "keep11_$Tag"
    $sender = Start-Sender 1 10 $Mic
    Start-Sleep 1
    $rec = Start-Recording "kill_$Tag" 6 $Mic
    $wait = 5500 - ([DateTime]::UtcNow - $rec.StartedUtc).TotalMilliseconds
    Start-Sleep -Milliseconds ([Math]::Max(0, [int]$wait))
    $killed = ([DateTime]::UtcNow - $rec.StartedUtc).TotalMilliseconds
    $sender.Kill()
    if (-not $sender.WaitForExit(5000)) { throw '条件11 強制終了が完了しない' }
    $null = Receive-ToolOutput $sender
    $record = Wait-Tool $rec
    $late = $record.Json.lastSoundMs - $killed
    Add-Result "M2 条件11 強制終了 $Tag" ((Test-Complete $record 6) -and $late -gt -150 -and $late -lt 100) "最後の音まで $late ms"
    Test-Normal "M2 条件11 再接続 $Tag" "restart_$Tag" $Mic
    Confirm-Peer $peer "M2 条件11 $Tag"
}
function Test-StopRecording([int] $Mic, [string] $Tag) {
    $peer = Start-Peer (3 - $Mic) 5 "keep12_$Tag"
    $sender = Start-Sender 1 5 $Mic
    Start-Sleep 1
    $first = Wait-Tool (Start-Recording "stop_$Tag" 4 $Mic)
    $sent = Wait-Tool $sender
    $next = Wait-Tool (Start-Recording "again_$Tag" 5 $Mic)
    $ok = (Test-Complete $first 4) -and $first.Json.maxAbs -gt 0 -and $sent.Code -eq 1 -and
        $sent.Json.error -eq 'INTERRUPTED' -and $sent.Json.sentFrames -gt 0 -and
        (Test-Complete $next 5) -and $next.Json.maxAbs -eq 0
    Add-Result "M2 条件12 $Tag" $ok "$(Format-Sent $sent)、再開時の最大値 $($next.Json.maxAbs)"
    Confirm-Peer $peer "M2 条件12 $Tag"
}
function Test-IdleChanges([int] $Mic, [string] $Tag) {
    $peer = Start-Peer (3 - $Mic) 15 "keep13_$Tag"
    foreach ($action in 'disable-device', 'remove-device') {
        $device = Get-HealthyMic $Mic
        $sender = Start-Sender 1 1 $Mic
        Start-Sleep 2
        if ($sender.HasExited) { throw "条件13 $action 前に送信待ちが終了" }
        $null = Invoke-Pnp $action $device.InstanceId
        $sent = Wait-Tool $sender
        if (-not (Wait-MicrophoneGone $micNames[$Mic])) { throw "条件13 $action で端点が消えない" }
        if ($action -eq 'disable-device') {
            $null = Invoke-Pnp 'enable-device' $device.InstanceId
        } else {
            if (@(Get-MicDevice $Mic).Count) { throw '条件13 デバイスが残っている' }
            Add-Mic $Mic
        }
        Wait-Pair
        $null = Get-HealthyMic $Mic
        Add-Result "M2 条件13 $Tag $action" ($sent.Code -eq 1 -and $sent.Json.error -eq 'DEVICE_LOST') "pnputil 0、$(Format-Sent $sent)"
    }
    Confirm-Peer $peer "M2 条件13 $Tag"
    Test-PairTone $Mic "restored_$Tag"
}
function Test-Isolation([string] $Phase) {
    foreach ($mic in 1, 2) {
        $tag = "$($Phase)_$mic"
        Test-PairTone $mic $tag
        Test-PairTone $mic $tag -Both
        Test-KillAndReconnect $mic $tag
        Test-StopRecording $mic $tag
        Test-IdleChanges $mic $tag
    }
}
function Test-Duplicate {
    $first = Get-HealthyMic 1
    $second = Get-HealthyMic 2
    & $Devcon install $inf.FullName $micIds[1] | Out-Null
    $code = $LASTEXITCODE
    if ($code -notin 0, 2) { throw "条件14 devcon $code" }
    Start-Sleep 5
    $added = @(Get-MicDevice 1 | Where-Object InstanceId -ne $first.InstanceId)
    if ($added.Count -ne 1) { throw '条件14 追加分を一意に特定できない' }
    $problem = (Get-PnpDeviceProperty -InstanceId $added[0].InstanceId -KeyName DEVPKEY_Device_ProblemCode).Data
    $original = @(Get-MicDevice 1 | Where-Object InstanceId -eq $first.InstanceId)
    $ok = $original.Count -eq 1 -and $original[0].Status -eq 'OK' -and
        (Get-HealthyMic 2).InstanceId -eq $second.InstanceId -and $problem -eq 10
    Add-Result 'M2 条件14 同じIDの追加' $ok "devcon $code、追加分の問題コード $problem"
    Test-PairTone 1 'duplicate' -Both
    $null = Invoke-Pnp 'remove-device' $added[0].InstanceId
    if ((Get-HealthyMic 1).InstanceId -ne $first.InstanceId) { throw '条件14 既存デバイスが置き換わった' }
    Test-PairTone 1 'after_duplicate' -Both
}
function Test-ParallelProbe([int] $Mic) {
    $peer = Start-Peer (3 - $Mic) 23 "keep15_$Mic"
    Test-Invalid "_mic$Mic" $Mic
    Confirm-Peer $peer "M2 条件15 検査側 Mic $Mic"
}
function Test-LongPair {
    Wait-Pair
    $send = @{}
    $rec = @{}
    foreach ($mic in 1, 2) { $send[$mic] = Start-Sender 1 25 $mic }
    Start-Sleep 1
    foreach ($mic in 1, 2) { $rec[$mic] = Start-Recording "long_$mic" 110 $mic }
    foreach ($mic in 1, 2) {
        $sent = Wait-Tool $send[$mic] 150
        $record = Wait-Tool $rec[$mic] 150
        $json = $record.Json
        $ok = (Test-CleanSend $sent 25) -and (Test-Complete $record 110) -and
            $json.maxAbs -ge 0.08 -and $json.maxAbs -le 0.12 -and
            $null -ne $json.rmsDbfs -and $json.rmsDbfs -ge -28.5 -and $json.rmsDbfs -le -24.5 -and
            $null -ne $json.firstSoundMs -and ($json.lastSoundMs - $json.firstSoundMs) -ge 95000
        Add-Result "M2 条件15 約100秒 Mic $mic" $ok "$(Format-Sent $sent)、録音 $($json.frames) フレーム、$($json.rmsDbfs) dBFS"
    }
}
function Test-FinalDisable {
    $mic = if ($Configuration -eq 'Debug') { 2 } else { 1 }
    $other = 3 - $mic
    $device = Get-HealthyMic $mic
    $peer = Start-Peer $other 6 'keep17'
    $sender = Start-Sender 1 10 $mic
    Start-Sleep 1
    $rec = Start-Recording 'disable17' 10 $mic
    Start-Sleep 4
    $code = Invoke-Pnp 'disable-device' $device.InstanceId -FinalDisable
    $sent = Wait-Tool $sender
    $record = Wait-Tool $rec
    $stopped = $record.Json.frames -gt 0 -and $record.Json.frames -lt 480000
    $ok = $sent.Code -eq 1 -and $sent.Json.sentFrames -gt 0 -and
        ($sent.Json.error -eq 'INTERRUPTED' -or ($stopped -and $sent.Json.error -eq 'DEVICE_LOST')) -and
        ($stopped -or ($code -eq 3010 -and (Test-Complete $record 10)))
    Add-Result "M2 条件17 / M1 条件22 Mic $mic" $ok "pnputil $code、$(Format-Sent $sent)、録音 $($record.Json.frames) フレーム"
    Confirm-Peer $peer 'M2 条件17'
    $null = Get-HealthyMic $other
    if ($rebootPending) {
        Add-Result '条件17後の有効化と再導入' $null '再起動待ち。検証用の仮想マシンで確認する'
    }
}
function Test-VirtualPair {
    Install-Pair @(1, 2) '初回'
    foreach ($mic in 1, 2) {
        $script:selectedMic = $mic
        Test-Recording "M1 条件17 Mic $mic" "basic_$mic"
        Test-Sender "_mic$mic"
    }
    $script:selectedMic = 1
    Test-Repeated
    Test-ServiceRestart
    Test-Isolation 'normal'
    Test-Duplicate
    foreach ($mic in 1, 2) { Test-ParallelProbe $mic }
    Test-LongPair
    Uninstall-Driver 'M2 条件16 削除'

    Install-Pair @(2, 1) '逆順'
    Enable-Verifier '逆順 Driver Verifier'
    Test-Isolation 'verifier'
    verifier /query | Out-Host
    Uninstall-Driver 'M2 条件16 削除（Verifier）'

    Install-Pair @(1, 2) '最終'
    Enable-Verifier '最終 Driver Verifier'
    Test-FinalDisable
}

function Test-Repeated {
    $device = Get-HealthyMic $selectedMic
    for ($i = 1; $i -le 10; ++$i) {
        $null = Invoke-Pnp 'disable-device' $device.InstanceId
        if (-not (Wait-MicrophoneGone $micNames[$selectedMic])) { throw "無効化 $i 回目に端点が残った" }
        $null = Invoke-Pnp 'enable-device' $device.InstanceId
        Wait-Pair
    }
    Test-Normal '無効化と有効化を10回繰り返した後の通常録音' 'repeated'
}
function Test-ServiceRestart {
    Restart-Service AudioEndpointBuilder -Force
    Start-Service Audiosrv
    Wait-Pair
    Test-Normal '音声サービスの再起動の後の通常録音' 'service'
}
# 再起動なしで使える標準の検査だけを指定する。デッドロック、DMA、WDFの検査には再起動が要る。
# 読み込んだドライバーだけを指定でき、入れ直すと対象から外れるため、導入のたびに呼ぶ。
function Enable-Verifier([string] $Label) {
    verifier /stop | Out-Null
    verifier /dif 1 2 4 5 9 12 18 /now /driver $sys.Name | Out-Host
    $code = $LASTEXITCODE
    $listed = (verifier /query | Out-String) -match [regex]::Escape($sys.Name)
    Add-Result $Label ($code -eq 0 -and $listed) "verifier $code, 対象に$(if ($listed) { '入っている' } else { '入っていない' })"
    if ($VirtualMic -and ($code -ne 0 -or -not $listed)) { throw 'Verifierを有効にできない' }
}

Write-Host '== 環境'
$os = Get-CimInstance Win32_OperatingSystem
Write-Host "$($os.Caption) $($os.Version)"
Write-Host "TESTSIGNING: $((bcdedit /enum '{current}' | Select-String testsigning) -replace '\s+', ' ')"
$secureBoot = try { Confirm-SecureBootUEFI } catch { "確認できない ($($_.Exception.Message))" }
Write-Host "Secure Boot: $secureBoot"
$guard = Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard -ClassName Win32_DeviceGuard -ErrorAction SilentlyContinue
Write-Host "メモリ整合性などの実行中のサービス: $($guard.SecurityServicesRunning -join ',')  (2 = メモリ整合性)"
Get-Service AudioEndpointBuilder, Audiosrv | ForEach-Object { Write-Host "$($_.Name): $($_.Status), $($_.StartType)" }
$consent = 'SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone'
foreach ($key in "HKLM:\$consent", "HKCU:\$consent", "HKCU:\$consent\NonPackaged") {
    Write-Host "マイクの許可 $($key.Substring(0, 4)) : $((Get-ItemProperty $key -ErrorAction SilentlyContinue).Value)"
    New-Item -Path $key -Force -ErrorAction SilentlyContinue | Out-Null
    Set-ItemProperty -Path $key -Name Value -Value Allow -ErrorAction SilentlyContinue
}
foreach ($name in 'AudioEndpointBuilder', 'Audiosrv') {
    Set-Service $name -StartupType Manual
    Start-Service $name
}
$before = @(Get-Endpoints)
$beforeNames = @(Get-RecordingNames)
Write-Host "導入前の音声デバイス: $($before -join ' / ')"
Write-Host "導入前の録音デバイス: $($beforeNames -join ' / ')"

$inf = Get-ChildItem $PackageRoot -Recurse -File -Filter *.inf |
    Where-Object { Get-ChildItem $_.DirectoryName -Filter *.cat } | Select-Object -First 1
if (-not $inf) { throw 'カタログのあるドライバーパッケージが見つからない' }
Get-ChildItem $inf.DirectoryName | Select-Object Name, Length | Out-Host
$sys = Get-ChildItem $inf.DirectoryName -Filter *.sys | Select-Object -First 1
if (-not $sys) { throw 'パッケージに.sysがない' }
$certificates = @(Get-ChildItem $inf.DirectoryName -Include *.cat, *.sys -Recurse | ForEach-Object { (Get-AuthenticodeSignature $_.FullName).SignerCertificate } |
        Where-Object { $_ } | Sort-Object Thumbprint -Unique)
if (-not $certificates) { throw '署名がない' }
if ($VirtualMic -and (@(Get-TestDevice).Count -or @(Get-PackageName).Count -or
    ($beforeNames -match 'HW Mix Mic [12]'))) {
    throw '対象が導入前から存在するため中止'
}

try {
    Write-Host '== 導入'
    foreach ($certificate in $certificates) {
        $file = "$env:RUNNER_TEMP\$($certificate.Thumbprint).cer"
        [IO.File]::WriteAllBytes($file, $certificate.RawData)
        foreach ($store in 'Root', 'TrustedPublisher') { Import-Certificate $file -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null }
    }
    Write-Host "署名の状態: $((Get-AuthenticodeSignature $sys.FullName).Status)"

    if ($VirtualMic) {
        Test-VirtualPair
    } else {
        Install-Driver '導入'
        Test-Recording '録音' 'basic'
        Write-Host '== 録音していないときの無効化、有効化、削除'
        pnputil /disable-device $device.InstanceId | Out-Host
        $disabled = $LASTEXITCODE
        $gone = Wait-MicrophoneGone
        pnputil /enable-device $device.InstanceId | Out-Host
        $enabled = $LASTEXITCODE
        $back = Wait-Microphone
        if ($back) { $micName = $back }
        Add-Result '無効化と有効化' ($disabled -eq 0 -and $enabled -eq 0 -and $gone -and $back) "pnputil $disabled,$enabled, 無効化で一覧から$(if ($gone) { '消えた' } else { '消えない' }), 有効化で$(if ($back) { '戻った' } else { '戻らない' })"
        Test-Recording '有効化の後の録音' 'enabled'
        Uninstall-Driver '削除'

        Write-Host '== 再導入し、Driver Verifierを再起動なしで有効にする'
        Install-Driver '再導入'
        Enable-Verifier 'Driver Verifier'
        Test-Recording '録音（Verifier）' 'basic_verifier'
        # 読み込みを外すときの検査（メモリの解放漏れなど）も働くよう、録音していないときに一度削除する。
        verifier /query | Out-Host
        Uninstall-Driver '削除（Verifier）'

        Write-Host '== 録音中の無効化、削除'
        Install-Driver '3回目の導入'
        Enable-Verifier '3回目の導入: Driver Verifier'
        Test-Interrupted 'disable-device'
        if ($rebootPending) {
            Add-Result '条件22 録音中の remove-device' $null '未実施。無効化が再起動待ちのため、続けて試せない'
        }
        else {
            pnputil /enable-device $device.InstanceId | Out-Host
            $enabled = $LASTEXITCODE
            $micName = Wait-Microphone
            Add-Result '録音中の無効化の後の有効化' ($enabled -eq 0 -and $micName) "pnputil $enabled, 録音デバイス $micName"
            if ($micName) { Test-Interrupted 'remove-device' }
            else { Add-Result '条件22 録音中の remove-device' $false '未実施。録音デバイスが戻らない' }
        }
    }
}
catch {
    Add-Result '中断' $false $_.Exception.Message
}
finally {
    Write-Host '== 後始末'
    foreach ($child in $children) { if (-not $child.HasExited) { $child.Kill(); $null = $child.WaitForExit(5000) } }
    try { Uninstall-Driver '後始末' -Cleanup }
    catch { Add-Result '後始末' $false $_.Exception.Message }
    finally {
        foreach ($certificate in $certificates) {
            foreach ($store in 'Root', 'TrustedPublisher') { Remove-Item "Cert:\LocalMachine\$store\$($certificate.Thumbprint)" -ErrorAction SilentlyContinue }
        }
    }
}

$table = @('| 項目 | 結果 | 測定値 |', '| --- | --- | --- |') + ($results | ForEach-Object { "| $($_.Name) | $($_.Verdict) | $($_.Detail) |" })
$table | Out-Host
if ($env:GITHUB_STEP_SUMMARY) { $table | Add-Content $env:GITHUB_STEP_SUMMARY }
if ($results.Verdict -contains '不合格') { exit 1 }
exit 0
