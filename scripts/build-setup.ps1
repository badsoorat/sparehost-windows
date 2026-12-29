# Builds Sparehost for Windows into Setup files for Arm64 and x64, with everything a GitHub release needs but the signatures.
#
# Run it on Windows (Arm64 or x64) with the .NET 10 SDK, from the folder that has README.md in it:
#
#     & ([scriptblock]::Create((Get-Content -Raw scripts\build-setup.ps1)))
#
# That form also works where Windows doesn't let script files run. Options go after it, such as: -Version 0.1.1 -Only win-arm64
# The first run gets Velopack's packing tool (vpk) from nuget.org into .tools. Nothing is installed on the computer.
#
# Installed copies take only updates that are signed, so a release has a second step. The build names the files to sign. Put
# each signature beside its file as FILE.sig, then run the same line with -Finish: it checks every signature the way the app
# does and only then gives the update lists (releases.*.json) the name that installed copies look for.
#
# To try updates out without Sparehost's key: -TestKey PUBLIC_KEY.pem builds copies that trust that key instead. They have
# testkey in every file name, in the app's name and in the name of the list they read, so no real copy ever finds them.
param(
    [string]$Version,                                      # Directory.Build.props says it when left out
    [string[]]$Only = @('win-arm64', 'win-x64'),
    [string]$Out,                                          # dist when left out
    [string]$Tools,                                        # .tools when left out
    [string]$TestKey,
    [switch]$Finish,
    [string]$Root = $(if ($PSScriptRoot) { Split-Path $PSScriptRoot } else { (Get-Location).Path })
)
$ErrorActionPreference = 'Stop'
$velopack = '1.2.161'                                      # the same as the Velopack package in src\Sparehost\Sparehost.csproj

if (-not (Test-Path "$Root\src\Sparehost\Sparehost.csproj")) { throw "$Root isn't Sparehost's folder. Go there first, or give -Root." }
if (-not $Version) { $Version = ([xml](Get-Content -Raw "$Root\Directory.Build.props")).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "'$Version' isn't a version with three numbers. Velopack takes no fourth one." }
if (-not $Out) { $Out = "$Root\dist" }
if (-not $Tools) { $Tools = "$Root\.tools" }
$notes = "$Root\RELEASE-NOTES-$Version.md"
$key = if ($TestKey) { (Resolve-Path $TestKey).Path } else { "$Root\packaging\update-key.pem" }
$keyText = (Get-Content $key | Where-Object { $_ -and $_ -notmatch '^-' }) -join ''
if ([Convert]::FromBase64String($keyText).Length -ne 44) { throw "$key isn't an Ed25519 public key." }

# A program's words go to a log. When it fails, the end of the log is shown.
function Run([string]$Log, [string]$Program, [string[]]$Words) {
    $ErrorActionPreference = 'Continue'                    # Windows PowerShell takes a program's warnings for errors
    & $Program @Words *> $Log
    if ($LASTEXITCODE -ne 0) { Get-Content $Log -Tail 25 | Write-Host; throw "$Program failed ($LASTEXITCODE). All of it: $Log" }
}

# The key is inside Sparehost.dll as the text it is.
function Test-Key([byte[]]$Dll) { [Text.Encoding]::GetEncoding(28591).GetString($Dll).Contains($keyText) }

# The list "sha256sum -c" reads; the screen gets the sizes too.
function Write-Checksums {
    $made = Get-ChildItem $Out -File | Where-Object { $_.Name -match 'win-(arm64|x64)' } | Sort-Object Name |
        Select-Object @{ n = 'Sum'; e = { (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower() } }, Length, Name
    $made | ForEach-Object { "$($_.Sum)  $($_.Name)" } | Set-Content "$Out\checksums.txt" -Encoding ASCII
    $made | ForEach-Object { '{0}  {1,11}  {2}' -f $_.Sum, $_.Length, $_.Name }
}

$cache = (dotnet nuget locals global-packages --list) -replace '^[^:]*: ', ''
if ($Finish) {
    $lists = @(Get-ChildItem $Out -File | Where-Object { $_.Name -match '^releases\..*\.json(\.unsigned)?$' })
    if (-not $lists) { throw "$Out has no update list. Build first." }
    $library = [regex]::Match((Get-Content -Raw "$Root\src\Sparehost\Sparehost.csproj"), 'BouncyCastle\.Cryptography" Version="([^"]+)"').Groups[1].Value
    Add-Type -Path (Join-Path $cache "bouncycastle.cryptography\$library\lib\$(if ($PSVersionTable.PSVersion.Major -ge 6) { 'netstandard2.0' } else { 'net461' })\BouncyCastle.Cryptography.dll")
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $public = [Org.BouncyCastle.Security.PublicKeyFactory]::CreateKey([Convert]::FromBase64String($keyText))
    $wrong = @()
    foreach ($list in $lists) {
        $packages = @((Get-Content -Raw $list.FullName | ConvertFrom-Json).Assets)
        if (-not $packages) { $wrong += "$($list.Name) names no package." }
        foreach ($package in $packages) {
            $name = $package.FileName; $file = "$Out\$name"
            if (-not (Test-Path $file)) { $wrong += "$name isn't here."; continue }
            if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $package.SHA256) { $wrong += "$name isn't the file that $($list.Name) describes."; continue }
            $zip = [IO.Compression.ZipFile]::OpenRead($file)
            try {
                $inside = New-Object IO.MemoryStream
                $stream = ($zip.Entries | Where-Object { $_.FullName -eq 'lib/app/Sparehost.dll' }).Open()
                $stream.CopyTo($inside); $stream.Dispose()
            } finally { $zip.Dispose() }
            if (-not (Test-Key $inside.ToArray())) { $wrong += "$name trusts another update key than $key."; continue }
            if (-not (Test-Path "$file.sig")) { $wrong += "$name.sig is missing: that file isn't signed yet."; continue }
            # Also what sign_update prints without -p. The app reads only the signature itself, so only that is kept.
            $said = Get-Content -Raw "$file.sig"
            if ($said -match 'edSignature="([^"]+)"') { $said = $Matches[1] }
            $said = "$said".Trim()
            try { $signature = [Convert]::FromBase64String($said) } catch { $wrong += "$name.sig isn't a signature."; continue }
            $check = New-Object Org.BouncyCastle.Crypto.Signers.Ed25519Signer
            $check.Init($false, $public)
            $bytes = [IO.File]::ReadAllBytes($file)
            $check.BlockUpdate($bytes, 0, $bytes.Length)
            if (-not $check.VerifySignature($signature)) { $wrong += "$name.sig doesn't fit $name and $key."; continue }
            [IO.File]::WriteAllText("$file.sig", "$said`n")
            Write-Host "$name : signature is good"
        }
    }
    if ($wrong) {
        # A list that was finished before goes back too, so what is wrong can't be uploaded.
        $lists | Where-Object { $_.Name -notmatch '\.unsigned$' } | ForEach-Object { Move-Item $_.FullName "$($_.FullName).unsigned" -Force }
        throw "Not finished, don't publish these files:`n  " + ($wrong -join "`n  ")
    }
    $lists | Where-Object { $_.Name -match '\.unsigned$' } | ForEach-Object { Move-Item $_.FullName ($_.FullName -replace '\.unsigned$', '') -Force }
    Write-Checksums
    if ($TestKey) { Write-Host 'Finished, with a test key. Never publish these files.' }
    else { Write-Host 'Finished. Publish every file listed above, and checksums.txt, which is this list.' }
    return
}

New-Item -ItemType Directory -Force $Out | Out-Null
$vpk = "$Tools\vpk.exe"
if (-not (Test-Path $vpk)) { Run "$Out\vpk-install.log" dotnet @('tool', 'install', 'vpk', '--version', $velopack, '--tool-path', $Tools) }

$unsigned = @()
foreach ($rid in $Only) {
    $platform = @{ 'win-arm64' = 'ARM64'; 'win-x64' = 'x64' }[$rid]
    if (-not $platform) { throw "$rid isn't one of win-arm64, win-x64." }
    $work = "$Out\work\$rid"; $app = "$work\app"; $cli = "$work\cli"
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    New-Item -ItemType Directory -Force $app, $cli | Out-Null
    # Only this version's files of this kind of computer are left at the end.
    Get-ChildItem $Out -File | Where-Object { $_.Name -match [regex]::Escape($rid) } | Remove-Item

    Write-Host "$rid : the app"
    $words = @('publish', "$Root\src\Sparehost\Sparehost.csproj", '-c', 'Release', '-r', $rid, "-p:Platform=$platform", "-p:Version=$Version", '--self-contained', '-o', $app, '--disable-build-servers')
    if ($TestKey) { $words += "-p:UpdateKey=$key" }
    Run "$work\app.log" dotnet $words
    if (-not (Test-Key ([IO.File]::ReadAllBytes("$app\Sparehost.dll")))) { throw "The app wasn't built with $key." }
    Write-Host "$rid : the sparehost command"
    Run "$work\cli.log" dotnet @('publish', "$Root\src\Sparehost.Cli\Sparehost.Cli.csproj", '-c', 'Release', '-r', $rid, "-p:Version=$Version", '--self-contained', '-o', $cli, '--disable-build-servers')

    # The command goes beside the app and uses the same .NET files. Its .exe becomes sparehost.com: Windows tries .com before
    # .exe, so "sparehost" in a terminal is the command, while the app is Sparehost.exe. The name of its .dll is written inside
    # the .exe, so the three files called sparehost-cli.* keep their names.
    foreach ($file in Get-ChildItem $cli -File -Recurse) {
        $to = Join-Path $app $file.FullName.Substring($cli.Length + 1)
        if ($file.Name -eq 'sparehost-cli.exe') { $to = "$app\sparehost.com" }
        if ($file.Extension -eq '.pdb' -or (Test-Path $to)) { continue }
        New-Item -ItemType Directory -Force (Split-Path $to) | Out-Null
        Copy-Item $file.FullName $to
    }
    foreach ($name in 'Sparehost.exe', 'sparehost.com', 'sparehost-cli.dll', 'sparehost-cli.deps.json', 'sparehost-cli.runtimeconfig.json') {
        if (-not (Test-Path "$app\$name")) { throw "$name is missing from $app." }
    }
    # The licences of everything inside: the makers' own files from their packages, and packaging\licences for those without one.
    Copy-Item "$Root\LICENSE" "$app\LICENSE.txt"
    Copy-Item "$Root\NOTICE.md" "$app\NOTICE.md"
    Copy-Item "$Root\packaging\licences" "$app\licences" -Recurse
    $libraries = foreach ($name in 'Sparehost', 'sparehost-cli') { (Get-Content -Raw "$app\$name.deps.json" | ConvertFrom-Json).libraries.PSObject.Properties.Name }
    foreach ($library in $libraries | Sort-Object -Unique) {
        $id, $number = ($library -replace '^runtimepack\.', '').ToLower() -split '/'
        Get-ChildItem "$cache\$id\$number" -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(licen[cs]e|(third-party-)?notices?)\.' } |
            ForEach-Object { Copy-Item $_.FullName "$app\licences\$id-$($_.Name.ToLower())" }
    }

    # The channel is the kind of computer, so each one only ever finds updates of its own kind.
    Write-Host "$rid : Setup file and update files"
    $channel = if ($TestKey) { "$rid-testkey" } else { $rid }
    $words = @('pack', '--packId', 'Sparehost.App', '--packVersion', $Version, '--packDir', $app, '--mainExe', 'Sparehost.exe',
        '--packTitle', $(if ($TestKey) { 'Sparehost TESTKEY' } else { 'Sparehost' }), '--packAuthors', 'Sparehost', '--icon', "$Root\src\Sparehost\Assets\Sparehost.ico",
        '--runtime', $rid, '--channel', $channel, '--shortcuts', 'StartMenuRoot', '--delta', 'None', '--outputDir', $Out)
    if (Test-Path $notes) { $words += '--releaseNotes', $notes }
    Run "$work\pack.log" $vpk $words
    # Installed copies look for these lists. They get their names back in the second step, once the packages are signed. vpk
    # writes the list of the other kind of computer again too, so all of them are renamed each time.
    Get-ChildItem $Out -File | Where-Object { $_.Name -match '^releases\..*\.json$' } | ForEach-Object { Move-Item $_.FullName "$($_.FullName).unsigned" -Force }
    $unsigned += "Sparehost.App-$Version-$channel-full.nupkg"
}
Write-Checksums
Write-Host "`nNOT READY TO PUBLISH. Installed copies take only signed updates. To sign:"
$unsigned | ForEach-Object { Write-Host "  $Out\$_" }
if ($TestKey) { Write-Host 'Sign each with the test key, put the base64 text beside it as FILE.sig, and run this again with -Finish and the same -TestKey.' }
else {
    Write-Host 'On the Mac that has the key, with Sparkle''s sign_update, for each file:'
    Write-Host '  sign_update --account sparehost -p FILE > FILE.sig'
    Write-Host 'Put each FILE.sig beside its file here, and run this again with -Finish.'
}
