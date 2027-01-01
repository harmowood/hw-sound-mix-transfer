# Disposable GitHub-hosted runner only. Diagnostic observations are not acceptance results.
param(
    [Parameter(Mandatory)] [string] $DriverPackage,
    [Parameter(Mandatory)] [string] $SimpleAudioPackage,
    [Parameter(Mandatory)] [string] $ToolsDir,
    [Parameter(Mandatory)] [string] $DevCon,
    [Parameter(Mandatory)] [string] $OutDir,
    [Parameter(Mandatory)] [ValidateSet('1-2','2-1')] [string] $InstallOrder,
    [ValidateRange(1, 100)] [int] $TrialsPerCondition = 10,
    [ValidateNotNullOrEmpty()] [ValidateSet('A','B','C','D','E','F')] [string[]] $Conditions = @('A','C','D'),
    [string] $TonePath = "$ToolsDir/hwtone.exe"
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:GITHUB_EVENT_NAME -ne 'workflow_dispatch' -or -not $env:RUNNER_TEMP) {
    throw 'Only for manual dispatch on a disposable GitHub-hosted runner.'
}

if (($Conditions | Sort-Object -Unique | Measure-Object).Count -ne $Conditions.Count) {
    throw 'Duplicate diagnostic condition'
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

function Start-Tool([string] $Path, [string[]] $Arguments, [switch] $Recorder) {
    $info = [Diagnostics.ProcessStartInfo]::new($Path)
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($info)
    $children.Add($child)
    # Drain both pipes while the child is running. Never publish stderr or command lines.
    $stderr = $child.StandardError.ReadToEndAsync()
    $line = $null
    if ($Recorder) {
        $start = $child.StandardOutput.ReadLineAsync()
        if (-not $start.Wait(15000)) { throw 'Recording start timeout' }
        $line = $start.Result
    }
    $stdout = $child.StandardOutput.ReadToEndAsync()
    return [pscustomobject]@{ Process = $child; Stdout = $stdout; Stderr = $stderr; StartLine = $line }
}
function Start-Sender([string] $Mic, [int] $Repeat) {
    Start-Tool "$ToolsDir/hwmicsend.exe" @('--mic', $Mic, '--delay','1','--wait','30','--repeat',"$Repeat",'--json')
}
function Read-Result($Child) {
    try {
        if (-not $Child.Process.WaitForExit(45000)) {
            $Child.Process.Kill()
            if (-not $Child.Process.WaitForExit(5000)) { throw 'Child did not exit' }
            throw 'Audio tool timeout'
        }
        $null = $Child.Stderr.GetAwaiter().GetResult()
        $json = $Child.Stdout.GetAwaiter().GetResult() | ConvertFrom-Json
        if (-not $json.result) { throw 'Invalid audio tool output' }
        return $json
    } catch {
        # Keep collecting the other tools' results, including the WAV analysis.
        $script:failed = $true
        return [pscustomobject]@{ result = 'error'; error = 'TOOL_FAILURE' }
    }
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

# The sender reports increments since the previous successful poll, not exact loss times.
function Get-ObservationPhase($Row, $Item) {
    if (-not $Row.overrun.startedUtc -or $null -eq $Item.atMs -or $null -eq $Item.pollGapMs -or
        $Item.pollGapMs -lt 0 -or $Item.pollGapMs -gt $Item.atMs) { return 'boundary_unknown' }
    $origin = ([datetime]$Row.overrun.startedUtc).ToUniversalTime()
    $start = ([datetime]$Row.startUtc).ToUniversalTime()
    $end = ([datetime]$Row.endUtc).ToUniversalTime()
    if ($end -lt $start) { return 'boundary_unknown' }
    $at = $origin.AddMilliseconds($Item.atMs)
    $earliest = $at.AddMilliseconds(-$Item.pollGapMs - $Row.clockMarginMs)
    $latest = $at.AddMilliseconds($Row.clockMarginMs)
    if ($latest -lt $start) { return 'before' }
    if ($earliest -gt $end) { return 'after' }
    if ($earliest -gt $start -and $latest -lt $end) { return 'during' }
    return 'boundary_unknown'
}

function Measure-Observations($Row) {
    $stats = $Row.overrun
    $Row.events = $stats.events
    $Row.maxEventFrames = $stats.maxEventFrames
    $Row.maxBurstFrames = $stats.maxBurstFrames
    $Row.truncated = $stats.truncated
    $Row.firstMs = $stats.firstMs
    $Row.lastMs = $stats.lastMs
    if ($stats.startedUtc) { $Row.startedUtc = ([datetime]$stats.startedUtc).ToUniversalTime().ToString('o') }
    $phases = foreach ($item in $stats.items) {
        $phase = Get-ObservationPhase $Row $item
        $item | Add-Member -NotePropertyName phase -NotePropertyValue $phase
        $Row[$phase]++
        if ($item.operation -eq 'status') { $Row.statusEvents++ }
        if ($item.operation -eq 'write') { $Row.writeEvents++ }
        $phase
    }
    # Flatten the phases for CSV in the same order as the retained JSON items.
    $Row.eventPhases = $phases -join ','
    if ($stats.items.Count) {
        $Row.maxPollGapMs = ($stats.items | Measure-Object pollGapMs -Maximum).Maximum
        $Row.maxProgressFrames = ($stats.items | Measure-Object progressFrames -Maximum).Maximum
    }
}

function Test-OverrunStatistics($Row) {
    $stats = $Row.overrun
    if (-not $stats.startedUtc -or $stats.truncated -isnot [bool] -or $stats.truncated -or
        $stats.items -isnot [array] -or $stats.events -ne $stats.items.Count -or $stats.events -gt 64 -or
        $null -eq $stats.PSObject.Properties['firstMs'] -or $null -eq $stats.PSObject.Properties['lastMs']) {
        return $false
    }
    if ($stats.events -eq 0) {
        return $Row.overrunFrames -eq 0 -and $stats.maxEventFrames -eq 0 -and $stats.maxBurstFrames -eq 0 -and
            $null -eq $stats.firstMs -and $null -eq $stats.lastMs
    }
    $total = $largest = $burst = $maxBurst = $left = $previous = 0
    foreach ($item in $stats.items) {
        if ($item.frames -le 0 -or $item.atMs -lt $previous -or $item.pollGapMs -lt 0 -or
            $item.pollGapMs -gt ($item.atMs - $previous) -or $item.progressFrames -lt 0 -or
            $item.operation -notin 'status','write') { return $false }
        $previous = $item.atMs
        $total += $item.frames
        if ($item.frames -gt $largest) { $largest = $item.frames }
        # Same open left edge as MicSender: (t - 100, t].
        while ($stats.items[$left].atMs -le ($item.atMs - 100)) {
            $burst -= $stats.items[$left].frames
            ++$left
        }
        $burst += $item.frames
        if ($burst -gt $maxBurst) { $maxBurst = $burst }
    }
    return $Row.overrunFrames -eq $total -and $stats.maxEventFrames -eq $largest -and
        $stats.maxBurstFrames -eq $maxBurst -and $stats.firstMs -eq $stats.items[0].atMs -and
        $stats.lastMs -eq $stats.items[-1].atMs
}

function Measure-Tone($Row) {
    $tone = $Row.tone
    $Row.toneResult = $tone.result
    $Row.toneCodes = (@($tone.error; foreach ($channel in $tone.channels) { $channel.codes }) |
        Where-Object { $_ } | Sort-Object -Unique) -join ','
    # Preserve per-channel details in JSON; never add identical losses across channels.
    $Row.tonePass = $Row.toneCode -eq 0 -and $tone.result -eq 'pass' -and $tone.sampleRate -eq 48000 -and
        $tone.channels.Count -gt 0 -and -not $Row.toneCodes
    foreach ($channel in $tone.channels) {
        $loss = $channel.loss
        if ($null -eq $loss -or $loss.compressedFrames -lt 0 -or $loss.silencedFrames -lt 0 -or
            $loss.observedFrames -ne ($loss.compressedFrames + $loss.silencedFrames) -or
            $loss.observedFrames -gt $Row.overrunFrames) { $Row.tonePass = $false }
        foreach ($field in 'compressedFrames','silencedFrames','observedFrames') {
            if ($loss.$field -gt $Row[$field]) { $Row[$field] = $loss.$field }
        }
    }
}

function Set-TrialResult($Row) {
    Measure-Observations $Row
    Measure-Tone $Row
    $Row.statsValid = Test-OverrunStatistics $Row
    $Row.withinLimits = $Row.statsValid -and $Row.events -le 3 -and $Row.maxBurstFrames -le 960 -and
        $Row.overrunFrames -le 1440
    $senderOk = ($Row.senderCode -eq 0 -and $Row.senderResult -eq 'ok' -and
        -not $Row.senderError -and $Row.overrunFrames -eq 0) -or
        ($Row.senderCode -eq 1 -and $Row.senderResult -eq 'error' -and
        $Row.senderError -eq 'OVERRUN' -and $Row.overrunFrames -gt 0)
    $Row.complete = $senderOk -and $Row.sentFrames -eq 912000 -and $Row.silenceFrames -eq 0 -and
        $Row.recorderCode -eq 0 -and $Row.recorderResult -eq 'ok' -and -not $Row.recorderError -and
        $Row.recordedFrames -eq 1200000 -and $Row.lastSoundMs -ge 19700 -and
        $Row.activeBefore -and $Row.activeAfter
    $Row.operationOk = ($Row.target -eq 'idle' -or $Row.pnpCode -eq 0) -and
        ($Row.target -notin '1','2' -or ($Row.waitingCode -eq 1 -and $Row.waitingError -eq 'DEVICE_LOST'))
    $Row.continuationPass = $Row.complete -and $Row.withinLimits -and $Row.tonePass
    $Row.otherFailure = -not ($Row.operationOk -and $Row.complete -and $Row.statsValid -and $Row.tonePass)
    $Row.result = if ($Row.otherFailure) { 'error' } elseif ($Row.rawOverrun) { 'overrun' } else { 'clean' }
}

function Invoke-Trial([string] $Case, [int] $Trial, [string] $Rules, $Pair) {
    $peer = if ($Case -eq 'D') { '1' } else { '2' }
    $target = switch ($Case) { D { '2' } E { 'idle' } F { 'sample' } default { '1' } }
    $row = [ordered]@{
        condition = $Case; order = $InstallOrder; trial = $Trial; peer = $peer; target = $target
        rules = $Rules; result = 'incomplete'; rawOverrun = $false; otherFailure = $true
        complete = $false; statsValid = $false; withinLimits = $false; continuationPass = $false; operationOk = $false
        senderResult = $null; recorderResult = $null; waitingCode = $null
        overrun = $null; events = $null; maxEventFrames = $null; maxBurstFrames = $null; truncated = $null
        startedUtc = $null; firstMs = $null; lastMs = $null; clockMarginMs = $null
        eventPhases = ''; before = 0; during = 0; after = 0; boundary_unknown = 0
        statusEvents = 0; writeEvents = 0; maxPollGapMs = $null; maxProgressFrames = $null
        tone = $null; toneCode = $null; toneResult = $null; tonePass = $false; toneCodes = ''
        compressedFrames = $null; silencedFrames = $null; observedFrames = $null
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
        $baseUtc = [datetime]::UtcNow
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $send = Start-Sender $peer 5
        Start-Sleep 1
        $rec = Start-Tool "$ToolsDir/hwrec.exe" @('record', $Pair[$peer], '25', $wave) -Recorder
        $started = ($rec.StartLine | ConvertFrom-Json).startedUtc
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
        $row.activeBefore = -not $send.Process.HasExited -and -not $rec.Process.HasExited
        $startUtc = [datetime]::UtcNow
        $startMs = $clock.Elapsed.TotalMilliseconds
        $timer = [Diagnostics.Stopwatch]::StartNew()
        if ($target -eq 'idle') {
            Start-Sleep 10
        } else {
            pnputil.exe /remove-device $instance | Out-Null
            $row.pnpCode = $LASTEXITCODE
            if ($row.pnpCode -eq 3010) { $script:rebootRequired = $true }
        }
        $timer.Stop()
        $endUtc = [datetime]::UtcNow
        $endMs = $clock.Elapsed.TotalMilliseconds
        $row.startUtc = $startUtc.ToString('o')
        $row.endUtc = $endUtc.ToString('o')
        $row.elapsedMs = $timer.ElapsedMilliseconds
        $row.activeAfter = -not $send.Process.HasExited -and -not $rec.Process.HasExited
        $row.defaultAfter = Get-CaptureAlias
        $after = Read-Verifier
        $row.trimsAfter = $after.Trims
        $row.flagsAfter = $after.Flags
        $row.irqlAfter = $after.ForceIRQL
        if ($row.trimsBefore -is [long] -and $row.trimsAfter -is [long] -and $row.trimsAfter -ge $row.trimsBefore) {
            $row.trimsDelta = $row.trimsAfter - $row.trimsBefore
            if ($row.elapsedMs -gt 0) { $row.trimsPerSec = 1000.0 * $row.trimsDelta / $row.elapsedMs }
        }
        $sent = Read-Result $send
        $row.senderCode = $send.Process.ExitCode
        $row.senderResult = $sent.result
        $row.senderError = $sent.error
        $row.sentFrames = $sent.sentFrames
        $row.silenceFrames = $sent.silenceFrames
        $row.overrunFrames = $sent.overrunFrames
        $row.overrun = $sent.overrun
        $row.rawOverrun = $sent.error -eq 'OVERRUN' -or $sent.overrunFrames -gt 0 -or $sent.overrun.events -gt 0
        $record = Read-Result $rec
        $row.recorderCode = $rec.Process.ExitCode
        $row.recorderResult = $record.result
        $row.recorderError = $record.error
        $row.recordedFrames = $record.frames
        $row.lastSoundMs = $record.lastSoundMs

        # Include observed wall-clock drift plus 1 ms for integer timestamps.
        $drifts = @(0
            ($startUtc - $baseUtc).TotalMilliseconds - $startMs
            ($endUtc - $baseUtc).TotalMilliseconds - $endMs
            ([datetime]::UtcNow - $baseUtc).TotalMilliseconds - $clock.Elapsed.TotalMilliseconds
        ) | Measure-Object -Minimum -Maximum
        $row.clockMarginMs = 1 + [math]::Ceiling($drifts.Maximum - $drifts.Minimum)
        if ($waiting) {
            $row.waitingError = (Read-Result $waiting).error
            $row.waitingCode = $waiting.Process.ExitCode
        }
        $analyzer = Start-Tool $TonePath @('analyze', $wave, '--repeat','5','--min-tail','2.5','--json')
        $row.tone = Read-Result $analyzer
        $row.toneCode = $analyzer.Process.ExitCode
        Set-TrialResult $row
        if ($null -ne $row.pnpCode -and $row.pnpCode -ne 0) { throw "remove-device failed ($($row.pnpCode))" }
    } finally {
        $rows.Add([pscustomobject]$row)
        $rows[-1] | ConvertTo-Json -Depth 12 | Set-Content "$OutDir/$Case-$Trial.json"
        Write-Host "$Case $Trial $($row.result) overrun=$($row.overrunFrames) continuation=$($row.continuationPass) pnp=$($row.pnpCode)"
        Close-Tools
        Remove-Item -LiteralPath $wave -ErrorAction SilentlyContinue
    }
    if ($target -ne 'idle') {
        if (@(Get-Devices $target).Count) { throw "Target $target still present" }
        Install-Target $target
    }
}

function Export-Diagnostics {
    ConvertTo-Json -InputObject $rows.ToArray() -Depth 12 | Set-Content "$OutDir/trials.json"
    if ($rows.Count) {
        $rows | Select-Object * -ExcludeProperty overrun,tone | Export-Csv "$OutDir/trials.csv" -NoTypeInformation
    } else { 'condition,order,trial,result' | Set-Content "$OutDir/trials.csv" }
    $table = @("| Condition | Order | Status | Trials / planned | Raw OVERRUN trials | Events | Continuation pass | Fail | Other failures | Truncated |",
               '|---|---|---|---:|---:|---:|---:|---:|---:|---:|')
    $observations = @('| Condition | Before | During | After | Boundary unknown | Status | Write | Max pollGapMs | Max progressFrames |',
                      '|---|---:|---:|---:|---:|---:|---:|---:|---:|')
    $audio = @('| Condition | Tone pass | Shortened trials | Silenced trials | Observed < sent overrun | Observed > sent overrun | Tone codes (trials) |',
               '|---|---:|---:|---:|---:|---:|---|')
    $trims = @('| Condition | Trims n | Median | Sum | trimsPerSec (mean) |',
               '|---|---:|---:|---:|---:|')
    foreach ($case in $Conditions) {
        $group = @($rows | Where-Object condition -eq $case)
        $raw = @($group | Where-Object rawOverrun).Count
        $passed = @($group | Where-Object continuationPass).Count
        $other = @($group | Where-Object otherFailure).Count
        $truncated = @($group | Where-Object truncated).Count
        $totals = @{}
        foreach ($field in 'events','before','during','after','boundary_unknown','statusEvents','writeEvents') {
            $totals[$field] = [long]($group | Measure-Object $field -Sum).Sum
        }
        $table += "| $case | $InstallOrder | $($statusByCase[$case]) | $($group.Count) / $TrialsPerCondition | $raw | $($totals.events) | $passed | $($group.Count - $passed) | $other | $truncated |"
        $gap = ($group | Measure-Object maxPollGapMs -Maximum).Maximum
        $progress = ($group | Measure-Object maxProgressFrames -Maximum).Maximum
        $observations += "| $case | $($totals.before) | $($totals.during) | $($totals.after) | $($totals.boundary_unknown) | $($totals.statusEvents) | $($totals.writeEvents) | $gap | $progress |"
        $tonePassed = @($group | Where-Object tonePass).Count
        $shortened = @($group | Where-Object compressedFrames -gt 0).Count
        $silenced = @($group | Where-Object silencedFrames -gt 0).Count
        $measured = @($group | Where-Object { $null -ne $_.observedFrames -and $null -ne $_.overrunFrames })
        $less = @($measured | Where-Object { $_.observedFrames -lt $_.overrunFrames }).Count
        $more = @($measured | Where-Object { $_.observedFrames -gt $_.overrunFrames }).Count
        $codes = ($group | Where-Object toneCodes | ForEach-Object { $_.toneCodes.Split(',') } |
            Group-Object | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join ', '
        $audio += "| $case | $tonePassed | $shortened | $silenced | $less | $more | $codes |"
        $rates = @($group | Where-Object { $_.trimsPerSec -ne 'N/A' })
        $mean = if ($rates.Count) { [Math]::Round(($rates | Measure-Object trimsPerSec -Average).Average, 3) } else { 'N/A' }
        $values = @($group | Where-Object { $_.trimsDelta -is [long] } | ForEach-Object trimsDelta | Sort-Object)
        $n = $values.Count
        $median = $sum = 'N/A'
        if ($n) {
            $median = ($values[[Math]::Floor(($n-1)/2)] + $values[[Math]::Floor($n/2)]) / 2
            $sum = ($values | Measure-Object -Sum).Sum
        }
        $trims += "| $case | $n | $median | $sum | $mean |"
    }
    $table += '', 'Raw counts include failed trials. Other failures include operation, completion, invalid statistics and audio failures. Loss above 1,440 frames can also fail the audio check, so counts may overlap.'
    $table += '', 'Event timing and operations cover retained items only (up to 64 per trial).', ''
    $table += $observations
    $table += '', 'WAV analysis (per-trial maxima across channels, categories may overlap).', ''
    $table += $audio
    $table += ''
    $table += $trims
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

    foreach ($case in $Conditions) {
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
