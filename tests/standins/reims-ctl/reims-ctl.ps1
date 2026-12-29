# A stand-in written for Sparehost's tests, for Windows; start it as reims-ctl.cmd. It is not reims-ctl and has none of its
# code: it runs nothing, downloads nothing, and answers like the tool does, as far as the project's documents say. A "machine"
# is a folder, a small file and a PowerShell that sleeps. The shell script beside it is the same for Linux; keep the two alike.
#
# Every call is added to calls.txt beside the list of machines. Without Sparehost's two folders in the environment it refuses,
# so a call that forgot them fails its test.
# Pretending: STANDIN_VERSION (the version it says), STANDIN_FAIL="create" (that command fails).
$ErrorActionPreference = 'Stop'
$config, $data = $env:REIMS_CTL_CONFIG_DIR, $env:REIMS_CTL_DATA_DIR
function Fail($words) { [Console]::Error.WriteLine("reims-ctl: $words"); exit 1 }
if (-not $config -or -not $data) { Fail 'stand-in: REIMS_CTL_CONFIG_DIR and REIMS_CTL_DATA_DIR must be set' }
$machines = Join-Path $config 'vms'
New-Item -ItemType Directory -Force -Path $machines, $data | Out-Null
Add-Content -Path (Join-Path $config 'calls.txt') -Value "$args"
$verb, $vm = "$($args[0])", "$($args[1])"
if ($env:STANDIN_FAIL -and $env:STANDIN_FAIL -eq $verb) { Fail "the stand-in was told to fail at $verb" }

# A machine's file: its folder, then the process that stands for the running machine (empty when it is off).
function Folder($name) { @(Get-Content -Path (Join-Path $machines $name))[0] }
function Number($name) { "$(@(Get-Content -Path (Join-Path $machines $name))[1])" }
function IsOn($name) { $number = Number $name; $number -ne '' -and $null -ne (Get-Process -Id $number -ErrorAction SilentlyContinue) }
function Keep($name, $folder, $number) { Set-Content -Path (Join-Path $machines $name) -Value $folder, "$number" }
function Known($name) { if (-not $name -or -not (Test-Path (Join-Path $machines $name))) { Fail "no VM named $name" } }

switch ($verb) {
    '--version' { "reims-ctl $(if ($env:STANDIN_VERSION) { $env:STANDIN_VERSION } else { '2026-12-28.5b25cbd' }) (0000000000000000000000000000000000000000)" }
    'doctor' {
        'ok   host: a stand-in'
        'FAIL vulkan: no graphics card that can be used'
        exit 1
    }
    'list' {
        $all = foreach ($file in Get-ChildItem -Path $machines -File) {
            $name, $folder, $state, $number = $file.Name, (Folder $file.Name), 'stopped', 'null'
            if (-not (Test-Path $folder)) { $state = 'missing' }
            if (IsOn $name) { $state, $number = 'running', (Number $name) }
            "  { ""name"": ""$name"", ""dir"": ""$($folder.Replace('\', '\\'))"", ""state"": ""$state"", ""pid"": $number }"
        }
        "[`n$($all -join ",`n")`n]"
    }
    'create' {
        if (Test-Path (Join-Path $machines $vm)) { Fail "a VM named $vm already exists" }
        $at = [Array]::IndexOf($args, '--dir')
        if ($at -lt 0) { Fail 'the stand-in needs --dir' }
        $folder = $args[$at + 1]
        if ((Test-Path $folder) -and (Get-ChildItem -Force -Path $folder)) { Fail "$folder is not empty" }
        New-Item -ItemType Directory -Force -Path $folder | Out-Null
        "${vm}: downloading the macOS Tahoe 26 recovery image"
        "${vm}: downloading the macOS Tahoe 26 recovery image: 37% of 850 MB, about 2 min left"
        "${vm}: downloading the macOS Tahoe 26 recovery image: 100% of 850 MB"
        "${vm}: making the startup disk"
        "${vm}: done"
        Keep $vm $folder ''
        "created $vm in $folder"
    }
    'start' {
        Known $vm
        if (IsOn $vm) { Fail "$vm already runs (pid $(Number $vm))" }
        # Like the real machine it lives on after this command, with this command's output still open.
        $info = New-Object Diagnostics.ProcessStartInfo 'powershell.exe', '-NoProfile -Command "Start-Sleep 900"'
        $info.UseShellExecute = $false
        $machine = [Diagnostics.Process]::Start($info)
        Keep $vm (Folder $vm) $machine.Id
        "${vm}: running, pid $($machine.Id)"
    }
    'stop' {
        Known $vm
        if (-not (IsOn $vm)) { "${vm}: not running"; exit 0 }
        Stop-Process -Force -Id (Number $vm)
        Keep $vm (Folder $vm) ''
        "${vm}: stopped"
    }
    'set' { Known $vm; "${vm}: saved" }
    'resize' {
        Known $vm
        if (IsOn $vm) { Fail "$vm is running: stop it first" }
        "${vm}: the disk is $($args[2]) now"
        '(the commands to type inside macOS)'
    }
    'eject' { Known $vm; "${vm}: installer removed" }
    'delete' {
        Known $vm
        if (IsOn $vm) { Fail "$vm is running (pid $(Number $vm)): stop it first" }
        if ("$($args[2])" -ne '--yes') { 'nothing deleted'; exit 0 }
        $folder = Folder $vm
        if (Test-Path $folder) { Remove-Item -Recurse -Force -Path $folder }
        Remove-Item -Force -Path (Join-Path $machines $vm)
        "${vm}: deleted"
    }
    default { [Console]::Error.WriteLine("error: unrecognized subcommand '$verb'"); exit 2 }
}
