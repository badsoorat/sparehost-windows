# A stand-in written for Sparehost's tests. It is not vphone-windows and runs no phone: it writes down how it was called
# (calls.txt beside it) and keeps the state files the real script is described to keep. Give it an APPDATA of its own, or it
# writes into the folder of a real vphone-windows. Its "emulator" is a tiny program that sleeps, made at the first start.
param([string]$VM, [int]$Smp = 8, [string]$Mem = '8G', [int]$Qmp = 4455, [int]$Vsock = 4456, [switch]$NoBar, [switch]$Stop, [switch]$StopAll, [switch]$ListRunning)
$ErrorActionPreference = 'Stop'
Add-Content -Path (Join-Path $PSScriptRoot 'calls.txt') -Value "vphone.ps1 VM=$VM Smp=$Smp Mem=$Mem Stop=$Stop ListRunning=$ListRunning"
$running = Join-Path $env:APPDATA 'vphone-windows\running'
New-Item -ItemType Directory -Force -Path $running | Out-Null
$plain = $VM.Replace('\', '/').TrimEnd('/')

$on = foreach ($file in Get-ChildItem -Path $running -Filter *.json) {
    $state = Get-Content -Raw -Path $file.FullName | ConvertFrom-Json
    if (Get-Process -Id $state.Pid -ErrorAction SilentlyContinue) { $state } else { Remove-Item $file.FullName }
}
if ($ListRunning) {
    if (-not $on) { 'No phone is running.' }
    foreach ($one in $on) { "$($one.VM): process $($one.Pid), $($one.Smp) guest CPUs, -Port $($one.Vsock) for vphone-ctl.ps1, QMP $($one.Qmp)" }
    exit 0
}
if ($Stop -or $StopAll) {
    foreach ($one in $on) {
        if ($StopAll -or $one.VM -eq $plain) { Stop-Process -Id $one.Pid -Force; Remove-Item (Join-Path $running "$($one.Pid).json") }
    }
    exit 0
}
if (-not $VM) { throw 'A VM folder is required.' }
if (-not (Test-Path (Join-Path $VM 'Disk.img'))) { throw "There is no phone in $VM" }
$emulator = Join-Path $PSScriptRoot 'bin\qemu-system-aarch64.exe'
if (-not (Test-Path $emulator)) {
    New-Item -ItemType Directory -Force -Path (Split-Path $emulator) | Out-Null
    Add-Type -TypeDefinition 'class StandIn { static void Main() { System.Threading.Thread.Sleep(-1); } }' -OutputAssembly $emulator -OutputType ConsoleApplication
}
$process = Start-Process -FilePath $emulator -WindowStyle Hidden -PassThru
[ordered]@{ Pid = $process.Id; Control = 0; Vsock = $Vsock; Qmp = $Qmp; VM = $plain; NoBar = [bool]$NoBar; Smp = $Smp; Kind = 'phone'; Started = "$((Get-Date).ToUniversalTime().Ticks)" } |
    ConvertTo-Json | Set-Content -Encoding UTF8 -Path (Join-Path $running "$($process.Id).json")
"vphone-windows started (pid $($process.Id)); this is a stand-in."
