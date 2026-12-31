<#
.SYNOPSIS
  Prints through the Windows spooler with a simulated Zebra. Nothing is installed: the agent runs with --portable.
.DESCRIPTION
  Needs a printer on a Standard TCP/IP port 127.0.0.1:<ZebraPort> in RAW mode (any driver that takes raw data), and nothing else
  listening on that port. Example:
    powershell -ExecutionPolicy Bypass -File tests\windows\run.ps1 -Printer "ZPL Emulator" -Out C:\temp\pc-test
#>
param(
    [Parameter(Mandatory)] [string]$Printer,
    [int]$ZebraPort = 9103,
    [string]$Out = (Join-Path $env:TEMP 'printcourier-test')
)

$ErrorActionPreference = 'Stop'
$env:PRINTCOURIER_LANG = 'en'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$dotnet = if (Test-Path 'C:\Program Files\dotnet\dotnet.exe') { 'C:\Program Files\dotnet\dotnet.exe' } else { 'dotnet' }
$script:failed = 0
New-Item $Out -ItemType Directory -Force | Out-Null
Add-Type -AssemblyName System.Drawing, UIAutomationClient, UIAutomationTypes

function Check([string]$name, [bool]$ok, $detail) {
    if (-not $ok) { $script:failed++ }
    Write-Host ("{0} {1}: {2}" -f $(if ($ok) { 'ok  ' } else { 'FAIL' }), $name, $detail)
}

# A pretend Zebra. Mode is in a file: ok, paper; what it is told to print goes to zebra.bin.
$modeFile = Join-Path $Out 'mode.txt'; $printed = Join-Path $Out 'zebra.bin'
function Start-Zebra([string]$mode) {
    Set-Content $modeFile $mode -NoNewline
    $script:zebra = Start-Job -ArgumentList $ZebraPort, $modeFile, $printed {
        param($port, $modeFile, $printed)
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port); $listener.Start()
        while ($true) {
            $client = $listener.AcceptTcpClient(); $stream = $client.GetStream(); $stream.ReadTimeout = 15000
            $all = [IO.MemoryStream]::new(); $chunk = [byte[]]::new(65536)
            try {
                while (($n = $stream.Read($chunk, 0, $chunk.Length)) -gt 0) {
                    $all.Write($chunk, 0, $n)
                    if ($all.Length -eq 3 -and [Text.Encoding]::ASCII.GetString($all.ToArray()) -eq '~HS') {
                        $paper = if ((Get-Content $modeFile -Raw) -eq 'paper') { 1 } else { 0 }
                        $s = [char]2; $e = [char]3 + "`r`n"
                        $answer = [Text.Encoding]::ASCII.GetBytes("${s}030,$paper,0,0000,000,0,0,0,000,0,0,0$e${s}000,0,0,0,0,2,4,0,00000000,1,000$e${s}1234,0$e")
                        $stream.Write($answer, 0, $answer.Length); $all.SetLength(0)
                    }
                }
            } catch { }
            if ($all.Length -gt 0) { $file = [IO.File]::Open($printed, 'Append'); $all.WriteTo($file); $file.Close() }
            $client.Close()
        }
    }
    Start-Sleep -Seconds 2
}
function Stop-Zebra { Stop-Job $script:zebra; Remove-Job $script:zebra -Force }

function Connect([string]$origin) {
    $socket = [Net.WebSockets.ClientWebSocket]::new()
    $socket.Options.AddSubProtocol('printcourier.v1')
    if ($origin) { $socket.Options.SetRequestHeader('Origin', $origin) }
    @{ Socket = $socket; Connecting = $socket.ConnectAsync("ws://127.0.0.1:$script:port/", [Threading.CancellationToken]::None) }
}
function Receive($socket, [string]$type, [int]$seconds = 60) {
    $limit = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($seconds))
    while ($true) {
        $text = [IO.MemoryStream]::new()
        do {
            $buffer = [ArraySegment[byte]]::new([byte[]]::new(65536))
            $part = $socket.ReceiveAsync($buffer, $limit.Token).GetAwaiter().GetResult()
            $text.Write($buffer.Array, 0, $part.Count)
        } until ($part.EndOfMessage)
        $message = [Text.Encoding]::UTF8.GetString($text.ToArray()) | ConvertFrom-Json
        if ($message.type -eq $type) { return $message }
    }
}
function Send-Job($socket, [string]$format, [byte[]]$data) {
    $script:id++
    $json = @{ type = 'print'; id = $script:id; printer = $Printer; format = $format; data = [Convert]::ToBase64String($data); title = 'PrintCourier test' } | ConvertTo-Json -Compress
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $bytes = [ArraySegment[byte]]::new([Text.Encoding]::UTF8.GetBytes($json))
    $null = $socket.SendAsync($bytes, 'Text', $true, [Threading.CancellationToken]::None).GetAwaiter().GetResult()
    $result = Receive $socket 'printed'
    $result | Add-Member Seconds ([math]::Round($clock.Elapsed.TotalSeconds, 1)) -PassThru
}
function Get-PrintedSize { if (Test-Path $printed) { (Get-Item $printed).Length } else { 0 } }

if (Get-NetTCPConnection -LocalPort $ZebraPort -State Listen -ErrorAction SilentlyContinue) { throw "Something already listens on port $ZebraPort." }
if (Get-Process PrintCourier -ErrorAction SilentlyContinue) { throw 'PrintCourier is already running.' }
Remove-Item $printed -ErrorAction SilentlyContinue
& $dotnet build (Join-Path $root 'src\PrintCourier.Windows') -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
$exe = Get-ChildItem (Join-Path $root 'src\PrintCourier.Windows\bin\Debug') -Recurse -Filter PrintCourier.exe | Select-Object -First 1
$zpl = [Text.Encoding]::ASCII.GetBytes('^XA^CF0,40^FO40,40^FDPrintCourier^FS^XZ')
$script:id = 0
$agent = $null
# The test allows its made-up site; afterwards the decisions of the user are as they were.
$sites = Join-Path $env:LOCALAPPDATA 'PrintCourier\sites.json'
$sitesBefore = if (Test-Path $sites) { [IO.File]::ReadAllBytes($sites) } else { $null }
try {
    Start-Zebra ok
    $agent = Start-Process $exe.FullName -ArgumentList '--portable' -PassThru
    Start-Sleep -Seconds 4
    $script:port = 8743, 8744, 8745 | Where-Object { (Get-NetTCPConnection -LocalPort $_ -State Listen -ErrorAction SilentlyContinue).OwningProcess -eq $agent.Id } | Select-Object -First 1
    Check 'local interface' ($null -ne $script:port) "port $script:port"

    $c = Connect; $c.Connecting.GetAwaiter().GetResult() | Out-Null; $socket = $c.Socket
    $hello = Receive $socket 'hello'
    $hello.printers | Format-Table name, driver, port, default, @{ n = 'status'; e = { $_.status.code } } -AutoSize | Out-String -Width 200 | Write-Host
    Check 'hello' ($hello.os -eq 'windows' -and $hello.printers.name -contains $Printer) "$($hello.version), $($hello.printers.Count) printers"

    $r = Send-Job $socket zpl $zpl; Start-Sleep -Seconds 1
    Check 'ZPL' ($r.ok -and (Get-PrintedSize) -eq $zpl.Length) "ok=$($r.ok) $($r.error) $($r.Seconds) s, $(Get-PrintedSize) bytes"

    $size = Get-PrintedSize
    $r = Send-Job $socket zpl ([Text.Encoding]::ASCII.GetBytes("$([char]27)%-12345X@PJL INFO STATUS"))
    Check 'commands for another printer' (-not $r.ok -and (Get-PrintedSize) -eq $size) $r.error

    # The update compares these two with the offered release.
    $info = $exe.VersionInfo
    Check 'name and version of the program' ($info.ProductName -eq 'PrintCourier' -and $info.ProductVersion -eq $hello.version) "$($info.ProductName) $($info.ProductVersion)"

    Add-Type -AssemblyName System.Drawing
    $stream = 'BT /F1 30 Tf 40 200 Td (PrintCourier PDF) Tj ET'
    $parts = "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>",
        "<</Type/Page/Parent 2 0 R/MediaBox[0 0 288 432]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>",
        "<</Length $($stream.Length)>>stream`n$stream`nendstream", "<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>"
    $pdf = "%PDF-1.4`n"; $offsets = @()
    for ($i = 0; $i -lt $parts.Count; $i++) { $offsets += $pdf.Length; $pdf += "$($i + 1) 0 obj$($parts[$i])endobj`n" }
    $xref = $pdf.Length
    $pdf += "xref`n0 6`n0000000000 65535 f `n" + (($offsets | ForEach-Object { '{0:0000000000} 00000 n ' -f $_ }) -join "`n") + "`ntrailer<</Size 6/Root 1 0 R>>`nstartxref`n$xref`n%%EOF"
    $before = Get-PrintedSize
    $r = Send-Job $socket pdf ([Text.Encoding]::ASCII.GetBytes($pdf)); Start-Sleep -Seconds 1
    # A text only driver prints no pictures: this shows that the job went through, not what the page looks like.
    Check 'PDF' ($r.ok -and (Get-PrintedSize) -gt $before) "ok=$($r.ok) $($r.error) $($r.Seconds) s, $((Get-PrintedSize) - $before) bytes"
    $r = Send-Job $socket pdf ([Text.Encoding]::ASCII.GetBytes('not a pdf'))
    Check 'damaged PDF' (-not $r.ok) $r.error

    Set-Content $modeFile paper -NoNewline; $before = Get-PrintedSize
    $r = Send-Job $socket zpl $zpl
    Check 'out of labels' (-not $r.ok -and $r.notReady -and (Get-PrintedSize) -eq $before) "$($r.error) $($r.Seconds) s"
    Stop-Zebra
    $r = Send-Job $socket zpl $zpl
    Check 'printer off' (-not $r.ok -and $r.notReady) "$($r.error) $($r.Seconds) s"
    Check 'empty queue' (@(Get-PrintJob -PrinterName $Printer).Count -eq 0) "$(@(Get-PrintJob -PrinterName $Printer).Count) jobs"

    # An unknown site: a window asks, the keyboard does nothing, the button allows.
    $site = "https://test-$([Guid]::NewGuid().ToString('N')).example"
    $c = Connect $site; Start-Sleep -Seconds 3
    $byProcess = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $agent.Id)
    $window = [Windows.Automation.AutomationElement]::RootElement.FindAll('Children', $byProcess) | Where-Object { $_.Current.Name -like '*printing from the web*' } | Select-Object -First 1
    Check 'question' ($null -ne $window -and -not $c.Connecting.IsCompleted) $window.Current.Name
    $area = $window.Current.BoundingRectangle
    $picture = [Drawing.Bitmap]::new([int]$area.Width, [int]$area.Height)
    [Drawing.Graphics]::FromImage($picture).CopyFromScreen([int]$area.X, [int]$area.Y, 0, 0, $picture.Size)
    $picture.Save((Join-Path $Out 'question.png'))
    $allow = $window.FindFirst('Descendants', [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Allow'))
    $allow.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $done = $c.Connecting.Wait(10000)
    Check 'allowed site' ($done -and (Receive $c.Socket 'hello').type -eq 'hello') "connected=$done"
    $again = Connect $site
    Check 'asked only once' ($again.Connecting.Wait(5000)) "connected=$($again.Connecting.IsCompleted)"
}
finally {
    if ($script:zebra) { Stop-Job $script:zebra -ErrorAction SilentlyContinue; Remove-Job $script:zebra -Force -ErrorAction SilentlyContinue }
    if ($agent) {
        # The agent quits by itself, the same way the installer asks it.
        $quit = $null
        if ([Threading.EventWaitHandle]::TryOpenExisting('Local\PrintCourier.Quit', [ref]$quit)) { $null = $quit.Set() }
        Check 'quit' ($agent.WaitForExit(10000)) "exited=$($agent.HasExited)"
        if (-not $agent.HasExited) { Stop-Process -Id $agent.Id -Force }
    }
    if ($sitesBefore) { [IO.File]::WriteAllBytes($sites, $sitesBefore) } else { Remove-Item $sites -ErrorAction SilentlyContinue }
    Get-Content (Join-Path $env:LOCALAPPDATA "PrintCourier\log\agent-$(Get-Date -Format yyyyMMdd).log") -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -Last 25
}
Write-Host $(if ($script:failed) { "$script:failed checks failed" } else { 'All checks passed.' })
exit $script:failed
