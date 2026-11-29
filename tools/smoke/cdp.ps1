param([string]$Js = "", [string]$Shot = "", [int]$Port = 9222)
# Minimal Chrome DevTools Protocol client for the app's WebView2: evaluate JS and/or save a screenshot.
$targets = Invoke-RestMethod "http://127.0.0.1:$Port/json"
$page = $targets | Where-Object { $_.type -eq 'page' } | Select-Object -First 1
$ws = [System.Net.WebSockets.ClientWebSocket]::new()
$ws.Options.KeepAliveInterval = [TimeSpan]::Zero
$ws.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait()
$script:id = 0
function Send-Cdp([string]$method, $params) {
    $script:id++
    $msg = @{ id = $script:id; method = $method; params = $params } | ConvertTo-Json -Depth 10 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($msg)
    $ws.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, [Threading.CancellationToken]::None).Wait()
    $buffer = [byte[]]::new(1MB)
    while ($true) {
        $sb = [Text.StringBuilder]::new()
        do {
            $r = $ws.ReceiveAsync([ArraySegment[byte]]::new($buffer), [Threading.CancellationToken]::None).Result
            [void]$sb.Append([Text.Encoding]::UTF8.GetString($buffer, 0, $r.Count))
        } while (-not $r.EndOfMessage)
        $reply = $sb.ToString() | ConvertFrom-Json
        if ($reply.id -eq $script:id) { return $reply }
    }
}
if ($Js) {
    $r = Send-Cdp 'Runtime.evaluate' @{ expression = $Js; returnByValue = $true; awaitPromise = $true }
    $r.result.result.value
}
if ($Shot) {
    $r = Send-Cdp 'Page.captureScreenshot' @{ format = 'png' }
    [IO.File]::WriteAllBytes($Shot, [Convert]::FromBase64String($r.result.data))
    "saved $Shot"
}
$ws.Dispose()
