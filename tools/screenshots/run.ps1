<#
.SYNOPSIS
    Retakes the website's screenshots (website/img/screens) from the real app against a demo namespace.

.DESCRIPTION
    1. Applies demo.yaml (namespace kubekeel-demo: a made-up shop with a few deliberate problems) and installs a small
       Helm release (two revisions, so history and rollback have something to show).
    2. Writes a kubeconfig holding only that cluster's context, set to the demo namespace, so nothing else of yours
       (other clusters, contexts or namespaces) can appear in the pictures.
    3. Runs KubeKeel.Screenshots: the app's UI hosted locally, captured with headless Edge or Chrome. Light theme
       (it stands out on the dark website), plus a dark-theme Overview for the site's Light/Dark switch.

    Give the demo a few minutes after the first apply: the crash-looping worker needs a few restarts and the events
    need a moment to appear. Remove it afterwards with -Cleanup (or: kubectl delete namespace kubekeel-demo).

.EXAMPLE
    ./tools/screenshots/run.ps1                       # docker-desktop
    ./tools/screenshots/run.ps1 -Context kind-demo -Only overview,pod
    ./tools/screenshots/run.ps1 -Cleanup
#>
param(
    [string] $Context = "docker-desktop",
    [string[]] $Only = @(),
    [switch] $SkipApply,
    [switch] $Cleanup
)

$ErrorActionPreference = "Stop"
$Only = @($Only | ForEach-Object { $_ -split "," } | Where-Object { $_ }) # "-Only a,b" arrives as one string with pwsh -File
$root = Resolve-Path "$PSScriptRoot/../.."
$namespace = "kubekeel-demo"

if ($Cleanup) {
    kubectl --context $Context delete namespace $namespace
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) "kubekeel-screenshots"
New-Item -ItemType Directory -Force $work | Out-Null

if (-not $SkipApply) {
    kubectl --context $Context apply -f "$PSScriptRoot/demo.yaml"
    if (Get-Command helm -ErrorAction SilentlyContinue) {
        $chart = Join-Path $work "status-page"
        if (-not (Test-Path $chart)) { helm create $chart | Out-Null }
        foreach ($i in 1..2) { # two revisions
            helm --kube-context $Context upgrade --install status-page $chart -n $namespace --set replicaCount=2 --set image.tag=1.27-alpine | Out-Null
        }

        # a release whose upgrade failed (an image that doesn't exist, so --wait times out): for Helm's "why it failed"
        $failing = Join-Path $work "orders-api"
        if (-not (Test-Path $failing)) { helm create $failing | Out-Null }
        $status = (helm --kube-context $Context status orders-api -n $namespace -o json 2>$null | ConvertFrom-Json)
        if ($status.info.status -ne "failed") {
            helm --kube-context $Context upgrade --install orders-api $failing -n $namespace --set image.tag=1.27-alpine --wait --timeout 120s | Out-Null
            Write-Host "Upgrading orders-api to a broken image (fails after 45s, on purpose)..."
            helm --kube-context $Context upgrade orders-api $failing -n $namespace --set image.tag=1.27-does-not-exist --wait --timeout 45s 2>&1 | Out-Null
        }
    } else {
        Write-Warning "helm isn't installed: the Helm screenshot will have no release to show."
    }
}

# just this context (credentials included: the file stays in your temp folder), on the demo namespace
$kubeconfig = Join-Path $work "kubeconfig.yaml"
kubectl config view --minify --flatten --context $Context | Set-Content -Encoding utf8 $kubeconfig
$env:KUBECONFIG = $kubeconfig
kubectl config set-context $Context --namespace $namespace | Out-Null
Remove-Item Env:KUBECONFIG

$out = Join-Path $root "website/img/screens"
$project = "$PSScriptRoot/KubeKeel.Screenshots"
$onlyArgs = if ($Only.Count) { @("--only", ($Only -join ",")) } else { @() }

dotnet run --project $project -c Release -- --kubeconfig $kubeconfig --out $out @onlyArgs
if ($LASTEXITCODE -ne 0) { throw "Some screenshots failed (see above)." }

if (-not $Only.Count -or $Only -contains "overview") {
    $dark = Join-Path $work "dark"
    dotnet run --project $project -c Release --no-build -- --kubeconfig $kubeconfig --out $dark --only overview --theme dark
    Move-Item -Force (Join-Path $dark "overview.webp") (Join-Path $out "overview-dark.webp")
}

Remove-Item $kubeconfig
Write-Host "Saved to $out"
