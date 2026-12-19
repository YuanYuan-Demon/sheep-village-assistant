#Requires -Version 7.0
# Runs ONLY on an explicitly named disposable emulator with both APKs already installed.
# No device discovery, app installation, account login, package data clearing or network tasks.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Adb,
    [Parameter(Mandatory)][ValidatePattern('^(emulator-[0-9]+|127\.0\.0\.1:[0-9]+)$')][string]$Serial,
    [ValidateRange(1,65535)][int]$ServerPort = 5037,
    [string]$MuMuManager,
    [int]$MuMuIndex = -1,
    [long]$CreatedTimestamp = 0,
    # Must match the first (initially selected) enabled test profile.
    [ValidateRange(1,1000)][int]$ExpectedTasks = 2
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$package = 'com.sheepassistant.mobile'
$checks = 'com.sheepassistant.offlinechecks'
function Device([string[]]$Arguments) {
    $lines = & $Adb -P $ServerPort -s $Serial @Arguments
    if ($LASTEXITCODE -ne 0) { throw "ADB failed on $Serial" }
    return ($lines -join "`n").Trim()
}
function Shell([string]$Command) { Device @('shell', '-n', $Command) }
if ($Serial.StartsWith('emulator-')) {
    $name = ((Device @('emu', 'avd', 'name')) -split "`n")[0].Trim()
    if ($name -notmatch '^SheepOfflineLab-[0-9]+$' -or (Shell 'getprop ro.kernel.qemu') -ne '1') { throw 'Not a disposable SheepOfflineLab AVD' }
} else {
    if (!$MuMuManager -or $MuMuIndex -lt 1 -or $CreatedTimestamp -le 0) { throw 'Missing MuMu lab identity' }
    $vm = & $MuMuManager info -v $MuMuIndex | ConvertFrom-Json
    if ($vm.is_main -or !$vm.is_android_started -or $vm.name -ne "SheepOfflineLab-$MuMuIndex" -or
        $vm.created_timestamp -ne $CreatedTimestamp -or "$($vm.adb_host_ip):$($vm.adb_port)" -ne $Serial) {
        throw 'Refusing a different MuMu instance'
    }
}
if ((Device @('get-serialno')) -ne $Serial) { throw 'Serial mismatch' }
foreach ($id in $package, $checks) {
    if (!(Shell "pm path $id").StartsWith('package:')) { throw "Install $id on the clean lab first" }
}
function Ui([string]$Owner) {
    $raw = Device @('exec-out', 'uiautomator', 'dump', '/dev/tty')
    if ($raw -notmatch '(?s)<hierarchy\b.*?</hierarchy>') { throw 'UI hierarchy unavailable' }
    $xml = [xml]$Matches[0]
    if (!$xml.SelectSingleNode("//node[@package='$Owner']")) { throw "Expected $Owner in the foreground" }
    return $xml
}
function Launch([string]$Target, [string]$Owner, [switch]$Cold) {
    if ($Cold) { $null = Shell "am force-stop $Owner" }
    $result = Shell "am start -W -n $Target"
    if (!$result.Contains('Status: ok')) { throw 'Activity launch failed' }
    # Android reports success even if Application.onCreate crashes immediately.
    Start-Sleep -Milliseconds 1800
    $process = Shell "pidof $Owner"
    if (!$process) { throw "$Owner died during startup" }
    return $process
}
foreach ($phase in 'write','read') {
    $current = Launch "$checks/.StorageChecks --es phase $phase" $checks -Cold
    $view = Ui $checks
    if (!$view.SelectSingleNode("//node[starts-with(@text,'PASS ${phase}:')]")) { throw "Keystore $phase failed" }
    Write-Host "PASS Keystore $phase, PID $current"
}
$resolved = Shell "cmd package resolve-activity --brief -a android.intent.action.MAIN -c android.intent.category.LAUNCHER $package"
$component = ($resolved -split "`n")[-1].Trim()
if ($component -notmatch '^com\.sheepassistant\.mobile/[a-zA-Z0-9_.]+$') { throw 'Launcher not found' }
function Assert-Completed([xml]$View) {
    $success = $View.SelectSingleNode("//node[@package='$package' and @text='离线模拟 · 成功']")
    $count = $View.SelectSingleNode("//node[@package='$package' and normalize-space(@text)='$ExpectedTasks/$ExpectedTasks 完成']")
    if (!$success -or !$count) { throw "Expected offline success and $ExpectedTasks/$ExpectedTasks on the selected profile" }
}
$process = Launch $component $package -Cold
$view = Ui $package
# Check only the main window. The separate browser login dialog must stay secure.
$windows = (Shell 'dumpsys window windows') -split '(?m)^\s*Window #\d+ '
$main = $windows | Where-Object { $_.StartsWith('Window{') -and ($_ -split "`n")[0].Contains($component) }
if (!$main) { throw 'Main window missing from WindowManager' }
if ($main -match '(?m)^\s*fl=.*\bSECURE\b') { throw 'Main window blocks user screenshots' }
$demo = $view.SelectSingleNode("//node[@package='$package' and @text='离线模拟' and @clickable='true' and @enabled='true']")
if (!$demo -or $demo.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') { throw 'Offline queue button missing' }
$x = [int](([int]$Matches[1] + [int]$Matches[3]) / 2)
$y = [int](([int]$Matches[2] + [int]$Matches[4]) / 2)
if (!(Shell 'dumpsys window | grep mCurrentFocus').Contains("$package/")) { throw 'App lost focus before tap' }
$null = Shell "input tap $x $y"
Start-Sleep -Seconds 2
Assert-Completed (Ui $package)
Write-Host "PASS cold start and offline queue $ExpectedTasks/$ExpectedTasks, PID $process"
$null = Shell 'input keyevent KEYCODE_HOME'
Start-Sleep -Seconds 1
if ((Shell 'dumpsys window | grep mCurrentFocus').Contains("$package/")) { throw 'HOME did not background the app' }
if ((Launch $component $package) -ne $process) { throw 'Unexpected process restart' }
Assert-Completed (Ui $package)
Write-Host "PASS HOME and resume $ExpectedTasks/$ExpectedTasks, PID $process"
