# Try the new Slotify web panel on a NON-shop PC, with fake units.
#
#   powershell -ExecutionPolicy Bypass -File windows\scripts\dev\try-web-panel.ps1
#
# - Uses the dev build and the repo's own dev database (windows\data), never
#   %ProgramData%\RentalSystem, so a real shop install is not touched.
# - Runs a private Mosquitto on 127.0.0.1 only (no LAN traffic to the broker).
#   Note: the server still announces itself on the LAN (UDP/mDNS), so do NOT
#   run this on the shop network.
# - Adds fake PCs/tablet, time on some, and a few coin drops, then opens the
#   panel at http://127.0.0.1:8090/. Press Enter in this window to stop.

$ErrorActionPreference = "Stop"
$windows = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$exe = Join-Path $windows "src\RentalServer\bin\Debug\net8.0-windows\RentalServer.exe"
$mosq = "C:\Program Files\mosquitto\mosquitto.exe"
$pub = "C:\Program Files\mosquitto\mosquitto_pub.exe"

if (Get-Process RentalServer -ErrorAction SilentlyContinue) {
    throw "May tumatakbong Slotify Server na. Isara muna ito."
}
if (-not (Test-Path $mosq)) { throw "Walang Mosquitto sa $mosq." }

if (-not (Test-Path $exe)) {
    Write-Host "Bina-build ang server (isang beses lang)..."
    dotnet build (Join-Path $windows "src\RentalServer\RentalServer.csproj") -c Debug | Out-Null
}

$conf = Join-Path $env:TEMP "slotify-try-mosquitto.conf"
"listener 1883 127.0.0.1`nallow_anonymous true" | Out-File -Encoding ascii $conf
$broker = Start-Process $mosq -ArgumentList "-c `"$conf`"" -PassThru -WindowStyle Hidden
Start-Sleep 2
$server = Start-Process $exe -PassThru
Write-Host "Hinihintay ang server..."
Start-Sleep 10

function Publish($topic, $json, [switch]$Retain) {
    # Pass JSON through a file: Windows PowerShell 5.1 strips quotes from native args.
    $f = New-TemporaryFile
    [IO.File]::WriteAllText($f, $json)
    $pubArgs = @("-h", "127.0.0.1", "-t", $topic, "-f", $f)
    if ($Retain) { $pubArgs += "-r" }
    & $pub @pubArgs
    Remove-Item $f
}

$units = @("PC-01", "PC-02", "PC-03", "PC-04", "PC-05", "PC-06", "PC-07", "PC-08")
foreach ($u in $units) {
    Publish "rental/station/$u/status" "{`"online`":true,`"deviceId`":`"$u`",`"deviceType`":`"pc`",`"appVersion`":`"1.3.4`"}" -Retain
}
Publish "rental/station/TAB-01/status" '{"online":true,"deviceId":"TAB-01","deviceType":"tab","appVersion":"1.3.4"}' -Retain
Publish "rental/coinacceptor/coin-01/status" '{"online":true,"deviceId":"coin-01","firmwareVersion":"1.3.2"}' -Retain
Start-Sleep 2

# Time on some units, through the panel's own API (same as clicking +1h etc.).
$headers = @{ "X-Slotify-Panel" = "1" }
function Add($id, $seconds) {
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8090/api/units/$id/add" -Headers $headers `
        -ContentType "application/json" -Body "{`"seconds`":$seconds}" | Out-Null
}
Add "PC-01" 7200; Add "PC-02" 240; Add "PC-03" 3600; Add "PC-05" 5400; Add "TAB-01" 1800

# A few coin drops: open a claim, drop a coin, close it.
$seq = [int](Get-Date -UFormat %s) % 100000
foreach ($drop in @(@("PC-06", 5), @("PC-06", 10))) {
    $seq++
    $now = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
    Publish "rental/station/$($drop[0])/claim/request" "{`"requestId`":`"try$seq`",`"stationId`":`"$($drop[0])`",`"requestedAt`":`"$now`"}"
    Start-Sleep 1
    Publish "rental/coinacceptor/coin-01/pulse" "{`"seqNo`":$seq,`"denomination`":$($drop[1]),`"pulseCount`":$($drop[1]),`"millisSinceBoot`":$($seq * 1000)}"
    Start-Sleep 1
}

# PC-08 goes offline so the "Offline" look shows.
Publish "rental/station/PC-08/status" '{"online":false,"deviceId":"PC-08","deviceType":"pc"}' -Retain

Start-Process "http://127.0.0.1:8090/"
Write-Host ""
Write-Host "Bukas na ang web panel sa browser: http://127.0.0.1:8090/"
Write-Host "Nasa likod din ang lumang Slotify Server window (may 'Web panel (beta)' button)."
Read-Host "Pindutin ang Enter dito para itigil ang test"

if (-not $server.HasExited) { $null = $server.CloseMainWindow(); $null = $server.WaitForExit(15000) }
if (-not $broker.HasExited) { Stop-Process -Id $broker.Id -Force }
Write-Host "Tapos. Naka-stop na ang test server at broker."
