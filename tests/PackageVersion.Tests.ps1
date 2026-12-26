. (Join-Path $PSScriptRoot '..\scripts\PackageVersion.ps1')
$cases = @(
    @('2.4.1.0', $null, '2.4.1.0'),
    @('2.4.1.0', '2.4.0.0', '2.4.1.0'),
    @('2.4.1.0', '2.4.1.0', '2.4.2.0'),
    @('2.4.1.0', '2.4.65535.1', '2.5.0.0')
)
foreach ($case in $cases) {
    $actual = Get-NextWxPackageVersion -BaseVersion ([version]$case[0]) -InstalledVersion $case[1]
    if ($actual.ToString() -ne $case[2]) { throw "版本计算失败：$actual，期望 $($case[2])" }
    Write-Output "通过：$actual"
}
