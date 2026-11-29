<#
.SYNOPSIS
    Smoke test: starts the built app, opens each main page against the current context, and fails if any page shows
    Blazor's error bar or an error message where content should be. Screenshots of every page go in -Out.
.EXAMPLE
    dotnet build src/KubeKeel.Desktop -c Release; ./tools/smoke/smoke.ps1
.NOTES
    Windows (WebView2's DevTools port drives the app). Read-only: it only opens pages. Uses the context the app
    opens with (the last one used), so pick a test cluster in the app first.
#>
param(
    [string]$Configuration = "Release",
    [string]$Out = (Join-Path ([IO.Path]::GetTempPath()) "kubekeel-smoke"),
    [int]$Port = 9222,
    [int]$PageSeconds = 6
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "../..")
$cdp = Join-Path $PSScriptRoot "cdp.ps1"
$exe = Get-ChildItem (Join-Path $root "src/KubeKeel.Desktop/bin/$Configuration") -Recurse -Filter KubeKeel.exe | Select-Object -First 1
if (-not $exe) { throw "Build it first: dotnet build src/KubeKeel.Desktop -c $Configuration" }
New-Item -ItemType Directory -Force $Out | Out-Null

$pages = [ordered]@{
    "clusters" = "/"; "overview" = "/overview"; "insights" = "/insights"; "events" = "/events"; "logs" = "/logs";
    "helm" = "/helm"; "port-forwards" = "/port-forwards"; "apply" = "/apply"; "changes" = "/changes"; "search" = "/search";
    "pods" = "/r/core/v1/pods"; "deployments" = "/r/apps/v1/deployments"; "nodes" = "/r/core/v1/nodes"; "api-resources" = "/api-resources"
}

$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$Port"
$app = Start-Process $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru
$failures = @()
try {
    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        Start-Sleep -Milliseconds 500
        try { Invoke-RestMethod "http://127.0.0.1:$Port/json" -TimeoutSec 1 | Out-Null; $ready = $true } catch { }
    }
    if (-not $ready) { throw "The app's DevTools port didn't open" }
    Start-Sleep 5 # Blazor starting

    foreach ($name in $pages.Keys) {
        & $cdp -Port $Port -Js "Blazor.navigateTo('$($pages[$name])'); 'ok'" | Out-Null
        Start-Sleep $PageSeconds
        # Blazor's unhandled-error bar, or an error message bar on the page
        $problem = & $cdp -Port $Port -Js @"
(() => {
  const bar = document.getElementById('blazor-error-ui');
  if (bar && getComputedStyle(bar).display !== 'none') return 'Blazor error: ' + bar.innerText.trim();
  const errors = [...document.querySelectorAll('fluent-message-bar[intent=error]')].map(e => e.innerText.trim()).filter(t => t);
  return errors.length ? 'Error shown: ' + errors.join(' | ') : '';
})()
"@
        & $cdp -Port $Port -Shot (Join-Path $Out "$name.png") | Out-Null
        if ($problem) { $failures += "${name}: $problem"; Write-Host "FAIL $name  $problem" -ForegroundColor Red }
        else { Write-Host "ok   $name" -ForegroundColor Green }
    }
}
finally {
    $app | Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-Item Env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS -ErrorAction SilentlyContinue
}

Write-Host "Screenshots: $Out"
if ($failures.Count -gt 0) { Write-Host "$($failures.Count) page(s) failed"; exit 1 }
