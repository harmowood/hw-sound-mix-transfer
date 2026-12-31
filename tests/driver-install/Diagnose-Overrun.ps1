# Disposable GitHub-hosted runner only. Diagnostic observations are not acceptance results.
param(
    [Parameter(Mandatory)] [string] $DriverPackage,
    [Parameter(Mandatory)] [string] $SimpleAudioPackage,
    [Parameter(Mandatory)] [string] $ToolsDir,
    [Parameter(Mandatory)] [string] $DevCon,
    [Parameter(Mandatory)] [string] $OutDir,
    [Parameter(Mandatory)] [ValidateSet('1-2','2-1')] [string] $InstallOrder,
    [ValidateRange(1, 100)] [int] $TrialsPerCondition = 10
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:GITHUB_EVENT_NAME -ne 'workflow_dispatch' -or -not $env:RUNNER_TEMP) {
    throw 'Only for manual dispatch on a disposable GitHub-hosted runner.'
}

$null = New-Item -ItemType Directory -Force -Path $OutDir
$ids = @{ '1' = 'ROOT\HwSoundMixVirtualMic'; '2' = 'ROOT\HwSoundMixVirtualMic2'; sample = 'ROOT\SimpleAudioSample' }
$packages = @{ virtual = $DriverPackage; sample = $SimpleAudioPackage }
$infs = @{}
$sys = 'HwSoundMixVirtualMic.sys'
$rows = [Collections.Generic.List[object]]::new()
$certPaths = [Collections.Generic.List[string]]::new()
$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$aliases = @{}
$labels = @{}
$conditions = 'A','B','C','D','E','F'
$owned = $false
$failed = $false
$verifying = $false
$rebootRequired = $false
$statusByCase = @{}
foreach ($case in $conditions) { $statusByCase[$case] = 'not run' }

function Initialize-DefaultCapture {
    # IMMDeviceEnumerator.GetDefaultAudioEndpoint(eCapture, eConsole).
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class CaptureEndpoint {
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Enumerator {
        void EnumAudioEndpoints(int flow, uint mask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int flow, int role, out Device device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface Device {
        void Activate(ref Guid iid, uint context, IntPtr args, out IntPtr obj);
        void OpenPropertyStore(uint mode, out IntPtr store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    public static string Read() {
        var type = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        var api = (Enumerator)Activator.CreateInstance(type);
        Device device = null;
        try {
            api.GetDefaultAudioEndpoint(1, 0, out device);
            device.GetId(out string id);
            return id;
        } finally {
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(api);
        }
    }
}
'@
}
function Get-CaptureAlias {
    try {
        $id = [CaptureEndpoint]::Read()
        if (-not $id) { return 'unknown' }
        if (-not $aliases.ContainsKey($id)) { $aliases[$id] = "endpoint-$($aliases.Count + 1)" }
        $label = if ($labels[$id]) { $labels[$id] } else { 'other' }
        return "$($aliases[$id])/$label"
    } catch { return 'unknown' }
}
function Read-Verifier {
    $text = (& verifier.exe /query 2>&1 | Out-String)
    $code = $LASTEXITCODE
    $trims = 'N/A'
    $flags = 'N/A'
    $irql = 'unknown'
    if ($text.Trim()) {
        if ($text -match '(?im)^[ \t]*(?:[a-z ]+ )?Trims[ \t]*[:=]?[ \t]+([\d,]+)\b') {
            $trims = [long]($Matches[1] -replace ',', '')
        }
        if ($text -match '(?im)^\s*(?:[a-z ]*flags(?: level)?|verify level)[\s.:=]*0x([0-9a-f]+)') {
            $flags = "0x$($Matches[1])"
            $irql = [bool]([Convert]::ToUInt64($Matches[1], 16) -band 2)
        } elseif ($text -match '(?im)^\s*\[([ X])\].*Force IRQL checking') {
            $irql = $Matches[1] -eq 'X'
        }
    }
    $listed = $text -match [regex]::Escape($sys)
    $noDrivers = $text -match '(?i)no drivers (are )?(currently )?(being )?(verified|selected)' -or
        $text -match '(?i)verifier is (currently )?(not (enabled|active|running)|disabled)' -or
        $text -match '(?i)number of drivers currently verified\s*:\s*0\b'
    $disabled = -not $listed -and ($flags -match '^0x0+$' -or ($flags -eq 'N/A' -and $noDrivers))
    [pscustomobject]@{ Code = $code; Listed = $listed; Disabled = $disabled
        Flags = $flags; ForceIRQL = $irql; Trims = $trims }
}
function Reset-Checks {
    if ($script:verifying) {
        verifier.exe /stop | Out-Null
        $stopCode = $LASTEXITCODE
        Write-Host "Verifier /stop exit=$stopCode"
        if ($stopCode -notin 0,2) { throw "Verifier stop failed ($stopCode)" }
        $state = Read-Verifier
        Write-Host "After stop query=$($state.Code) flags=$($state.Flags) listed=$($state.Listed)"
        if (-not $state.Disabled) { throw 'Cannot confirm Verifier stopped' }
        $script:verifying = $false
    }
}
function Set-Checks([string] $Case) {
    $rules = @(1,2,4,5,9,12,18)
    if ($Case -eq 'B') { $rules = @($rules | Where-Object { $_ -ne 2 }) }
    if ($Case -eq 'C') { $rules = @() }
    if ($rules.Count) {
        verifier.exe /dif @rules /now /driver $sys | Out-Null
        $script:verifying = $true
        Write-Host "Verifier /dif exit=$LASTEXITCODE"
        if ($LASTEXITCODE -eq 3010) { $script:rebootRequired = $true }
        if ($LASTEXITCODE -notin 0,2) { throw "Verifier activation failed ($LASTEXITCODE)" }
    }
    $state = Read-Verifier
    $settings = [pscustomobject]@{ Rules = $rules; Query = $state }
    $settings | ConvertTo-Json -Depth 4 | Set-Content "$OutDir/verifier-$Case.json"
    Write-Host "$Case DIF [$($rules -join ',')] query flags=$($state.Flags) ForceIRQL=$($state.ForceIRQL) listed=$($state.Listed)"
    if (($script:verifying -and (-not $state.Listed -or $state.Flags -match '^0x0+$')) -or
        (-not $script:verifying -and -not $state.Disabled)) {
        throw 'Verifier driver selection mismatch'
    }
    if ($script:verifying -and $state.ForceIRQL -is [bool] -and $state.ForceIRQL -ne ($rules -contains 2)) {
        throw 'Verifier IRQL mismatch'
    }
    return ($rules -join ',')
}

function Get-Devices([string] $Key) {
    Get-PnpDevice -PresentOnly | Where-Object { $_.HardwareID -contains $ids[$Key] }
}
function Get-PublishedPackages {
    Get-WindowsDriver -Online | Where-Object { (Split-Path $_.OriginalFileName -Leaf) -in $infs.Values.Name }
}
function Install-Target([string] $Key) {
    $kind = if ($Key -eq 'sample') { 'sample' } else { 'virtual' }
    & $DevCon install $infs[$kind].FullName $ids[$Key] | Out-Null
    if ($LASTEXITCODE -eq 3010) { $script:rebootRequired = $true }
    if ($LASTEXITCODE -ne 0) { throw "devcon install $Key failed ($LASTEXITCODE)" }
}
function Wait-Endpoints([int] $Extra) {
    $last = $null
    $stable = 0
    for ($i = 0; $i -lt 60; ++$i) {
        $names = @(& "$ToolsDir/hwrec.exe" list 2>$null)
        $ok = $LASTEXITCODE -eq 0 -and $names.Count -eq ($baseline.Count + $Extra)
        $key = $names -join [char]0
        if ($ok -and $key -ceq $last) { ++$stable } else { $stable = 0 }
        if ($stable -ge 2) {
            if ($Extra -eq 0) {
                if (Compare-Object $baseline $names) { throw 'Recording baseline changed' }
                return
            }
            $pair = @{}
            foreach ($mic in '1','2') {
                $matchesForMic = @($names | Where-Object { $_ -match "HW Mix Mic $mic(?!\d)" })
                if ($matchesForMic.Count -ne 1) { throw "Ambiguous Mic $mic" }
                $pair[$mic] = $matchesForMic[0]
            }
            if ($pair['1'] -eq $pair['2']) { throw 'Identical capture names' }
            # Resolve aliases outside the timed operation. Never emit endpoint IDs.
            try {
                foreach ($ep in Get-PnpDevice -Class AudioEndpoint -PresentOnly -ErrorAction Stop) {
                    if ($ep.InstanceId -match '^SWD\\MMDEVAPI\\(.+)$') {
                        $endpointId = $Matches[1]
                        if ($ep.FriendlyName -match 'HW Mix Mic ([12])(?!\d)') {
                            $labels[$endpointId] = "mic$($Matches[1])"
                        } elseif ($ep.FriendlyName -match 'Simple Audio Sample') {
                            $labels[$endpointId] = 'sample'
                        }
                    }
                }
            } catch { Write-Host 'Capture labels unavailable' }
            return $pair
        }
        $last = if ($ok) { $key } else { $null }
        Start-Sleep -Milliseconds 500
    }
    throw 'Capture endpoints did not stabilize'
}
function Clear-Installation {
    $errorsFound = @()
    foreach ($key in 'sample','1','2') {
        try {
            foreach ($device in @(Get-Devices $key)) {
                pnputil.exe /remove-device $device.InstanceId | Out-Null
                if ($LASTEXITCODE -ne 0) { $errorsFound += "remove $key ($LASTEXITCODE)" }
            }
        } catch { $errorsFound += "enumeration $key" }
    }
    if ($errorsFound.Count) { throw ($errorsFound -join '; ') }
    foreach ($pkg in @(Get-PublishedPackages)) {
        pnputil.exe /delete-driver $pkg.Driver | Out-Null
        if ($LASTEXITCODE -ne 0) { $errorsFound += "delete driver ($LASTEXITCODE)" }
    }
    if ($errorsFound.Count) { throw ($errorsFound -join '; ') }
    Wait-Endpoints 0
    foreach ($key in $ids.Keys) {
        if (@(Get-Devices $key).Count) { throw "Device $key remains" }
    }
    if (@(Get-PublishedPackages).Count) { throw 'Package remains' }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (Get-CimInstance Win32_SystemDriver | Where-Object {
        $_.State -eq 'Running' -and $_.Name -in 'HwSoundMixVirtualMic','SimpleAudioSample'
    }) {
        if ($timer.Elapsed.TotalSeconds -ge 10) { throw 'Driver still loaded' }
        Start-Sleep -Milliseconds 500
    }
}

function Start-Tool([string] $Exe, [string[]] $Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new("$ToolsDir/$Exe.exe")
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($info)
    $children.Add($child)
    return $child
}
function Start-Sender([string] $Mic, [int] $Repeat) {
    Start-Tool 'hwmicsend' @('--mic', $Mic, '--delay','1','--wait','30','--repeat',"$Repeat",'--json')
}
function Read-Result($Child) {
    if (-not $Child.WaitForExit(45000)) { throw 'Audio tool timeout' }
    $json = $Child.StandardOutput.ReadToEnd() | ConvertFrom-Json
    if (-not $json.result) { throw 'Invalid audio tool output' }
    return $json
}
function Close-Tools {
    foreach ($child in $children) {
        if (-not $child.HasExited) {
            $child.Kill()
            if (-not $child.WaitForExit(5000)) { throw 'Child did not exit' }
        }
        $child.Dispose()
    }
    $children.Clear()
}

function Invoke-Trial([string] $Case, [int] $Trial, [string] $Rules, $Pair) {
    $peer = if ($Case -eq 'D') { '1' } else { '2' }
    $target = switch ($Case) { D { '2' } E { 'idle' } F { 'sample' } default { '1' } }
    $row = [ordered]@{
        condition = $Case; order = $InstallOrder; trial = $Trial; peer = $peer; target = $target
        rules = $Rules; result = 'incomplete'; overrun = $false; otherFailure = $true
        senderCode = $null; senderError = $null; sentFrames = $null; silenceFrames = $null; overrunFrames = $null
        recorderCode = $null; recorderError = $null; recordedFrames = $null; lastSoundMs = $null
        waitingError = $null; recordingStartUtc = $null; activeBefore = $false; activeAfter = $false
        defaultBefore = 'unknown'; defaultAfter = 'unknown'
        startUtc = $null; endUtc = $null; elapsedMs = $null; pnpCode = $null
        flagsBefore = 'N/A'; flagsAfter = 'N/A'; irqlBefore = 'unknown'; irqlAfter = 'unknown'
        trimsBefore = 'N/A'; trimsAfter = 'N/A'; trimsDelta = 'N/A'; trimsPerSec = 'N/A'
    }
    $wave = "$env:RUNNER_TEMP/diag-$Case-$Trial.wav"
    try {
        if ($target -ne 'idle') {
            $devices = @(Get-Devices $target)
            if ($devices.Count -ne 1 -or $devices[0].Status -ne 'OK') { throw "Invalid target $target" }
            $instance = $devices[0].InstanceId
        }
        $send = Start-Sender $peer 5
        Start-Sleep 1
        $rec = Start-Tool 'hwrec' @('record', $Pair[$peer], '25', $wave)
        $line = $rec.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(15000)) { throw 'Recording start timeout' }
        $started = ($line.Result | ConvertFrom-Json).startedUtc
        if (-not $started) { throw 'Recording failed to start' }
        $row.recordingStartUtc = ([DateTime]$started).ToUniversalTime().ToString('o')
        Start-Sleep 2
        # Match condition 13: the idle mic has a sender waiting for capture.
        $waiting = if ($target -in '1','2') { Start-Sender $target 1 }
        Start-Sleep 2
        $row.defaultBefore = Get-CaptureAlias
        $before = Read-Verifier
        $row.trimsBefore = $before.Trims
        $row.flagsBefore = $before.Flags
        $row.irqlBefore = $before.ForceIRQL
        $row.activeBefore = -not $send.HasExited -and -not $rec.HasExited
        $row.startUtc = [DateTime]::UtcNow.ToString('o')
        $timer = [Diagnostics.Stopwatch]::StartNew()
        if ($target -eq 'idle') {
            Start-Sleep 10
        } else {
            pnputil.exe /remove-device $instance | Out-Null
            $row.pnpCode = $LASTEXITCODE
            if ($row.pnpCode -eq 3010) { $script:rebootRequired = $true }
        }
        $timer.Stop()
        $row.endUtc = [DateTime]::UtcNow.ToString('o')
        $row.elapsedMs = $timer.ElapsedMilliseconds
        $row.activeAfter = -not $send.HasExited -and -not $rec.HasExited
        $row.defaultAfter = Get-CaptureAlias
        $after = Read-Verifier
        $row.trimsAfter = $after.Trims
        $row.flagsAfter = $after.Flags
        $row.irqlAfter = $after.ForceIRQL
        if ($row.trimsBefore -is [long] -and $row.trimsAfter -is [long] -and $row.trimsAfter -ge $row.trimsBefore) {
            $row.trimsDelta = $row.trimsAfter - $row.trimsBefore
            if ($row.elapsedMs -gt 0) { $row.trimsPerSec = 1000.0 * $row.trimsDelta / $row.elapsedMs }
        }
        if ($null -ne $row.pnpCode -and $row.pnpCode -ne 0) { throw "remove-device failed ($($row.pnpCode))" }
        if ($waiting) { $row.waitingError = (Read-Result $waiting).error }
        $sent = Read-Result $send
        $row.senderCode = $send.ExitCode
        $row.senderError = $sent.error
        $row.sentFrames = $sent.sentFrames
        $row.silenceFrames = $sent.silenceFrames
        $row.overrunFrames = $sent.overrunFrames
        $row.overrun = $sent.error -eq 'OVERRUN' -or $sent.overrunFrames -gt 0
        $record = Read-Result $rec
        $row.recorderCode = $rec.ExitCode
        $row.recorderError = $record.error
        $row.recordedFrames = $record.frames
        $row.lastSoundMs = $record.lastSoundMs
        $clean = $row.activeBefore -and $row.activeAfter -and $send.ExitCode -eq 0 -and
            $sent.sentFrames -eq (5 * 192000 - 48000) -and $sent.silenceFrames -eq 0 -and
            $sent.overrunFrames -eq 0 -and $record.lastSoundMs -ge 19700
        $row.otherFailure = $rec.ExitCode -ne 0 -or $record.frames -ne (25 * 48000) -or
            ($waiting -and ($waiting.ExitCode -ne 1 -or $row.waitingError -ne 'DEVICE_LOST')) -or
            (-not $row.overrun -and -not $clean) -or $sent.silenceFrames -gt 0 -or
            ($sent.error -and $sent.error -ne 'OVERRUN')
        $row.result = if ($row.overrun) { 'overrun' } elseif ($row.otherFailure) { 'error' } else { 'clean' }
    } finally {
        $rows.Add([pscustomobject]$row)
        $rows[-1] | ConvertTo-Json | Set-Content "$OutDir/$Case-$Trial.json"
        Write-Host "$Case $Trial $($row.result) overrun=$($row.overrunFrames) pnp=$($row.pnpCode)"
        Close-Tools
        Remove-Item -LiteralPath $wave -ErrorAction SilentlyContinue
    }
    if ($target -ne 'idle') {
        if (@(Get-Devices $target).Count) { throw "Target $target still present" }
        Install-Target $target
    }
}

function Export-Diagnostics {
    ConvertTo-Json -InputObject $rows.ToArray() -Depth 4 | Set-Content "$OutDir/trials.json"
    if ($rows.Count) { $rows | Export-Csv "$OutDir/trials.csv" -NoTypeInformation }
    else { 'condition,order,trial,result' | Set-Content "$OutDir/trials.csv" }
    $table = @('| Condition | Order | Status | Trials | OVERRUN before | OVERRUN since start | Other failures | Trims n | Median | Sum | trimsPerSec (mean) |',
               '|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|')
    foreach ($case in $conditions) {
        $group = @($rows | Where-Object condition -eq $case)
        $pre = @($group | Where-Object { $_.overrun -and -not $_.activeBefore }).Count
        $during = @($group | Where-Object { $_.overrun -and $_.activeBefore }).Count
        $rates = @($group | Where-Object { $_.trimsPerSec -ne 'N/A' })
        $mean = if ($rates.Count) { [Math]::Round(($rates | Measure-Object trimsPerSec -Average).Average, 3) } else { 'N/A' }
        $other = @($group | Where-Object otherFailure).Count
        $values = @($group | Where-Object { $_.trimsDelta -is [long] } | ForEach-Object trimsDelta | Sort-Object)
        $n = $values.Count
        $median = $sum = 'N/A'
        if ($n) {
            $median = ($values[[Math]::Floor(($n-1)/2)] + $values[[Math]::Floor($n/2)]) / 2
            $sum = ($values | Measure-Object -Sum).Sum
        }
        $table += "| $case | $InstallOrder | $($statusByCase[$case]) | $($group.Count) | $pre | $during | $other | $n | $median | $sum | $mean |"
    }
    $table += '', "Diagnostic only. Infrastructure failure: $failed. Endpoint aliases are local to this job."
    $table | Set-Content "$OutDir/summary.md"
    $table | Out-Host
    if ($env:GITHUB_STEP_SUMMARY) { $table | Add-Content $env:GITHUB_STEP_SUMMARY }
}

try {
    try { Initialize-DefaultCapture } catch { Write-Host 'Default capture lookup unavailable' }
    $consent = 'SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone'
    foreach ($key in "HKLM:\$consent", "HKCU:\$consent", "HKCU:\$consent\NonPackaged") {
        New-Item -Path $key -Force -ErrorAction SilentlyContinue | Out-Null
        Set-ItemProperty -Path $key -Name Value -Value Allow -ErrorAction SilentlyContinue
    }
    foreach ($service in 'AudioEndpointBuilder','Audiosrv') {
        Set-Service $service -StartupType Manual
        Start-Service $service
    }
    $baseline = @(& "$ToolsDir/hwrec.exe" list)
    if ($LASTEXITCODE -ne 0 -or ($baseline -match 'HW Mix Mic [12]')) { throw 'Invalid baseline' }
    foreach ($kind in $packages.Keys) {
        $files = @(Get-ChildItem $packages[$kind] -File -Filter '*.inf')
        if ($files.Count -ne 1) { throw "Expected one INF for $kind" }
        $infs[$kind] = $files[0]
    }
    foreach ($key in $ids.Keys) {
        if (@(Get-Devices $key).Count) { throw 'Pre-existing device' }
    }
    if (@(Get-PublishedPackages).Count) { throw 'Pre-existing package' }
    $owned = $true
    foreach ($dir in $packages.Values) {
        $certs = @(Get-ChildItem $dir -File -Recurse -Include *.sys,*.cat |
            ForEach-Object { (Get-AuthenticodeSignature $_.FullName).SignerCertificate } |
            Where-Object { $_ } | Sort-Object Thumbprint -Unique)
        if (-not $certs.Count) { throw 'Missing package signature' }
        foreach ($cert in $certs) {
            $file = "$env:RUNNER_TEMP/$($cert.Thumbprint).cer"
            [IO.File]::WriteAllBytes($file, $cert.RawData)
            foreach ($store in 'Root','TrustedPublisher') {
                $path = "Cert:\LocalMachine\$store\$($cert.Thumbprint)"
                if (-not (Test-Path $path)) {
                    Import-Certificate $file -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null
                    $certPaths.Add($path)
                }
            }
            Remove-Item -LiteralPath $file
        }
    }

    foreach ($case in $conditions) {
        $statusByCase[$case] = 'running'
        try {
            foreach ($key in $InstallOrder.Split('-')) { Install-Target $key }
            $extra = 2
            if ($case -eq 'F') { Install-Target 'sample'; ++$extra }
            $pair = Wait-Endpoints $extra
            $rules = Set-Checks $case
            for ($trial = 1; $trial -le $TrialsPerCondition; ++$trial) {
                Invoke-Trial $case $trial $rules $pair
                $pair = Wait-Endpoints $extra
            }
        } catch {
            $failed = $true
            $statusByCase[$case] = "failed at line $($_.InvocationInfo.ScriptLineNumber)"
            Write-Host "$case $($statusByCase[$case]) ($($_.Exception.GetType().Name))"
        }
        # Recover the baseline before attempting another condition, even after a partial install.
        try {
            Close-Tools
            Clear-Installation
            Reset-Checks
        } catch {
            $statusByCase[$case] = 'cleanup failed'
            throw
        }
        if ($rebootRequired) { throw 'Reboot required (3010)' }
        if ($statusByCase[$case] -eq 'running') { $statusByCase[$case] = 'completed' }
    }
} catch {
    $failed = $true
    Write-Host "Diagnostic stopped at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.GetType().Name)"
    if ($_.Exception -is [Management.Automation.RuntimeException] -and $_.Exception.Message -match '^[A-Za-z0-9 (),/-]+$') {
        Write-Host $_.Exception.Message
    }
} finally {
    if ($owned) {
        try { Close-Tools } catch { $failed = $true; Write-Host 'Child cleanup failed' }
        try { Clear-Installation } catch { $failed = $true; Write-Host 'Driver cleanup failed' }
        try { Reset-Checks } catch { $failed = $true; Write-Host 'Verifier reset failed' }
    }
    foreach ($path in $certPaths) {
        try { Remove-Item -LiteralPath $path } catch { $failed = $true; Write-Host 'Certificate cleanup failed' }
    }
    Export-Diagnostics
}
if ($failed) { exit 1 }
exit 0
