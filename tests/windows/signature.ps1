<#
.SYNOPSIS
  Checks how the agent verifies the signature of an update. Needs a program signed by a trusted publisher; nothing is installed.
    powershell -ExecutionPolicy Bypass -File tests\windows\signature.ps1 -Signed dist\PrintCourier.exe -Out C:\temp\pc-signature
#>
param(
    [Parameter(Mandatory)] [string]$Signed,
    [string]$Out = (Join-Path $env:TEMP 'printcourier-signature')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$dotnet = if (Test-Path 'C:\Program Files\dotnet\dotnet.exe') { 'C:\Program Files\dotnet\dotnet.exe' } else { 'dotnet' }
New-Item $Out -ItemType Directory -Force | Out-Null
$source = Join-Path $root 'src\PrintCourier.Windows\Signature.cs'
Set-Content (Join-Path $Out 'check.csproj') "<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><Compile Include=`"$source`" /></ItemGroup></Project>"
Set-Content (Join-Path $Out 'Program.cs') 'Console.WriteLine(PrintCourier.WindowsApp.Signature.SamePublisher(args[0], args[1]));'
& $dotnet build $Out -c Release -o (Join-Path $Out 'bin') -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }

$copy = Join-Path $Out 'copy.exe'; $changed = Join-Path $Out 'changed.exe'; $unsigned = Join-Path $Out 'bin\check.exe'
Copy-Item $Signed $copy -Force
$bytes = [IO.File]::ReadAllBytes($Signed); $middle = [int]($bytes.Length / 2); $bytes[$middle] = $bytes[$middle] -bxor 1
[IO.File]::WriteAllBytes($changed, $bytes)

$failed = 0
foreach ($case in @('same publisher', $copy, 'True'), @('changed file', $changed, 'False'), @('another publisher', $dotnet, 'False'), @('not signed', $unsigned, 'False')) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $answer = & $unsigned $Signed $case[1]
    $ok = $answer -eq $case[2]; if (-not $ok) { $failed++ }
    Write-Host ("{0} {1}: {2} ({3:0.0} s)" -f $(if ($ok) { 'ok  ' } else { 'FAIL' }), $case[0], $answer, $clock.Elapsed.TotalSeconds)
}
Remove-Item $copy, $changed
Write-Host $(if ($failed) { "$failed checks failed" } else { 'All checks passed.' })
exit $failed
