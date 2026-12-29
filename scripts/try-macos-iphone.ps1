# Tries a macOS machine or an iPhone on a real Intel or AMD PC, and writes down what happened in one file you can send back.
#
# EXPERIMENTAL. Nobody has started one of these on a real PC with Sparehost yet. This script is how that first try is made.
#
# How to run it: get this code (the green Code button on the project's page, Download ZIP, unpack it), install the .NET 10 SDK
# from Microsoft, open PowerShell from the Start menu (a normal one, not as administrator), go to the unpacked folder with cd,
# paste one of these lines and press Enter:
#
#     & ([scriptblock]::Create((Get-Content -Raw scripts\try-macos-iphone.ps1))) macos
#     & ([scriptblock]::Create((Get-Content -Raw scripts\try-macos-iphone.ps1))) iphone -Phone "D:\phones\work"
#     & ([scriptblock]::Create((Get-Content -Raw scripts\try-macos-iphone.ps1))) iphone -Device iPhone17,3
#
# "macos" needs reims-ctl, installed by you. "iphone" needs vphone-windows, installed by you: -Phone links a phone you made with
# it, -Device has the tool make a new one (about 14 GB from Apple, 80 GB free while it works).
#
# It builds Sparehost from this code, because no Setup file has these machine types yet (the first build gets .NET packages
# from nuget.org). It installs nothing, downloads nothing else itself and deletes nothing. The tool you installed downloads
# Apple's files when the machine is made. Close Sparehost before you start: an older Sparehost that is open would answer
# instead of this one. A second run adds to the same report. Apple's license allows macOS and iOS only on Apple's own
# hardware: you must have agreed to that notice once in Sparehost's window before this script can make a machine (the script
# opens the window and tells you when).
#
# Read the report before you send it: your user name, home folder and this PC's name are taken out, other names in paths are not.
param(
    [Parameter(Position = 0)][string]$What,
    [string]$Phone,                 # iphone: the folder of a phone made with vphone-windows
    [string]$Device,                # iphone: have the tool make a new one, for example iPhone17,3
    [string]$Sparehost,             # a sparehost command built already; the build is skipped
    [string]$Report,                # the file for the report; on the desktop when left out
    [string]$Answers                # for trying this script without a person: "yn" answers yes, then no
)
$ErrorActionPreference = 'Stop'
if ($What -notin 'macos', 'iphone') { Write-Host 'Say what to try: macos or iphone. The top of this file shows the lines.'; return }
if ($What -eq 'iphone' -and -not $Phone -and -not $Device) { Write-Host 'Say which phone: -Phone "FOLDER" to link one, or -Device iPhone17,3 to have the tool make one.'; return }
if (-not (Test-Path 'src\Sparehost.Engine')) { Write-Host 'Go to the folder of the code first (the one that has src and scripts in it).'; return }
if (-not $Report) { $Report = Join-Path ([Environment]::GetFolderPath('Desktop')) "sparehost-try-$What.txt" }
if (Get-Process Sparehost -ErrorAction SilentlyContinue) { Write-Host 'Sparehost is open. Close it, then run this again.'; return }
Add-Content -Path $Report -Value '----------' -Encoding UTF8   # an earlier try stays in the file
$now = @{ Answers = $Answers; Code = 0; Last = '' }
$results = New-Object System.Collections.ArrayList

# Your name and this PC's name are taken out of what is written down.
$private = @(
    @((($env:USERPROFILE -split '[\\/]+' | ForEach-Object { [regex]::Escape($_) }) -join '[\\/]+'), 'C:\Users\you'),   # with either slash, single or doubled
    @('([a-z]:[\\/]+Users[\\/]+)(?!Public\b)[^\\/:*?"<>|\s]+', '${1}you'),
    @("\b$([regex]::Escape($env:COMPUTERNAME))\b", 'THIS-PC'),
    @("\b$([regex]::Escape($env:USERNAME))\b", 'you')
)
function Clean([string]$text) { foreach ($pair in $private) { $text = [regex]::Replace($text, $pair[0], $pair[1], 'IgnoreCase') }; $text }
function Record([string]$text) { Add-Content -Path $Report -Value (Clean $text) -Encoding UTF8 }
function Note([string]$text) { Write-Host $text; Record $text }   # the screen shows it as it is, so a path can be pasted
function Result([string]$what, [string]$how) { [void]$results.Add(('{0,-28} {1}' -f $what, $how)) }
function Ask([string]$question) {
    if ($now.Answers) { $said = $now.Answers.Substring(0, 1); $now.Answers = $now.Answers.Substring(1) + 'n' }
    else { do { $said = (Read-Host "$question [y/n]").Trim() } until ($said -match '^[yn]') }
    Note "$question [y/n] $said"
    $said -match '^y'
}
# Runs sparehost and gives back what it said; $each gets every line as it comes. sparehost writes UTF-8 into a pipe; Windows PowerShell has to be told, for that moment.
function Call([string[]]$words, [scriptblock]$each) {
    $old, $letters = $ErrorActionPreference, [Console]::OutputEncoding; $ErrorActionPreference = 'Continue'
    try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false } catch { }
    $said = & $Sparehost @words 2>&1 | ForEach-Object { $line = "$_"; if ($each) { & $each $line }; $line }; $now.Code = $LASTEXITCODE
    try { [Console]::OutputEncoding = $letters } catch { }
    $ErrorActionPreference = $old
    ($said -join "`r`n").TrimEnd()
}
function Run([string]$name, [string[]]$words) {
    Note ''; Note ('> sparehost ' + ($words -join ' '))
    $now.Last = Call $words { param($text) Note $text }   # making a phone can take an hour: it shows as it goes
    Note "(exit $($now.Code))"
    Result $name $(if ($now.Code -eq 0) { 'ok' } else { "FAILED ($($now.Code))" })
}

Note "Sparehost try: $What, $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm')) UTC"
$os = Get-CimInstance Win32_OperatingSystem; $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
Note "System: $($os.Caption) $($os.Version), $($cpu.NumberOfLogicalProcessors) processor threads, $([math]::Round($os.TotalVisibleMemorySize / 1MB)) GB memory"
Note "Processor: $($cpu.Name)"
Note "Graphics: $((Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name }) -join '; ')"

$window = $null
if (-not $Sparehost) {
    Note ''; Note 'Building Sparehost from this code (some minutes the first time)...'
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $built = (& dotnet build src\Sparehost.Cli -c Release -nologo -v quiet 2>&1 | Out-String); $code1 = $LASTEXITCODE
    $built += (& dotnet build src\Sparehost -c Release -r win-x64 -p:Platform=x64 -nologo -v quiet 2>&1 | Out-String); $code2 = $LASTEXITCODE
    $ErrorActionPreference = $old
    Add-Content -Path $Report -Value (Clean $built) -Encoding UTF8
    if ($code1 -ne 0 -or $code2 -ne 0) { Note "The build failed. See $Report"; return }
    $Sparehost = (Get-ChildItem src\Sparehost.Cli\bin\Release -Recurse -Filter sparehost-cli.exe | Select-Object -First 1).FullName
    $window = (Get-ChildItem src\Sparehost\bin -Recurse -Filter Sparehost.exe | Where-Object { $_.FullName -match 'Release' } | Select-Object -First 1).FullName
}
if (-not $Sparehost -or -not (Test-Path $Sparehost)) { Note 'No sparehost command was found after the build.'; return }

$name = "try-$What"
if ($What -eq 'macos') { $make = @('create', $name, '--macos') }
elseif ($Phone) { $make = @('create', $name, '--ios', '--phone', $Phone) }
else { $make = @('create', $name, '--ios', '--device', $Device) }
Run 'make the machine' $make
if ($now.Code -ne 0 -and $now.Last -match "notice isn't agreed") {
    Note ''; Note "Sparehost's window opens now. Choose New Virtual Machine, then $(if ($What -eq 'macos') { 'macOS' } else { 'iPhone' }), read the notice and click the button. Then close the window."
    if ($window) { Start-Process $window -Wait } else { Note 'Open Sparehost yourself for that.' }
    if (Ask 'Did you agree to the notice in the window?') { Run 'make the machine, 2nd try' $make }
}
if ($now.Code -ne 0 -and $now.Last -match 'already exists') { Note ''; Note "$name is there from an earlier try. Going on with it."; $now.Code = 0; $results.Clear(); Result 'make the machine' 'was there already' }
if ($now.Code -ne 0) { Note ''; Note "Stopped here. The report is $Report"; return }

Run 'start it' @('start', $name)
if ($now.Code -eq 0) {
    if ($What -eq 'macos') {
        Result 'a window with macOS' $(if (Ask "Did a window open that shows macOS starting or Apple's installer?") { 'seen' } else { 'NOT seen' })
        Write-Host ''; Write-Host 'Now do the steps above in that window (about an hour). Come back here when you see the macOS desktop, or when it is stuck.'
        if (-not $now.Answers) { [void](Read-Host 'Press Enter then') }
        if (Ask 'Do you see the macOS desktop?') { Run 'installer taken out' @('ask', $name, 'finish-install') }
        elseif (-not $now.Answers) { Note ('What was seen instead: ' + (Read-Host 'What did you see instead? One line')) }
    }
    else {
        Write-Host ''; Write-Host 'The first start of a phone can take 15 minutes.'
        Result "the iPhone's screen" $(if (Ask "Do you see the iPhone's home screen in vphone-windows's window?") { 'seen' } else { 'NOT seen' })
    }
    Run 'its state' @('status', $name)
    Run 'ask it to shut down' @('stop', $name)
    $refused = $now.Code -ne 0   # stop waits by itself and says why when the tool refuses; then one look is enough
    $off = $false
    $until = (Get-Date).AddMinutes(3)
    do {
        $off = (Call @('status', $name)) -match '"stopped"'
        if ($off -or $refused) { break }
        Start-Sleep -Seconds 3
    } while ((Get-Date) -lt $until)
    Result 'off after that' $(if ($off) { 'yes' } elseif ($refused) { 'NO, the shutdown was refused' } else { 'NO, not within 3 minutes' })
    if (-not $off) { Note "$name is still on. Turn it off in the tool's window, or: $Sparehost stop $name --force" }
}

Note ''; Note 'RESULT'; foreach ($line in $results) { Note $line }
Note "Nothing was deleted. To remove $name, open Sparehost's window and delete it there."
$log = Join-Path $(if ($env:SPAREHOST_HOME) { $env:SPAREHOST_HOME } else { Join-Path $env:LOCALAPPDATA 'Sparehost' }) "machines\$name\runtime.log"
if (Test-Path $log) { Record ''; Record 'The last lines of its runtime.log:'; Get-Content -Path $log -Tail 40 -Encoding UTF8 | ForEach-Object { Record $_ } }
Write-Host ''; Write-Host "The report is $Report"
Write-Host "Read the report before you send it: your user name, home folder and this PC's name are taken out, other names in paths are not."
