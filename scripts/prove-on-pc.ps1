# Tries Sparehost for Windows on a real PC and writes down what happened, in one folder you can send back.
#
# How to run it: put this file and the Setup file in your Downloads folder, open PowerShell from the Start menu (a normal one,
# not as administrator), paste this line and press Enter:
#
#     & ([scriptblock]::Create((Get-Content -Raw "$HOME\Downloads\prove-on-pc.ps1")))
#
# What it does, in this order. It asks before every step that changes this PC, and "n" skips that step:
#   1. installs Sparehost, for you only
#   2. asks Sparehost what this PC still needs (sparehost doctor), and offers to turn on Windows Hypervisor Platform and get QEMU
#   3. makes an Ubuntu machine, starts it, takes pictures of its screen, types a line in it, and shuts it down
#   4. the same with an Android phone, and with Windows 11 if you give a disc file: -WindowsDisc "D:\Win11.iso"
# After a restart, run the same line again: what is done already is skipped.
# Everything goes through the sparehost command. Nothing is sent anywhere, and no machine is deleted at the end. If it stops half
# way, also with Ctrl+C, it shuts down the machine it started, and says so if that machine is still on. Closing the PowerShell
# window ends it at once: then look in Sparehost yourself. Of your own machines the report only says how many there are.
param(
    [string]$Setup,                 # the Setup file; looked for beside this file and in Downloads when left out
    [string]$WindowsDisc,           # Microsoft's Windows 11 disc file (.iso), if you want the Windows machine too
    [string]$Report,                # the folder for the report; "Sparehost report" on the desktop when left out
    [switch]$OnlyCheck,             # stops after step 2
    [string]$Answers                # for trying this script without a person: "yn" answers yes, then no
)
$ErrorActionPreference = 'Stop'
$app = "$env:LOCALAPPDATA\Sparehost.App\current"
$sparehost = "$app\sparehost.com"
if (-not $Report) { $Report = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Sparehost report' }
New-Item -ItemType Directory -Force $Report | Out-Null
$log = Join-Path $Report 'report.txt'
$results = New-Object System.Collections.ArrayList
# Pasted text has no script scope of its own, so what functions change is kept here.
$now = @{ Answers = $Answers; Code = 0; Restart = $false; On = @() }   # On: the machines this script started
$codepage = [Console]::OutputEncoding
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false

# Your name and this PC's name are taken out of what is written down. The folder with your files can have another name than you
# (an old one, or a short one like SOMEON~1), and in JSON a path has two backslashes for one, so the folder is looked for
# by its place too: whatever comes after C:\Users\. A desktop kept in a company's OneDrive has the company's name in its path.
$slash = '(?:\\+|/+)'
$home1 = ($env:USERPROFILE -split '\\' | Where-Object { $_ } | ForEach-Object { [regex]::Escape($_) }) -join $slash
$private = @(
    @($home1, 'C:\Users\you'),
    @("([a-z]:${slash}Users$slash)(?!Public\b)[^\\/:*?`"<>|\s]+", '${1}you'),
    @('OneDrive - [^\\/:*?"<>|\r\n]+', 'OneDrive - company'),
    @("\b$([regex]::Escape($env:COMPUTERNAME))\b", 'THIS-PC'),
    @("\b$([regex]::Escape($env:USERNAME))\b", 'you')
)
function Clean([string]$text) {
    foreach ($pair in $private) { $text = [regex]::Replace($text, $pair[0], $pair[1], 'IgnoreCase') }
    $text
}
function Note([string]$text) { $line = Clean $text; Write-Host $line; Add-Content -Path $log -Value $line -Encoding UTF8 }
function Result([string]$what, [string]$how) { [void]$results.Add(('{0,-34} {1}' -f $what, $how)); Note "RESULT  $what : $how" }

function Ask([string]$question) {
    if ($now.Answers) { $said = $now.Answers.Substring(0, 1); $now.Answers = $now.Answers.Substring(1) + 'n' }   # after the last one: no
    else { do { $said = (Read-Host "$question [y/n]").Trim() } until ($said -match '^[yn]') }
    Note "$question [y/n] $said"
    $said -match '^y'
}

# Runs one sparehost command, writes down the command, its words, how it ended and how long it took. Gives back its JSON.
# -Secret: its words are not written down.
function Sparehost([string[]]$words, [switch]$Secret) {
    $ErrorActionPreference = 'Continue'
    Note ''; Note "> sparehost $($words -join ' ')"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $answer = New-Object System.Text.StringBuilder
    & $sparehost @words 2>&1 | ForEach-Object {
        if ($_ -isnot [System.Management.Automation.ErrorRecord]) { [void]$answer.AppendLine("$_") }
        if (-not $Secret) { Note "  $_" }
    }
    $now.Code = $LASTEXITCODE
    Note ('  (ended with {0} after {1:N0} seconds)' -f $now.Code, $clock.Elapsed.TotalSeconds)
    try { $answer.ToString() | ConvertFrom-Json } catch { $null }
}
function Machines {
    $all = @(Sparehost @('ls') -Secret | ForEach-Object { $_ })
    $ours = @($all | Where-Object { $_.name -in 'prove-ubuntu', 'prove-windows', 'prove-android' })
    Note "  $($all.Count) machines, of which this script made: $(if ($ours) { ($ours | ForEach-Object { $_.name }) -join ', ' } else { 'none' })"
    $ours
}
function Picture([string]$name, [string]$what) {
    [void](Sparehost @('action', $name, 'screenshot', '--output', (Join-Path $Report "$name-$what.png")))
    $now.Code -eq 0
}
function State([string]$name) { (Sparehost @('status', $name)).state }
function Wait-Off([string]$name) {
    for ($i = 0; $i -lt 18 -and ($state = State $name) -ne 'stopped'; $i++) { Start-Sleep -Seconds 10 }
    if ($state -eq 'stopped') { $now.On = @($now.On | Where-Object { $_ -ne $name }) }
    $state
}

function Wait-Seconds([int]$seconds, [string]$why) { Note "Waiting $seconds seconds: $why"; Start-Sleep -Seconds $seconds }

# Makes a machine, starts it, takes pictures, types, shuts it down.
function Prove([string]$title, [string]$name, [string[]]$create, [string]$time, [int]$boot, [scriptblock]$type) {
    Note ''; Note "===== $title ====="
    $there = Machines | Where-Object { $_.name -eq $name -and $_.installed }
    if ($there) { Note "$name is there already, so it isn't made again." }
    else {
        if (-not (Ask "Make $title, called ${name}? $time")) { Result $title 'skipped'; return }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $now.On += $name   # its system installs itself inside the machine, so it is on while it is made
        [void](Sparehost (@('create', $name) + $create))
        if ($now.Code -ne 0) { Result "$title : make" 'FAILED, see above'; return }
        Result "$title : make" ('worked, {0:N0} minutes' -f $clock.Elapsed.TotalMinutes)
    }
    if ($name -notin $now.On) { $now.On += $name }
    [void](Sparehost @('start', $name))
    if ($now.Code -ne 0) { Result "$title : start" 'FAILED, see above'; return }
    Result "$title : start" 'worked'
    Wait-Seconds $boot 'its system starts'
    if (Picture $name '1-started') { Result "$title : picture" 'saved' } else { Result "$title : picture" 'FAILED' }
    & $type $name
    $typed = $now.Code -eq 0
    Wait-Seconds 5 'what was typed appears'
    if ((Picture $name '2-typed') -and $typed) { Result "$title : type" 'sent; look at picture 2' } else { Result "$title : type" 'FAILED' }
    [void](Sparehost @('settings', $name))
    [void](Sparehost @('stop', $name))
    $state = Wait-Off $name
    if ($state -eq 'stopped') { Result "$title : shut down" 'worked'; return }
    Result "$title : shut down" "still $state after 3 minutes"
    if (Ask "Turn $name off now, like pulling its plug?") { [void](Sparehost @('stop', $name, '--force')); [void](Wait-Off $name) }
}

function Main {
    $system = Get-CimInstance Win32_OperatingSystem
    $processor = Get-CimInstance Win32_Processor | Select-Object -First 1
    $kind = @{ 9 = 'x64'; 12 = 'arm64' }[[int]$processor.Architecture]
    Note "===== Sparehost on a real PC, $(Get-Date -Format 'yyyy-MM-dd HH:mm') ====="
    Note "$($system.Caption) $($system.Version), $($processor.Name.Trim()) ($kind), $([math]::Round($system.TotalVisibleMemorySize / 1MB)) GB memory, $([math]::Round((Get-PSDrive C).Free / 1GB)) GB free on C:"

    # 1. Sparehost itself
    if (Test-Path $sparehost) { Note 'Sparehost is installed already.' }
    else {
        if (-not $Setup) {
            $places = @($PSScriptRoot, (Get-Location).Path, "$HOME\Downloads") | Where-Object { $_ -and (Test-Path $_) }
            $Setup = Get-ChildItem $places -Filter "Sparehost.App-win-$kind-Setup.exe" -File | Select-Object -First 1 -ExpandProperty FullName
        }
        if (-not $Setup -or -not (Test-Path $Setup)) { throw "The Setup file isn't here. Put Sparehost.App-win-$kind-Setup.exe in Downloads, or give its place: -Setup PATH" }
        Note "Setup file: $Setup"
        Note "  SHA-256 $((Get-FileHash $Setup -Algorithm SHA256).Hash.ToLower())"
        Note 'If Windows says "Windows protected your PC": click More info, then Run anyway. Sparehost has no paid certificate yet.'
        if (-not (Ask 'Install Sparehost for you? It needs no administrator.')) { Result 'Install' 'skipped'; return }
        $run = Start-Process $Setup -ArgumentList '--silent' -Wait -PassThru
        if ($run.ExitCode -ne 0 -or -not (Test-Path $sparehost)) { Result 'Install' "FAILED ($($run.ExitCode))"; return }
        Result 'Install' 'worked'
    }
    [void](Sparehost @('--version'))
    Result 'The command' $(if ($now.Code -eq 0) { 'answers' } else { 'FAILED' })
    $path = [Environment]::GetEnvironmentVariable('Path', 'User') -split ';'
    Result 'The command in new terminals' $(if ($path -contains $app) { 'is on PATH' } else { 'is NOT on PATH' })

    # 2. What this PC needs
    $findings = @(Sparehost @('doctor') | ForEach-Object { $_ })
    $restart = $false
    foreach ($finding in $findings | Where-Object { -not $_.ok }) {
        Note ''; Note "$($finding.title). $($finding.detail)"
        # Only these two are ever changed from here; the exact command is shown first.
        if (-not $finding.fix -or $finding.id -notin 'hypervisor', 'qemu') { continue }
        Note "  Command: $($finding.fix.program) $($finding.fix.arguments)"
        if (-not (Ask "Run it now? $(if ($finding.fix.'needs-admin') { 'Windows asks you to allow it.' })")) { Result $finding.title 'left as it is'; continue }
        $how = @{ FilePath = $finding.fix.program; ArgumentList = $finding.fix.arguments; Wait = $true; PassThru = $true }
        if ($finding.fix.'needs-admin') { $how.Verb = 'RunAs' }
        try { $ended = (Start-Process @how).ExitCode } catch { $ended = "not run: $($_.Exception.Message)" }
        # 3010 is how Windows says: done, after a restart.
        Result $finding.fix.label $(if ($ended -in 0, 3010) { 'done' } else { "FAILED ($ended)" })
        if ($ended -in 0, 3010 -and $finding.fix.'needs-restart') { $restart = $true }
    }
    if ($restart) {
        Note ''; Note 'Windows has to restart before machines can run. After it, run the same line again.'
        if (Ask 'Restart this PC now? Save your work first.') { $now.Restart = $true }
        return
    }
    $findings = @(Sparehost @('doctor') | ForEach-Object { $_ })
    foreach ($finding in $findings) { Result "Check: $($finding.id)" $(if ($finding.ok) { 'ready' } else { $finding.title }) }
    if ($OnlyCheck) { return }
    if ($findings | Where-Object { -not $_.ok -and $_.id -ne 'android' }) { Note 'This PC is not ready for machines yet, so none is made. See the checks above.'; return }

    # 3. Ubuntu: a terminal is opened in it and a line typed there
    Prove 'an Ubuntu machine' 'prove-ubuntu' @('--ubuntu') 'It downloads Ubuntu and installs it by itself, which can take an hour.' 90 {
        param($name)
        [void](Sparehost @('action', $name, 'key', 'ctrl+alt+t')); Wait-Seconds 8 'its terminal opens'
        [void](Sparehost @('action', $name, 'type', 'uname -a; echo Sparehost works'))
        if ($now.Code -eq 0) { [void](Sparehost @('action', $name, 'key', 'return')) }
    }

    # 4. Windows 11 from a disc file, then an Android phone
    if ($WindowsDisc) {
        if (Test-Path $WindowsDisc) {
            Prove 'a Windows 11 machine' 'prove-windows' @('--windows', '--iso', (Resolve-Path $WindowsDisc).Path) 'It needs your own license, and can take an hour.' 120 {
                param($name)
                [void](Sparehost @('action', $name, 'key', 'win+r')); Wait-Seconds 3 'the Run box opens'
                [void](Sparehost @('action', $name, 'type', 'notepad')); [void](Sparehost @('action', $name, 'key', 'return')); Wait-Seconds 8 'Notepad opens'
                [void](Sparehost @('action', $name, 'type', 'Sparehost works'))
            }
        }
        else { Result 'a Windows 11 machine' "no disc file at $WindowsDisc" }
    }
    Note ''
    Note 'An Android phone needs your yes to Google''s terms, and only a person can give it: in Sparehost choose New Virtual Machine,'
    Note 'then Android, read the terms, and click "I agree" if you do. You can close that page without making a phone.'
    if (Ask 'Open Sparehost now for that?') { Start-Process "$app\Sparehost.exe"; if (-not $now.Answers) { [void](Read-Host 'Press Enter here when you have agreed, or decided not to') } }
    Prove 'an Android phone' 'prove-android' @('--android') 'It downloads several GB from Google. If you did not agree to the terms, say n.' 60 {
        param($name)
        [void](Sparehost @('adb', $name, 'shell', 'am', 'start', '-a', 'android.intent.action.INSERT', '-t', 'vnd.android.cursor.dir/contact')); Wait-Seconds 8 'a new contact opens (it is not saved)'
        [void](Sparehost @('action', $name, 'type', 'Sparehost works'))
    }
}

# Whatever this script started and didn't see stop: asks it to shut down, and says what is still on after that.
function Stop-Ours {
    foreach ($name in $now.On) {
        $state = State $name
        if ($now.Code -ne 0) { continue }   # there is no such machine: making it failed
        if ($state -ne 'stopped') {
            Note "$name is still on, so it is shut down now. That can take 3 minutes."
            [void](Sparehost @('stop', $name))
            $state = Wait-Off $name
        }
        if ($state -eq 'stopped') { Result "$name at the end" 'off' }
        else { Result "$name at the end" "STILL ON ($state). Turn it off in Sparehost, or with: sparehost stop $name --force" }
    }
    $now.On = @()
}

function Finish {
    Note ''; Note '===== In short ====='
    foreach ($line in $results) { Note $line }
    Note "Report folder: $Report"
    Note 'Look at the pictures before you send the folder: they show the machines'' screens. The machines stay until you delete them in Sparehost.'
}

$done = $false
try { Main; $done = $true }
catch { Note "STOPPED: $($_.Exception.Message)"; $done = $true }
finally {
    # Also after Ctrl+C, when nothing after this block runs any more.
    if (-not $done) { Note 'STOPPED by you.' }
    try { Stop-Ours; Finish } finally { [Console]::OutputEncoding = $codepage }
}
if ($now.Restart) { Restart-Computer }
