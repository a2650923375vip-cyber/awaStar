# 轻量 CDP 客户端（供 PowerShell 侧调试 awaStar 用）
# 用法：
#   . .\cdp.ps1
#   $t = Get-CdpTarget -Filter { $_.type -eq 'page' -and $_.url -like '*popup.html*' }
#   $c = Connect-Cdp $t
#   Invoke-Cdp $c @{ id=1; method='Runtime.enable' } | Out-Null
#   $ev = Receive-CdpEvents $c 3000
#   Close-Cdp $c

function Get-CdpTarget {
    param(
        [scriptblock]$Filter
    )
    $portFile = Join-Path $env:LOCALAPPDATA 'awaStar\WebView2Data\EBWebView\DevToolsActivePort'
    if (-not (Test-Path $portFile)) { throw "找不到 DevToolsActivePort：$portFile" }
    $port = (Get-Content $portFile -First 1).Trim()
    $list = Invoke-RestMethod "http://127.0.0.1:$port/json/list"
    if ($Filter) { return $list | Where-Object $Filter }
    return $list
}

function Connect-Cdp {
    param($Target)
    $ws = New-Object System.Net.WebSockets.ClientWebSocket
    $ws.Options.KeepAliveInterval = [TimeSpan]::FromSeconds(5)
    $task = $ws.ConnectAsync([Uri]$Target.webSocketDebuggerUrl, [Threading.CancellationToken]::None)
    if (-not $task.Wait(8000)) { throw "连接 CDP 超时：$($Target.url)" }
    return [pscustomobject]@{ Socket = $ws; Url = $Target.url }
}

function Invoke-Cdp {
    param($Client, [hashtable]$Message)
    if ($Client.Socket.State -ne 'Open') { throw "CDP 连接已断开" }
    $json = $Message | ConvertTo-Json -Depth 12 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $seg = New-Object ArraySegment[byte] -ArgumentList @(,$bytes)
    $task = $Client.Socket.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [Threading.CancellationToken]::None)
    if (-not $task.Wait(6000)) { throw "发送 CDP 消息超时" }
}

function Receive-CdpEvents {
    param($Client, [int]$Milliseconds = 3000)
    $out = New-Object System.Collections.ArrayList
    $deadline = (Get-Date).AddMilliseconds($Milliseconds)
    $buffer = New-Object byte[] 1048576
    while ((Get-Date) -lt $deadline -and $Client.Socket.State -eq 'Open') {
        $seg = New-Object ArraySegment[byte] -ArgumentList @(,$buffer)
        $cts = [Threading.CancellationTokenSource]::new(300)
        $task = $null
        try { $task = $Client.Socket.ReceiveAsync($seg, $cts.Token) } catch { break }
        $ok = $false
        try { $ok = $task.Wait(300) } catch { break }
        if (-not $ok) { continue }
        if ($task.Result.MessageType -eq [System.Net.WebSockets.WebSocketMessageType]::Close) { break }
        $text = [Text.Encoding]::UTF8.GetString($buffer, 0, $task.Result.Count)
        [void]$out.Add($text)
        if ($task.Result.EndOfMessage -eq $false) {
            # 继续读完整帧
            while ($true) {
                $seg2 = New-Object ArraySegment[byte] -ArgumentList @(,$buffer)
                $t2 = $Client.Socket.ReceiveAsync($seg2, [Threading.CancellationToken]::None)
                if (-not $t2.Wait(2000)) { break }
                $text += [Text.Encoding]::UTF8.GetString($buffer, 0, $t2.Result.Count)
                if ($t2.Result.EndOfMessage) { break }
            }
            $out[$out.Count - 1] = $text
        }
    }
    return $out
}

function Invoke-CdpEval {
    param($Client, [string]$Expression, [switch]$AwaitPromise, [int]$WaitMs = 3000)
    Invoke-Cdp $Client @{ id = 900; method = 'Runtime.evaluate'; params = @{ expression = $Expression; returnByValue = $true; awaitPromise = [bool]$AwaitPromise } }
    $events = Receive-CdpEvents $Client $WaitMs
    foreach ($e in $events) {
        if ($e -match '"id":900') { return ($e | ConvertFrom-Json) }
    }
    return $null
}

function Close-Cdp {
    param($Client)
    try {
        if ($Client.Socket.State -eq 'Open') {
            $Client.Socket.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, 'bye', [Threading.CancellationToken]::None).Wait(2000) | Out-Null
        }
    } catch { }
    try { $Client.Socket.Dispose() } catch { }
}
