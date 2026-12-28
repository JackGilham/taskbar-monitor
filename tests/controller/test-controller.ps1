#requires -Version 5.1
# Synthetic Switch reports and off-screen graph tests. Never register for input or open a device.
param([Parameter(Mandatory)] [string]$Dll)
$ErrorActionPreference = 'Stop'
$WarningPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$path = (Resolve-Path -LiteralPath $Dll).Path
$assembly = [Reflection.Assembly]::LoadFrom($path)
$null = [Reflection.Assembly]::LoadFrom((Join-Path (Split-Path -Parent $path) 'Newtonsoft.Json.dll'))
$sessionType = $assembly.GetType('TaskbarMonitor.Controllers.ControllerSession', $true)
$deviceType = $assembly.GetType('TaskbarMonitor.Controllers.ControllerDevice', $true)
$graphType = $assembly.GetType('TaskbarMonitor.Controllers.ControllerGraph', $true)
$passed = 0
function Confirm-Result([string]$name, [bool]$condition) {
    if (!$condition) { throw "FAIL $name" }
    $script:passed++
    "PASS $name"
}
function New-Session { [Activator]::CreateInstance($sessionType, $true) }

$bus = 'BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002057E_PID&2009\8&00000000&0&E417D8000102_C00000000'
Confirm-Result '8BitDo Bluetooth HID parent' ($deviceType::Matches($bus.ToLowerInvariant()))
Confirm-Result 'another Switch Pro manufacturer' (!$deviceType::Matches($bus.Replace('E417D8','112233')))
Confirm-Result 'different model' (!$deviceType::Matches($bus.Replace('2009','2006')))
Confirm-Result 'USB and partial matches excluded' (!$deviceType::Matches('USB\' + $bus))
Confirm-Result 'malformed address' (!$deviceType::Matches($bus.Replace('000102','123')))

$command = $deviceType::DeviceInfoRequest(31)
Confirm-Result 'only a device-info request with neutral motors and four-bit sequence' (
    $command.Length -eq 49 -and [BitConverter]::ToString($command,0,11) -eq '01-0F-00-01-40-40-00-01-40-40-02' -and
    !($command[11..48] | Where-Object { $_ -ne 0 }))

$simple = [byte[]](0x3f,0,0,8,0,128,0,128,0,128,240,127)
function Send-Neutral($session, [int]$start, [int]$end) {
    for ($at = $start; $at -le $end; $at += 100) {
        $session.Observe($simple,0,$simple.Length,$at)
    }
}
function New-Report([byte]$id, [byte]$flags) {
    $data = [byte[]]::new(49)
    $data[0] = $id
    $data[2] = $flags
    $data[13] = 0x82
    $data[14] = 2
    return ,$data
}

$session = New-Session
Confirm-Result 'silence is not idle input' ($null -eq $session.TryReserveQuery(60000,$false))
Send-Neutral $session 0 9900
Confirm-Result 'no early query or false simple-mode battery' (
    $null -eq $session.TryReserveQuery(9999,$false) -and !$session.Sample(9999).History.Count)
Send-Neutral $session 10000 10500
Confirm-Result 'passive mode never reserves a query' ($null -eq $session.TryReserveQuery(10500,$true))
Confirm-Result 'query deadline is measured from the last report' ($session.TryReserveQuery(10600,$false) -eq 10750)
Confirm-Result 'duplicate query refused' ($null -eq $session.TryReserveQuery(10601,$false))
Send-Neutral $session 10600 70500
Confirm-Result 'failed request also backs off for a minute' (
    $null -eq $session.TryReserveQuery(70599,$false) -and $null -ne $session.TryReserveQuery(70600,$false))

foreach ($index in 1,2,3,5,7,9,11) {
    $session = New-Session
    Send-Neutral $session 0 10000
    $active = $simple.Clone()
    $active[$index] = 1
    $session.Observe($active,0,$active.Length,10005)
    Send-Neutral $session 10100 20000
    Confirm-Result "button, hat or axis activity at byte $index restarts the idle period" (
        $null -eq $session.TryReserveQuery(20000,$false))
}
$session = New-Session
Send-Neutral $session 0 10000
Confirm-Result 'stale input cannot authorize a query' ($null -eq $session.TryReserveQuery(10250,$false))
Send-Neutral $session 11000 12000
Confirm-Result 'a stream gap restarts the idle period' ($null -eq $session.TryReserveQuery(12000,$false))
$script:revocations = 0
$session.add_Interrupted({ $script:revocations++ })
Send-Neutral $session 12100 21000
$null = $session.TryReserveQuery(21000,$false)
$session.Interrupt()
Confirm-Result 'settings change or disconnect revokes a queued request' ($revocations -eq 1)
Send-Neutral $session 21100 81100
$null = $session.TryReserveQuery(81100,$false)
$session.Observe((New-Report 0x21 0x60),0,49,81110)
Confirm-Result 'command traffic revokes a queued request' ($revocations -eq 2)

$session = New-Session
$playing = $simple.Clone()
$playing[1] = 4
$sent = 0
for ($at = 0; $at -le 180000; $at += 100) {
    $inputReport = if ($at % 9000 -eq 0) { $playing } else { $simple }
    $session.Observe($inputReport,0,12,$at)
    if ($null -ne $session.TryReserveQuery($at,$false)) { $sent++ }
}
Confirm-Result 'no requests across three minutes of intermittent play' ($sent -eq 0)
Send-Neutral $session 180100 190100
Confirm-Result 'an uninterrupted pause permits the next query' ($null -ne $session.TryReserveQuery(190100,$false))
$session.Interrupt()
Send-Neutral $session 190200 260100
Confirm-Result 'switching to passive suppresses requests beyond the cooldown' ($null -eq $session.TryReserveQuery(260100,$true))

foreach ($id in 0x21,0x30,0x31) {
    foreach ($level in 0..4) {
        $session = New-Session
        $data = New-Report $id (($level -shl 5) -bor 0x1e)
        $session.Observe($data,0,$data.Length,0)
        $sample = $session.Sample(0)
        $status = if ($level -eq 4) { 'Full' } else { 'Charging' }
        Confirm-Result "report $id level $level ignores connection bits" (
            $null -ne $sample.Percent -and $sample.Percent -eq 25*$level -and $sample.Status -eq $status)
    }
}
$session = New-Session
$bad = New-Report 0x21 0x60
$bad[13] = 0
$session.Observe($bad,0,49,0)
$session.Observe((New-Report 0x30 0xe0),0,49,1)
$session.Observe((New-Report 0x30 0x60),0,2,2)
$session.Observe((New-Report 0x3f 0x60),0,49,3)
$session.Observe((New-Report 0x21 0x80),0,14,4)
$session.Observe((New-Report 0x40 0x60),0,49,5)
Confirm-Result 'invalid, rejected, short and unrelated reports leave a gap' (
    $session.Sample(5).Status -eq 'Waiting' -and $null -eq $session.Sample(5).Percent)

$packet = [byte[]]::new(394)
(New-Report 0x21 0x60).CopyTo($packet,32)
$session.Observe($packet,32,362,100)
$first = $session.Sample(100)
Confirm-Result 'live-format reply starts at the first sample' (
    $first.Value -eq '~75%' -and $first.Status -eq 'On battery' -and $first.History.Count -eq 1 -and $first.History[0] -eq 75)
Confirm-Result 'no per-tick repaint for identical data' ([object]::ReferenceEquals($session.Sample(1000),$first))
Send-Neutral $session 200 60000
Confirm-Result 'a passive reading postpones active polling' ($null -eq $session.TryReserveQuery(60000,$false))
$null = $session.Sample(60100)
$expired = $session.Sample(120100)
Confirm-Result 'stale readings expire and do not become zero' (
    $null -eq $expired.Percent -and $expired.History.Count -eq 3 -and $null -eq $expired.History[2])
Confirm-Result 'published history remains immutable' ($first.History.Count -eq 1)
$session.Observe((New-Report 0x30 0x40),0,49,300100)
$resumed = $session.Sample(300100)
Confirm-Result 'missed intervals are gaps on resume' (
    $resumed.History.Count -eq 6 -and $null -eq $resumed.History[4] -and $resumed.History[5] -eq 50)
Confirm-Result 'history is bounded after a long sleep' ($session.Sample(90000000).History.Count -eq 240)
Confirm-Result 'a new connection has no old readings' ((New-Session).Sample(0).History.Count -eq 0)

$legacy = [Newtonsoft.Json.JsonConvert]::DeserializeObject('{}',[TaskbarMonitor.Options])
Confirm-Result 'old settings default to idle queries' ($legacy.ControllerGraphEnabled -and !$legacy.ControllerPassiveOnly)
$legacy.ControllerPassiveOnly = $true
$legacy.ControllerGraphEnabled = $false
$legacy.CounterOptions = New-Object 'System.Collections.Generic.Dictionary[string,TaskbarMonitor.CounterOptions]'
$copy = [TaskbarMonitor.Options]::new()
$legacy.CopyTo($copy)
$restored = [Newtonsoft.Json.JsonConvert]::DeserializeObject([Newtonsoft.Json.JsonConvert]::SerializeObject($copy),[TaskbarMonitor.Options])
Confirm-Result 'settings survive dialog copy and JSON' ($restored.ControllerPassiveOnly -and !$restored.ControllerGraphEnabled)

foreach ($dpi in 96,144) {
    $bitmap = [Drawing.Bitmap]::new(400,90)
    $bitmap.SetResolution($dpi,$dpi)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $font = [Drawing.Font]::new('Arial',7,[Drawing.FontStyle]::Bold)
    try {
        $width = $graphType::MeasureWidth($graphics,$font,$font,40)
        $occupied = 400 + [TaskbarMonitor.Android.AndroidGraphRenderer]::SlotWidth(80)
        Confirm-Result "exact fit alongside phones at $dpi DPI" ($graphType::FittingWidth($width,$occupied,($occupied+$width)) -eq $width)
        Confirm-Result "one pixel short preserves the phone at $dpi DPI" ($graphType::FittingWidth($width,$occupied,($occupied+$width-1)) -eq 0)
        Confirm-Result "unknown width at $dpi DPI" ($graphType::FittingWidth($width,0,-1) -eq $width)
        $theme = [TaskbarMonitor.GraphTheme]::DefaultDarkTheme()
        $height = [int](48*$dpi/96)
        $graphType::Draw($graphics,$width,$height,$first,$theme,$font,$font,$true)
        $bar = $width - 9
        Confirm-Result "current bar is three quarters high at $dpi DPI" (
            $bitmap.GetPixel($bar,$height/4).ToArgb() -eq $theme.BarColor.ToArgb() -and
            $bitmap.GetPixel($bar,($height/4-1)).A -eq 0)
        $clear = $true
        for ($y=0; $y -lt $height; $y++) {
            if ($bitmap.GetPixel($width,$y).A -ne 0) { $clear = $false }
        }
        Confirm-Result "no overlap with the adjacent graph at $dpi DPI" $clear
    } finally {
        $font.Dispose()
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}
"All $passed controller checks passed."
