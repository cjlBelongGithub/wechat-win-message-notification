#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (-not [Environment]::Is64BitOperatingSystem -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    throw '此安装包仅支持 x64 Windows。'
}
$manifest = Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot 'release.json') | ConvertFrom-Json
$package = Join-Path $PSScriptRoot $manifest.Package
$certificate = Join-Path $PSScriptRoot $manifest.Certificate
foreach ($item in @(@($package, $manifest.PackageSha256), @($certificate, $manifest.CertificateSha256))) {
    if ((Get-FileHash -LiteralPath $item[0] -Algorithm SHA256).Hash -ne $item[1]) {
        throw '文件校验失败，请重新获取完整安装包。'
    }
}
$cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate)
if ($cert.Subject -ne 'CN=WxToastNotifier') { throw '签名证书主题不匹配。' }
$signature = Get-AuthenticodeSignature -LiteralPath $package
if (-not $signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
    throw '安装包签名与证书不匹配。'
}


$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
function Test-RequiredRuntime {
    if (-not (Test-Path -LiteralPath $dotnet)) { return $false }
    return [bool](& $dotnet --list-runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App 11\.' })
}
if (-not (Test-RequiredRuntime)) {
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw '请先安装 x64 .NET 11 Runtime，或安装 winget 后重试。'
    }
    Write-Host '正在通过 winget 安装 x64 .NET 11 Runtime…'
    winget install --id Microsoft.DotNet.Runtime.11 -e --architecture x64 --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0 -or -not (Test-RequiredRuntime)) { throw '.NET 运行时安装失败。' }
}
$trusted = Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Thumbprint -eq $cert.Thumbprint
if (-not $trusted) {
    Write-Host "正在信任本安装包的自签名证书 $($cert.Thumbprint)"
    Import-Certificate -FilePath $certificate -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
}
$rootCertificate = Get-ChildItem Cert:\LocalMachine\Root | Where-Object Thumbprint -eq $cert.Thumbprint
if (-not $rootCertificate) {
    Write-Host "Importing the self-signed package certificate into LocalMachine Root"
    Import-Certificate -FilePath $certificate -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
}
Add-AppxPackage -Path $package -ForceApplicationShutdown
$app = Get-AppxPackage -Name '6CA725C1-33CD-47A4-8B82-83753F2478B2' | Sort-Object Version -Descending | Select-Object -First 1
if (-not $app) { throw 'MSIX installed, but the app package could not be found.' }
Start-Process -FilePath explorer.exe -ArgumentList ('shell:AppsFolder\' + $app.PackageFamilyName + '!App')
Write-Host 'Install complete. The app has been started.' -ForegroundColor Green

