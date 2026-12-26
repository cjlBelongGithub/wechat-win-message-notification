param(
    [string]$NuGetSource = "",
    [switch]$NoProxyForNuGet
)

#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
. (Join-Path $PSScriptRoot 'scripts\NetworkDiagnostics.ps1')
. (Join-Path $PSScriptRoot 'scripts\PackageVersion.ps1')

function Test-DotNetSdk {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { return $false }
    $sdks = dotnet --list-sdks
    return [bool]($sdks | Where-Object { $_ -match '^11\.' })
}

if (-not (Test-DotNetSdk)) {
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw '请先安装 .NET 11 SDK，或安装 winget 后重试。'
    }
    Write-Host '正在安装 .NET 11 SDK…' -ForegroundColor Cyan
    winget install --id Microsoft.DotNet.SDK.11 -e --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0) { throw '.NET SDK 安装失败。' }
    $env:Path = "$env:ProgramFiles\dotnet;$env:Path"
    if (-not (Test-DotNetSdk)) { throw '未找到 .NET 11 SDK，请检查安装和 PATH。' }
}

$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'ARM64' } else { 'x64' }
$rid = 'win-' + $arch.ToLowerInvariant()
$packageName = '6CA725C1-33CD-47A4-8B82-83753F2478B2'
$manifest = [xml](Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot 'WxToastNotifier\Package.appxmanifest'))
$baseVersion = [version]$manifest.Package.Identity.Version
$installed = @(Get-AppxPackage -AllUsers -Name $packageName -ErrorAction Stop)
$installedVersion = $installed | ForEach-Object { [version]$_.Version.ToString() } |
    Sort-Object -Descending | Select-Object -First 1
$packageVersion = Get-NextWxPackageVersion -BaseVersion $baseVersion -InstalledVersion $installedVersion
Write-Host "本次 MSIX 版本：$packageVersion"
$project = Join-Path $PSScriptRoot 'WxToastNotifier\WxToastNotifier.csproj'
$restoreArgs = @('restore', $project, "-p:RuntimeIdentifier=$rid", "-p:Platform=$arch",
    '-p:Configuration=Release', '-p:SelfContained=false')
if ($NuGetSource) { $restoreArgs += @('--source', $NuGetSource) }
Write-Host '正在还原 NuGet 依赖…' -ForegroundColor Cyan
Write-NuGetProxyDiagnostic
$previousNoProxy = [Environment]::GetEnvironmentVariable('no_proxy', 'Process')
try {
    if ($NoProxyForNuGet) {
        $hosts = @('api.nuget.org', 'globalcdn.nuget.org', 'data.nuget.org')
        if ($NuGetSource -match '^https?://') { $hosts += ([Uri]$NuGetSource).DnsSafeHost }
        if ($previousNoProxy) { $hosts += $previousNoProxy }
        $env:no_proxy = $hosts -join ','
        Write-Host '本次还原将对指定 NuGet 域名尝试直连。' -ForegroundColor Cyan
    }
    & dotnet @restoreArgs
    $restoreExitCode = $LASTEXITCODE
}
finally {
    if ($NoProxyForNuGet) { [Environment]::SetEnvironmentVariable('no_proxy', $previousNoProxy, 'Process') }
}
if ($restoreExitCode -ne 0) {
    throw '依赖还原失败。请检查 DNS、代理及 HTTPS 连接。网络允许直连时可用 -NoProxyForNuGet，或用 -NuGetSource 指定可信源。'
}

# 依赖可用后再创建或信任签名证书。
$subject = 'CN=WxToastNotifier'
$cert = Get-ChildItem Cert:\CurrentUser\My |
    Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
    Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject $subject -KeyUsage DigitalSignature `
        -CertStoreLocation Cert:\CurrentUser\My `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
}
$cer = Join-Path $env:TEMP 'WxToastNotifier.cer'
Export-Certificate -Cert $cert -FilePath $cer -Force | Out-Null
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null

# 每次生成独立目录，保留已有构建产物。
$out = Join-Path $PSScriptRoot ("WxToastNotifier\AppPackages\build-" + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$buildTemp = Join-Path $PSScriptRoot '.build-temp'
New-Item -ItemType Directory -Path $buildTemp -Force | Out-Null
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
try {
    $env:TEMP = $buildTemp
    $env:TMP = $buildTemp
    dotnet build $project -c Release --runtime $rid --self-contained false --no-restore "-p:Platform=$arch" `
        -p:GenerateAppxPackageOnBuild=true "-p:WxPackageVersion=$packageVersion" "-p:PackageCertificateThumbprint=$($cert.Thumbprint)" "-p:AppxPackageDir=$out/"
    $buildExitCode = $LASTEXITCODE
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
}
if ($buildExitCode -ne 0) { throw '构建失败，请查看上面的错误。' }

$msix = Get-ChildItem $out -Recurse -Filter '*.msix' | Where-Object { $_.FullName -notmatch '\\Dependencies\\' } | Select-Object -First 1
if (-not $msix) { throw "未找到 MSIX 安装包，请检查 $out。" }
$deps = @(Get-ChildItem $out -Recurse -Include *.msix, *.appx |
    Where-Object { $_.FullName -match "\\Dependencies\\$arch\\" } | ForEach-Object FullName)
$params = @{ Path = $msix.FullName; ForceApplicationShutdown = $true; ForceUpdateFromAnyVersion = $true }
if ($deps) { $params.DependencyPath = $deps }
Add-AppxPackage @params

$pkg = Get-AppxPackage -Name $packageName
if ($pkg) { Start-Process explorer.exe "shell:AppsFolder\$($pkg.PackageFamilyName)!App" }
Write-Host '安装完成。请在微信消息助手中检查开机自启和提醒设置。' -ForegroundColor Green
