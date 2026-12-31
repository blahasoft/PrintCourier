<#
.SYNOPSIS
  Builds and signs dist\PrintCourier.exe for a release (one file with .NET inside).

.DESCRIPTION
  1. dotnet publish (Release, win-x64, single file),
  2. Authenticode signature with a time stamp, using a code signing certificate from the Windows certificate store
     (Cert:\CurrentUser\My or Cert:\LocalMachine\My). The key may be on a token or in a cloud service whose driver shows it
     in the store; the driver asks for the PIN itself.
  3. check of the signature, and the SHA-256 of the file.
  Without -Thumbprint (or the variable PRINTCOURIER_SIGN_THUMBPRINT) the only valid certificate is used; when there are more
  of them, the script lists them and stops.

  A signed agent accepts only an update signed by the same publisher (the same Subject of the certificate). After the first
  signed release, always release signed versions.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1
  powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1 -ListCertificates
  powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1 -Unsigned
#>
param(
    [string]$Thumbprint = $env:PRINTCOURIER_SIGN_THUMBPRINT,
    [switch]$Unsigned,
    [switch]$ListCertificates
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$output = Join-Path $root 'dist'
$exe = Join-Path $output 'PrintCourier.exe'
$dotnet = if (Test-Path 'C:\Program Files\dotnet\dotnet.exe') { 'C:\Program Files\dotnet\dotnet.exe' } else { 'dotnet' }

function Get-SigningCertificates {
    Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert | Where-Object { $_.HasPrivateKey } | Sort-Object NotAfter -Descending
}

function Show-Certificates($list) {
    $list | Select-Object Thumbprint, Subject, @{ n = 'ValidUntil'; e = { $_.NotAfter.ToString('yyyy-MM-dd') } } | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
}

function Find-Signtool {
    $found = @(Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue) +
        @(Get-ChildItem "$env:USERPROFILE\.nuget\packages\microsoft.windows.sdk.buildtools\*\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue)
    $latest = $found | Sort-Object { try { [version]$_.Directory.Parent.Name } catch { [version]'0.0' } } | Select-Object -Last 1
    if (-not $latest) { throw 'signtool.exe was not found. Install the Windows SDK (Signing Tools for Desktop Apps).' }
    $latest.FullName
}

$all = @(Get-SigningCertificates)
if ($ListCertificates) {
    if ($all.Count) { Show-Certificates $all } else { Write-Host 'There is no code signing certificate with a private key (is the token connected, or the cloud service signed in?).' }
    return
}

# Choose the certificate before the build, so that a mistake shows at once.
$certificate = $null
if (-not $Unsigned) {
    $valid = @($all | Where-Object { $_.NotAfter -gt (Get-Date) })
    if ($Thumbprint) {
        $wanted = ($Thumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
        $valid = @($valid | Where-Object { $_.Thumbprint -eq $wanted })
    }
    else {
        $valid = @($valid | Where-Object { $_.Subject -ne $_.Issuer })
    }
    if ($valid.Count -ne 1) {
        if ($all.Count) { Show-Certificates $all }
        throw "Found $($valid.Count) suitable certificates, one is needed. Choose it with -Thumbprint, or use -Unsigned."
    }
    $certificate = $valid[0]
    $signtool = Find-Signtool
    Write-Host "Signing as: $($certificate.Subject), valid until $($certificate.NotAfter.ToString('yyyy-MM-dd'))"
}

if (Test-Path $exe) { Remove-Item $exe -Force }
& $dotnet publish (Join-Path $root 'src\PrintCourier.Windows') -c Release -o $output
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

if ($certificate) {
    $store = if ($certificate.PSParentPath -like '*LocalMachine*') { @('/sm') } else { @() }
    $signed = $false
    foreach ($timestamp in 'http://timestamp.digicert.com', 'http://timestamp.sectigo.com', 'http://time.certum.pl') {
        & $signtool sign /sha1 $certificate.Thumbprint @store /fd SHA256 /tr $timestamp /td SHA256 /d 'PrintCourier' $exe
        if ($LASTEXITCODE -eq 0) { $signed = $true; break }
        Write-Warning "Signing with the time stamp from $timestamp failed, trying another one."
    }
    if (-not $signed) { throw 'Signing failed (is the token connected, or the cloud service signed in?).' }
    $check = Get-AuthenticodeSignature $exe
    if ($check.Status -ne 'Valid' -or -not $check.TimeStamperCertificate) { throw "The signature is not valid: $($check.StatusMessage)" }
}
else {
    Write-Warning 'Not signed: Windows SmartScreen warns about an unknown publisher.'
}

$version = (Get-Item $exe).VersionInfo.ProductVersion
Write-Host "$exe"
Write-Host "Version $version, $([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB, $(if ($certificate) { 'signed' } else { 'NOT SIGNED' })"
Write-Host "SHA-256 $((Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant())"
