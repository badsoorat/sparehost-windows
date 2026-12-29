# A stand-in written for Sparehost's tests. It is not vphone-windows and downloads nothing: it says the lines the real script
# is described to say and leaves an empty Disk.img. A folder with "fail" in its path fails.
param([string]$Destination, [string]$Device = 'iPhone17,3', [string]$Log)
$ErrorActionPreference = 'Stop'
Add-Content -Path (Join-Path $PSScriptRoot 'calls.txt') -Value "vphone-make.ps1 Destination=$Destination Device=$Device Log=$Log"
'STEP 1/2 Check this PC'
Start-Sleep -Milliseconds 300
'STEP 2/2 Make the phone'
foreach ($percent in 10, 40, 70, 100) {
    if ($Log -and (Test-Path "$Log.cancel")) { 'FAILED Cancelled'; exit 1 }
    "PROGRESS Making the phone: $percent%"
    Start-Sleep -Milliseconds 500
}
if ($Destination -like '*fail*') { 'FAILED This is the stand-in''s failure.'; exit 1 }
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
New-Item -ItemType File -Force -Path (Join-Path $Destination 'Disk.img') | Out-Null
"<plist version=""1.0""><dict><key>guestProductType</key><string>$Device</string></dict></plist>" | Set-Content -Encoding UTF8 -Path (Join-Path $Destination 'config.plist')
"DONE $Destination"
