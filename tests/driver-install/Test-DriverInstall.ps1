# 使い捨てのGitHub Actions環境で、ビルド済みドライバーの導入、録音、削除を試す。
# 証明書とドライバーを入れるため、普段使うPCでは実行しない。
param(
    [Parameter(Mandatory)] [string] $PackageRoot,  # .sys、.inf、.catを探すフォルダー
    [Parameter(Mandatory)] [string] $HardwareId,
    [Parameter(Mandatory)] [string] $Devcon,
    [Parameter(Mandatory)] [string] $Tools,        # hwrec、hwprobe、hwtone、hwmicsendのあるフォルダー
    [switch] $VirtualMic                           # 送信プログラムを使う条件も行う
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or -not $env:RUNNER_TEMP) {
    throw 'GitHubが用意する使い捨ての環境でだけ実行できる'
}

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
function Get-TestDevice { Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains $HardwareId } }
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
function Start-Tool([string] $Exe, [string[]] $Arguments) {
    $info = [System.Diagnostics.ProcessStartInfo]::new("$Tools\$Exe")
    $info.RedirectStandardOutput = $true
    $info.UseShellExecute = $false
    $Arguments | ForEach-Object { $info.ArgumentList.Add($_) }
    $process = [System.Diagnostics.Process]::Start($info)
    $script:children.Add($process)
    $process
}
function Wait-Tool($Process, [int] $TimeoutSeconds = 90) {
    if (-not $Process.WaitForExit($TimeoutSeconds * 1000)) { $Process.Kill(); throw 'プログラムが時間内に終わらない' }
    $text = $Process.StandardOutput.ReadToEnd().Trim()
    if (-not $text) { $text = "$($Process.FirstLine)" }
    Write-Host "  exit $($Process.ExitCode) $text"
    [pscustomobject]@{ Code = $Process.ExitCode; Json = $(if ($text.StartsWith('{')) { $text | ConvertFrom-Json }) }
}
# 録音が実際に始まるまで待つ。録音プログラムは、開始した時刻を最初の行に出す。
function Start-Recording([string] $Name, [int] $Seconds) {
    $process = Start-Tool 'hwrec.exe' @('record', $script:micName, "$Seconds", "$recordings\$Name.wav")
    $line = $process.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(15000)) { throw '録音が始まらない' }
    $process | Add-Member FirstLine $line.Result
    $first = if ($line.Result) { $line.Result | ConvertFrom-Json }
    $started = $first.startedUtc
    if (-not $started -or $first.result) { throw "録音を始められない。$($line.Result)" }
    $process | Add-Member StartedUtc ([DateTime]$started).ToUniversalTime()
    $process
}
function Test-Tone([string] $Name) { Wait-Tool (Start-Tool 'hwtone.exe' @('analyze', "$recordings\$Name.wav", '--min-tail', '2.5', '--json')) }
function Start-Sender([int] $Delay, [int] $Repeat) { Start-Tool 'hwmicsend.exe' @('--delay', "$Delay", '--wait', '30', '--repeat', "$Repeat", '--json') }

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
function Uninstall-Driver([string] $Label) {
    $codes = @()
    foreach ($item in @(Get-TestDevice)) { pnputil /remove-device $item.InstanceId | Out-Host; $codes += $LASTEXITCODE }
    foreach ($name in Get-PackageName) { pnputil /delete-driver $name /uninstall | Out-Host; $codes += $LASTEXITCODE }
    Start-Sleep 5
    $left = @(Get-TestDevice).Count
    $package = @(Get-PackageName).Count
    $state = Get-DriverState
    $rec = Try-GetRecordingNames
    $same = $rec.Ok -and -not (Compare-Object @($before) @(Get-Endpoints)) -and -not (Compare-Object @($beforeNames) @($rec.Names))
    $passed = -not ($codes | Where-Object { $_ -ne 0 }) -and $left -eq 0 -and $package -eq 0 -and $state -ne 'Running' -and $same
    # 録音中に無効化や削除をすると、Windowsの再起動まで完了しない。この環境では再起動できない。
    if ($rebootPending -and -not ($codes | Where-Object { $_ -notin 0, 3010 })) { $passed = $null }
    Add-Result $Label $passed "$(if ($rebootPending) { '再起動待ち。' })pnputil $($codes -join ','), 残ったデバイス $left, 残ったパッケージ $package, ドライバー $(if ($state) { $state } else { 'なし' }), 音声デバイスの一覧は導入前と$(if ($same) { '同じ' } else { '違う' })"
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
    $sender = if ($hasControl) { Start-Sender 1 10 }
    if ($sender) { Start-Sleep 1 }
    $recorder = Start-Recording "case22_$Action" $seconds
    Start-Sleep 4
    pnputil "/$Action" $device.InstanceId | Out-Host
    $pnp = $LASTEXITCODE
    $sent = if ($sender) { Wait-Tool $sender }
    $record = Wait-Tool $recorder
    $frames = $record.Json.frames
    # 録音が最後まで続いたなら、デバイスは止まっていない。送信側のINTERRUPTEDも、録音の終了によるもの。
    $stopped = $frames -gt 0 -and $frames -lt $seconds * 48000
    $completed = $record.Code -eq 0 -and $frames -eq $seconds * 48000
    $sentOk = -not $sender -or ($sent.Code -eq 1 -and $sent.Json.sentFrames -gt 0 -and
        ($sent.Json.error -eq 'INTERRUPTED' -or ($stopped -and $sent.Json.error -eq 'DEVICE_LOST')))
    $passed = $pnp -eq 0 -and $stopped -and $sentOk
    if ($pnp -eq 3010) {
        $script:rebootPending = $true
        # 再起動待ちでも、送信や録音に異常があれば不合格のままにする。
        if (($completed -or $stopped) -and $sentOk) { $passed = $null }
    }
    Add-Result "条件22 録音中の $Action" $passed "pnputil $pnp$(if ($pnp -eq 3010) { '（再起動待ち）' })$(if ($sender) { ", 送信 $($sent.Json.error) $($sent.Json.sentFrames) フレーム" }), 録音 $($record.Json.result) $($record.Json.error) $frames フレーム。OSは停止していない"
}
function Test-Sent($Sent) { $Sent.Code -eq 0 -and $Sent.Json.sentFrames -eq 144000 -and $Sent.Json.silenceFrames -eq 0 -and $Sent.Json.overrunFrames -eq 0 }
function Format-Sent($Sent) { "$($Sent.Json.result) $($Sent.Json.error), 送信 $($Sent.Json.sentFrames), 不足 $($Sent.Json.silenceFrames), あふれ $($Sent.Json.overrunFrames)" }
function Test-Normal([string] $Label, [string] $File) {
    $sender = Start-Sender 3 1
    Start-Sleep 1
    $recorder = Start-Recording $File 14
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
function Test-Invalid([string] $Suffix) {
    $idle = Wait-Tool (Start-Tool 'hwprobe.exe' @('idle', '10'))
    Add-Result "条件23$Suffix 録音なし" ($idle.Code -eq 0) (Format-Probe $idle)

    $seconds = 40
    $recorder = Start-Recording "case23$Suffix" $seconds
    $probe = Wait-Tool (Start-Tool 'hwprobe.exe' @('capture', '10'))
    $during = -not $recorder.HasExited
    $record = Wait-Tool $recorder
    Add-Result "条件23$Suffix 録音中" ($probe.Code -eq 0 -and $during -and $record.Code -eq 0 -and $record.Json.frames -eq $seconds * 48000) `
        "$(Format-Probe $probe), 録音 $($record.Json.result) $($record.Json.frames) フレーム"

    Test-Normal "条件23$Suffix の後の通常録音" "case23_after$Suffix"
}
function Format-Probe($Probe) {
    $json = $Probe.Json
    "$($json.result) $($json.error), 決まった検査 $($json.cases)件, 乱数 $($json.randomCalls)件, 期待と違う結果 $($json.failureCount)件 $($json.failures -join ' / ')"
}
# 録音がなければ、デバイスは再起動を待たずに止まる。録音を待つ送信プログラムが、取り外しに気づくことを確かめる。
function Test-LostWhileWaiting {
    $sender = Start-Sender 1 1
    Start-Sleep 2
    $waiting = -not $sender.HasExited
    pnputil /disable-device $device.InstanceId | Out-Host
    $disabled = $LASTEXITCODE
    $sent = Wait-Tool $sender
    $gone = Wait-MicrophoneGone
    pnputil /enable-device $device.InstanceId | Out-Host
    $enabled = $LASTEXITCODE
    $script:micName = Wait-Microphone
    Add-Result '条件22の一部 録音を待つ間の無効化' ($waiting -and $disabled -eq 0 -and $gone -and $sent.Code -eq 1 -and $sent.Json.error -eq 'DEVICE_LOST' -and $enabled -eq 0 -and $micName) `
        "pnputil $disabled,$enabled, 無効化で一覧から$(if ($gone) { '消えた' } else { '消えない' }), 送信 $($sent.Json.error), 有効化の後の録音デバイス $micName"
    if (-not $micName) { throw '録音デバイスが戻らないため、続けられない' }
    Test-Normal '条件22の一部 有効化の後の通常録音' 'case22_after'
}
function Test-Repeated {
    $count = 10
    $failed = @()
    for ($i = 1; $i -le $count; $i++) {
        pnputil /disable-device $device.InstanceId | Out-Null
        $disabled = $LASTEXITCODE
        $gone = Wait-MicrophoneGone
        pnputil /enable-device $device.InstanceId | Out-Null
        $enabled = $LASTEXITCODE
        $script:micName = Wait-Microphone
        if ($disabled -ne 0 -or -not $gone -or $enabled -ne 0 -or -not $micName) { $failed += "$($i)回目 pnputil $disabled,$enabled 消去=$gone 録音デバイス $micName" }
        if (-not $micName) { break }
    }
    Add-Result "無効化と有効化を$($count)回" (-not $failed) "失敗 $($failed.Count)件 $($failed -join ' / ')"
    if (-not $micName) { throw '録音デバイスが戻らないため、続けられない' }
    Test-Normal "無効化と有効化を$($count)回の後の通常録音" 'repeated'
}
# 再起動の代わりにはならないが、Windowsの音声サービスがデバイスを開き直しても使えることを確かめる。
function Test-ServiceRestart {
    Restart-Service AudioEndpointBuilder -Force
    Start-Service Audiosrv
    $script:micName = Wait-Microphone
    Add-Result '音声サービスの再起動' ([bool]$micName) "録音デバイス $micName"
    if (-not $micName) { throw '録音デバイスが戻らないため、続けられない' }
    Test-Normal '音声サービスの再起動の後の通常録音' 'service'
}
# 3秒のテスト音を、1秒の無音を挟んで25回送る。約100秒間。
function Test-Long {
    $sender = Start-Sender 1 25
    Start-Sleep 1
    $recorder = Start-Recording 'long' 110
    $sent = Wait-Tool $sender 150
    $record = Wait-Tool $recorder 150
    $expected = 25 * 144000 + 24 * 48000
    # 振幅0.1の正弦波が計50秒（全体110秒中）入る。理論RMSは約 -26.5 dBFS、音の区間は約99秒。
    $json = $record.Json
    $spanMs = if ($null -ne $json.firstSoundMs -and $null -ne $json.lastSoundMs) { $json.lastSoundMs - $json.firstSoundMs } else { -1 }
    $soundOk = $json.maxAbs -ge 0.08 -and $json.maxAbs -le 0.12 -and
        $null -ne $json.rmsDbfs -and $json.rmsDbfs -ge -28.5 -and $json.rmsDbfs -le -24.5 -and
        $spanMs -ge 95000
    Add-Result '約100秒の連続送信' ($sent.Code -eq 0 -and $sent.Json.sentFrames -eq $expected -and $sent.Json.silenceFrames -eq 0 -and $sent.Json.overrunFrames -eq 0 -and
        $record.Code -eq 0 -and $json.frames -eq 110 * 48000 -and $soundOk) `
        "$(Format-Sent $sent), 録音 $($json.result) $($json.frames) フレーム, 最大値 $([Math]::Round($json.maxAbs, 4)), $($json.rmsDbfs) dBFS, 音の区間 $($json.firstSoundMs)-$($json.lastSoundMs) ms"
}
# 再起動なしで使える標準の検査だけを指定する。デッドロック、DMA、WDFの検査には再起動が要る。
# 読み込んだドライバーだけを指定でき、入れ直すと対象から外れるため、導入のたびに呼ぶ。
function Enable-Verifier([string] $Label) {
    verifier /stop | Out-Null
    verifier /dif 1 2 4 5 9 12 18 /now /driver $sys.Name | Out-Host
    $code = $LASTEXITCODE
    $listed = (verifier /query | Out-String) -match [regex]::Escape($sys.Name)
    Add-Result $Label ($code -eq 0 -and $listed) "verifier $code, 対象に$(if ($listed) { '入っている' } else { '入っていない' })"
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
$before = Get-Endpoints
$beforeNames = Get-RecordingNames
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

try {
    Write-Host '== 導入'
    foreach ($certificate in $certificates) {
        $file = "$env:RUNNER_TEMP\$($certificate.Thumbprint).cer"
        [IO.File]::WriteAllBytes($file, $certificate.RawData)
        foreach ($store in 'Root', 'TrustedPublisher') { Import-Certificate $file -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null }
    }
    Write-Host "署名の状態: $((Get-AuthenticodeSignature $sys.FullName).Status)"

    Install-Driver '導入'

    Write-Host '== 録音（仮想マイクでは条件17）'
    Test-Recording '録音' 'basic'

    $hasControl = $false
    if ($VirtualMic) {
        # 録音していないので、制御デバイスがあればWAIT_TIMEOUTになる。
        $probe = Wait-Tool (Start-Tool 'hwmicsend.exe' @('--delay', '0', '--wait', '1', '--repeat', '1', '--json'))
        $hasControl = $probe.Code -eq 1 -and $probe.Json.error -eq 'WAIT_TIMEOUT'
        if (-not $hasControl) { Add-Result '条件16、18〜21' $false "未実施。送信プログラムが制御デバイスを使えない（終了コード $($probe.Code), $($probe.Json.error)）" }
    }
    if ($hasControl) {
        Write-Host '== 条件16、18〜21'
        Test-Sender ''
        Write-Host '== 条件23'
        Test-Invalid ''
        Write-Host '== 録音を待つ間の無効化、繰り返し、音声サービスの再起動、連続送信'
        Test-LostWhileWaiting
        Test-Repeated
        Test-ServiceRestart
        Test-Long
    }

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
    if ($hasControl) {
        Test-Sender '_verifier'
        Test-Invalid '_verifier'
    }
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
catch {
    Add-Result '中断' $false $_.Exception.Message
}
finally {
    Write-Host '== 後始末'
    foreach ($child in $children) { if (-not $child.HasExited) { $child.Kill(); $null = $child.WaitForExit(5000) } }
    Uninstall-Driver '後始末'
    foreach ($certificate in $certificates) {
        foreach ($store in 'Root', 'TrustedPublisher') { Remove-Item "Cert:\LocalMachine\$store\$($certificate.Thumbprint)" -ErrorAction SilentlyContinue }
    }
}

$table = @('| 項目 | 結果 | 測定値 |', '| --- | --- | --- |') + ($results | ForEach-Object { "| $($_.Name) | $($_.Verdict) | $($_.Detail) |" })
$table | Out-Host
if ($env:GITHUB_STEP_SUMMARY) { $table | Add-Content $env:GITHUB_STEP_SUMMARY }
if ($results.Verdict -contains '不合格') { exit 1 }
exit 0
