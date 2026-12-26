param(
    [Parameter(Mandatory)][string]$CertificateThumbprint,
    [Parameter(Mandatory)][string]$SignToolPath
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$manifest = [xml](Get-Content -Raw -Encoding UTF8 '.\WxToastNotifier\Package.appxmanifest')
$version = $manifest.Package.Identity.Version
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
if (-not $cert.HasPrivateKey -or $cert.Subject -ne 'CN=WxToastNotifier' -or $cert.NotAfter -le (Get-Date)) {
    throw '需要有效的 CN=WxToastNotifier 代码签名证书及其私钥。'
}
if (-not (Test-Path -LiteralPath $SignToolPath)) { throw '找不到 signtool.exe。' }
$out = Join-Path $root "artifacts\$version"
if (Test-Path -LiteralPath $out) { throw "发布目录已存在，请先核对版本：$out" }
$build = Join-Path $root ('.build-temp\release-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $build, $out -Force | Out-Null
$project = '.\WxToastNotifier\WxToastNotifier.csproj'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet restore $project --runtime win-x64 -p:Platform=x64 -p:Configuration=Release -p:SelfContained=false -p:WindowsAppSDKSelfContained=true
if ($LASTEXITCODE -ne 0) { throw '还原失败。' }
dotnet build $project -c Release --runtime win-x64 --no-restore -p:Platform=x64 -p:SelfContained=false -p:WindowsAppSDKSelfContained=true -p:GenerateAppxPackageOnBuild=true -p:AppxPackageSigningEnabled=false "-p:AppxPackageDir=$build/"
if ($LASTEXITCODE -ne 0) { throw '构建失败。' }
$packages = @(Get-ChildItem -LiteralPath $build -Recurse -Filter '*.msix')
if ($packages.Count -ne 1) { throw '无法唯一确定 MSIX。' }
$package = Join-Path $out $packages[0].Name
Copy-Item -LiteralPath $packages[0].FullName -Destination $package
& $SignToolPath sign /fd SHA256 /sha1 $cert.Thumbprint $package
if ($LASTEXITCODE -ne 0) { throw '签名失败。' }
$cer = Join-Path $out 'WxToastNotifier.cer'
[IO.File]::WriteAllBytes($cer, $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-Release.ps1') -Destination (Join-Path $out 'install.ps1')
@{
    Version = $version
    Package = [IO.Path]::GetFileName($package)
    Certificate = [IO.Path]::GetFileName($cer)
    PackageSha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    CertificateSha256 = (Get-FileHash -LiteralPath $cer -Algorithm SHA256).Hash
} | ConvertTo-Json | Set-Content -Encoding UTF8 (Join-Path $out 'release.json')
Write-Host "发布文件已写入 $out"

