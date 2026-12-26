function Get-NuGetProxyDiagnostic {
    $settings = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue
    $proxy = $env:http_proxy
    $source = 'http_proxy'
    if ($env:https_proxy) { $proxy = $env:https_proxy; $source = 'https_proxy' }
    if (-not $proxy -and $settings.ProxyEnable) {
        $proxy = $settings.ProxyServer
        $source = 'Windows 系统代理'
    }
    if (-not $proxy) {
        return [pscustomobject]@{ Source = '未检测到显式代理'; HostName = ''; Port = 0; Reachable = $null }
    }
    if ($proxy -match '(^|;)https=([^;]+)') { $proxy = $Matches[2] }
    elseif ($proxy -match '(^|;)http=([^;]+)') { $proxy = $Matches[2] }
    if ($proxy -notmatch '^\w+://') { $proxy = 'http://' + $proxy }
    try { $uri = [Uri]$proxy } catch {
        return [pscustomobject]@{ Source = $source; HostName = ''; Port = 0; Reachable = $null }
    }
    $client = [System.Net.Sockets.TcpClient]::new()
    $reachable = $false
    try {
        $task = $client.ConnectAsync($uri.DnsSafeHost, $uri.Port)
        $reachable = $task.Wait(1200) -and $client.Connected
    } catch { $reachable = $false }
    finally { $client.Dispose() }
    [pscustomobject]@{ Source = $source; HostName = $uri.DnsSafeHost; Port = $uri.Port; Reachable = $reachable }
}

function Write-NuGetProxyDiagnostic {
    $diagnostic = Get-NuGetProxyDiagnostic
    if (-not $diagnostic.HostName) {
        Write-Host "代理检查：$($diagnostic.Source)"
        return
    }
    Write-Host "代理检查：$($diagnostic.Source) $($diagnostic.HostName):$($diagnostic.Port)"
    if (-not $diagnostic.Reachable) {
        Write-Warning '代理端口无法连接。请启动代理程序，或在网络允许直连时使用 -NoProxyForNuGet。'
    }
}
