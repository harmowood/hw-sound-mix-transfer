# 使い捨てのGitHub Actions環境で、ビルド済みドライバーの導入、録音、削除を試す。
# 証明書とドライバーを入れるため、普段使うPCでは実行しない。
param(
    [Parameter(Mandatory)] [string] $PackageRoot,  # .sys、.inf、.catを探すフォルダー
    [Parameter(Mandatory)] [string] $HardwareId,
    [Parameter(Mandatory)] [string] $Devcon,
    [Parameter(Mandatory)] [string] $Tools,        # hwrec、hwtone、hwmicsendのあるフォルダー
    [switch] $VirtualMic                           # 受け入れテストの条件16〜22も行う
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'GitHubが用意する使い捨ての環境でだけ実行できる'
}

$results = [System.Collections.Generic.List[object]]::new()
function Add-Result([string] $Name, [bool] $Passed, [string] $Detail) {
    $script:results.Add([pscustomobject]@{ Name = $Name; Passed = $Passed; Detail = $Detail })
    Write-Host "$(if ($Passed) { '[OK]' } else { '[NG]' }) $Name : $Detail"
}
function Get-Endpoints { @(Get-PnpDevice -Class AudioEndpoint -PresentOnly -ErrorAction SilentlyContinue | ForEach-Object FriendlyName | Sort-Object) }
function Get-TestDevice { Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains $HardwareId } }
function Get-RecordingNames { @(& "$Tools\hwrec.exe" list | Where-Object { $_ }) }

$recordings = New-Item -ItemType Directory -Force "$env:RUNNER_TEMP\recordings"
function Start-Tool([string] $Exe, [string[]] $Arguments) {
    $info = [System.Diagnostics.ProcessStartInfo]::new("$Tools\$Exe")
    $info.RedirectStandardOutput = $true
    $info.UseShellExecute = $false
    $Arguments | ForEach-Object { $info.ArgumentList.Add($_) }
    [System.Diagnostics.Process]::Start($info)
}
function Wait-Tool($Process, [int] $TimeoutSeconds = 90) {
    if (-not $Process.WaitForExit($TimeoutSeconds * 1000)) { $Process.Kill(); throw 'プログラムが時間内に終わらない' }
    $text = $Process.StandardOutput.ReadToEnd().Trim()
    Write-Host "  exit $($Process.ExitCode) $text"
    [pscustomobject]@{ Code = $Process.ExitCode; Json = $(if ($text.StartsWith('{')) { $text | ConvertFrom-Json }) }
}
function Start-Recording([string] $Name, [int] $Seconds) { Start-Tool 'hwrec.exe' @('record', $script:micName, "$Seconds", "$recordings\$Name.wav") }
function Test-Tone([string] $Name) { Wait-Tool (Start-Tool 'hwtone.exe' @('analyze', "$recordings\$Name.wav", '--min-tail', '2.5', '--json')) }
function Start-Sender([int] $Delay, [int] $Repeat) { Start-Tool 'hwmicsend.exe' @('--delay', "$Delay", '--wait', '30', '--repeat', "$Repeat", '--json') }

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

    & $Devcon install $inf.FullName $HardwareId
    $devconCode = $LASTEXITCODE
    Start-Sleep 5
    $device = Get-TestDevice | Select-Object -First 1
    $problem = if ($device) { (Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName DEVPKEY_Device_ProblemCode).Data }
    Add-Result '導入' ($devconCode -eq 0 -and $device.Status -eq 'OK') "devcon $devconCode, 状態 $($device.Status), 問題コード $problem"
    $loaded = Get-CimInstance Win32_SystemDriver | Where-Object { $_.PathName -like "*$($sys.Name)" }
    Add-Result '読み込み' ($loaded.State -eq 'Running') "$($loaded.Name): $($loaded.State)"
    if ($device.Status -ne 'OK') {
        Get-Content "$env:windir\INF\setupapi.dev.log" -Tail 120
        Get-WinEvent -LogName Microsoft-Windows-CodeIntegrity/Operational -MaxEvents 10 -ErrorAction SilentlyContinue | Format-List Id, Message | Out-Host
    }

    for ($i = 0; $i -lt 20 -and -not ($names = @(Get-RecordingNames | Where-Object { $_ -notin $beforeNames })); $i++) { Start-Sleep 1 }
    Write-Host "導入後の音声デバイス: $((Get-Endpoints) -join ' / ')"
    Add-Result '録音デバイスの表示' ($names.Count -ge 1) ($names -join ' / ')
    if (-not $names) { throw '録音デバイスが現れないため、録音の試験へ進めない' }
    $micName = $names[0]

    if (-not $VirtualMic) {
        Write-Host '== 録音'
        $record = Wait-Tool (Start-Recording 'sine' 5)
        $json = $record.Json
        # サンプルのマイクは、RAWモードで1000 Hz、それ以外で2000 Hzの正弦波を出す。
        $near = @(1000, 2000 | Where-Object { [Math]::Abs($json.lastSecondHz - $_) -le 5 }).Count
        Add-Result '録音' ($record.Code -eq 0 -and $json.maxAbs -gt 1000 -and $near) "$($json.lastSecondHz) Hz, $($json.rmsDbfs) dBFS, $($json.frames) フレーム"
    }
    else {
        Write-Host '== 条件17 送信せずに録音'
        $record = Wait-Tool (Start-Recording 'case17' 6)
        Add-Result '条件17' ($record.Code -eq 0 -and $record.Json.maxAbs -eq 0) "最大値 $($record.Json.maxAbs)"

        function Test-Normal([string] $Case) {
            $sender = Start-Sender 3 1
            Start-Sleep 1
            $recorder = Start-Recording $Case 12
            $sent = Wait-Tool $sender
            $record = Wait-Tool $recorder
            $tone = Test-Tone $Case
            Add-Result $Case ($sent.Code -eq 0 -and $sent.Json.sentFrames -eq 144000 -and $sent.Json.silenceFrames -eq 0 -and $sent.Json.overrunFrames -eq 0 -and $tone.Code -eq 0) `
                "送信 $($sent.Json.result) $($sent.Json.error), 不足 $($sent.Json.silenceFrames), あふれ $($sent.Json.overrunFrames), 判定 $($tone.Json.result) $($tone.Json.channels.codes -join ',')"
        }
        Write-Host '== 条件16 通常の録音'
        Test-Normal '条件16'

        Write-Host '== 条件18 送信中に強制終了'
        $sender = Start-Sender 1 10
        Start-Sleep 1
        $recorder = Start-Recording 'case18' 12
        Start-Sleep 5
        $killed = [DateTime]::UtcNow
        $sender.Kill()
        $record = Wait-Tool $recorder
        $late = $record.Json.lastSoundMs - ($killed - ([DateTime]$record.Json.startedUtc).ToUniversalTime()).TotalMilliseconds
        Add-Result '条件18' ($record.Code -eq 0 -and $null -ne $record.Json.lastSoundMs -and $late -lt 300) "強制終了から最後の音まで $([Math]::Round($late)) ms、録音は継続"

        Write-Host '== 条件19 強制終了の直後に再実行'
        Test-Normal '条件19'

        Write-Host '== 条件20 2つ目の送信'
        $sender = Start-Sender 3 1
        Start-Sleep 1
        $recorder = Start-Recording 'case20' 12
        Start-Sleep 1
        $second = Wait-Tool (Start-Sender 1 1)
        $sent = Wait-Tool $sender
        $null = Wait-Tool $recorder
        $tone = Test-Tone 'case20'
        Add-Result '条件20' ($second.Code -eq 3 -and $second.Json.error -eq 'IN_USE' -and $sent.Code -eq 0 -and $tone.Code -eq 0) "2つ目 $($second.Json.error), 1つ目 $($sent.Json.result), 判定 $($tone.Json.result)"

        Write-Host '== 条件21 送信中に録音を止める'
        $sender = Start-Sender 1 5
        Start-Sleep 1
        $null = Wait-Tool (Start-Recording 'case21_1' 4)
        $sent = Wait-Tool $sender
        $record = Wait-Tool (Start-Recording 'case21_2' 5)
        Add-Result '条件21' ($sent.Code -eq 1 -and $sent.Json.error -eq 'INTERRUPTED' -and $record.Code -eq 0 -and $record.Json.maxAbs -eq 0) "送信 $($sent.Json.error), 2回目の録音の最大値 $($record.Json.maxAbs)"

        Write-Host '== 条件22 送信中に無効化、削除'
        foreach ($action in 'disable-device', 'remove-device') {
            $sender = Start-Sender 1 10
            Start-Sleep 1
            $recorder = Start-Recording "case22_$action" 10
            Start-Sleep 4
            pnputil "/$action" $device.InstanceId | Out-Host
            $pnp = $LASTEXITCODE
            $sent = Wait-Tool $sender
            $null = Wait-Tool $recorder
            Add-Result "条件22 $action" ($sent.Code -eq 1 -and $sent.Json.error -in 'DEVICE_LOST', 'INTERRUPTED') "pnputil $pnp, 送信 $($sent.Json.error)"
            if ($action -eq 'disable-device') {
                pnputil /enable-device $device.InstanceId | Out-Host
                Start-Sleep 5
                $names = @(Get-RecordingNames | Where-Object { $_ -notin $beforeNames })
                Add-Result '再び有効にして表示' ($names.Count -ge 1) ($names -join ' / ')
            }
        }
    }
}
catch {
    Add-Result '中断' $false $_.Exception.Message
}
finally {
    Write-Host '== 削除'
    foreach ($item in @(Get-TestDevice)) { pnputil /remove-device $item.InstanceId | Out-Host }
    $published = Get-WindowsDriver -Online | Where-Object { (Split-Path $_.OriginalFileName -Leaf) -eq $inf.Name }
    foreach ($item in $published) { pnputil /delete-driver $item.Driver /uninstall | Out-Host }
    foreach ($certificate in $certificates) {
        foreach ($store in 'Root', 'TrustedPublisher') { Remove-Item "Cert:\LocalMachine\$store\$($certificate.Thumbprint)" -ErrorAction SilentlyContinue }
    }
    Start-Sleep 5
    $left = @(Get-TestDevice).Count
    $package = @(Get-WindowsDriver -Online | Where-Object { (Split-Path $_.OriginalFileName -Leaf) -eq $inf.Name }).Count
    $running = (Get-CimInstance Win32_SystemDriver | Where-Object { $_.PathName -like "*$($sys.Name)" }).State
    $after = Get-Endpoints
    $same = -not (Compare-Object @($before) @($after))
    Add-Result '削除' ($left -eq 0 -and $package -eq 0 -and $running -ne 'Running' -and $same) `
        "残ったデバイス $left, 残ったパッケージ $package, ドライバーの状態 $(if ($running) { $running } else { 'なし' }), 音声デバイスの一覧は導入前と$(if ($same) { '同じ' } else { '違う' })"
}

$table = @('| 項目 | 結果 | 測定値 |', '| --- | --- | --- |') + ($results | ForEach-Object { "| $($_.Name) | $(if ($_.Passed) { '合格' } else { '不合格' }) | $($_.Detail) |" })
$table | Out-Host
if ($env:GITHUB_STEP_SUMMARY) { $table | Add-Content $env:GITHUB_STEP_SUMMARY }
if ($results.Passed -contains $false) { exit 1 }
exit 0
