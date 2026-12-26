function Get-NextWxPackageVersion {
    param(
        [Parameter(Mandatory)][version]$BaseVersion,
        [version]$InstalledVersion
    )
    if (-not $InstalledVersion -or $BaseVersion -gt $InstalledVersion) { return $BaseVersion }

    # 每次升级增加第三段，第四段归零。溢出时向前进位。
    $major = $InstalledVersion.Major
    $minor = $InstalledVersion.Minor
    $build = [Math]::Max(0, $InstalledVersion.Build) + 1
    if ($build -gt 65535) { $build = 0; $minor++ }
    if ($minor -gt 65535) { $minor = 0; $major++ }
    if ($major -gt 65535) { throw 'MSIX 版本号已达到上限。' }
    return [version]::new($major, $minor, $build, 0)
}
