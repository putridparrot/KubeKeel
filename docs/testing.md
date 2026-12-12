# Testing

| What | How | Needs |
|---|---|---|
| Core (logic, rules, recipes, patches, sign-in errors) | `dotnet test tests/KubeKeel.Core.Tests` | nothing (CI runs it) |
| UI components (bUnit: dialogs, fixes and undo, the protected-context lock, the change log) | `dotnet test tests/KubeKeel.UI.Tests` | nothing (CI runs it) |
| Smoke: every main page opens in the real app without an error | `dotnet build src/KubeKeel.Desktop -c Release; ./tools/smoke/smoke.ps1` | Windows, a cluster (the app's last context); read-only |

`dotnet test KubeKeel.slnx` runs both test projects.

The website's screenshots (`website/img/screens`) are the real app on a demo namespace: `./tools/screenshots/run.ps1`
applies `tools/screenshots/demo.yaml` (a made-up shop with deliberate problems, and a Helm release that fails on
purpose), then captures every page in `Shots.cs` with headless Edge or Chrome, using a kubeconfig holding only that
cluster's context. Remove the demo with `./tools/screenshots/run.ps1 -Cleanup`.

## Trying the efficiency rules

`tools/examples/efficiency-demo.yaml` sets up a namespace, `kubekeel-efficiency`, with a workload for each
Efficiency rule. It needs a cluster with Prometheus for the rules on requests against use:

```powershell
kubectl apply -f tools/examples/efficiency-demo.yaml
kubectl delete namespace kubekeel-efficiency    # when done: one of its pods busy-loops at a 50m CPU limit
```

The autoscaler finding shows at once and throttling within minutes. Over-requested CPU and memory need history: a day
by default, or an hour or two with *Settings → Insights → Efficiency thresholds → Judge a workload with at least* set
to 1 hour. Unused claims show after an hour, and the finished Job after a day. The file's comments say which workload
trips which rule.

## Live tests

Skipped unless an environment variable points them at a cluster:

| Variable | Test | Changes anything? |
|---|---|---|
| `KUBEKEEL_LIVE_CONTEXT=<context>` | signs in (credential plugins included: kubelogin, aws eks get-token...) and reads; on failure, prints the message the app would show | no |
| `KUBEKEEL_LIVE_INSIGHTS=<context>` | scans with the built-in Insights rules and prints the findings; with the cluster's Prometheus (found as the Metrics tabs find it), the use over time the efficiency rules read, and each efficiency finding's evidence | no |
| `KUBEKEEL_LIVE_DOTNET=<context>/<namespace>/<pod>` | the .NET diagnostics recipe against a running app in a container called `app` | adds a debug container (can't be removed): use a throwaway pod |
| `KUBEKEEL_LIVE_PYTHON=...`, `KUBEKEEL_LIVE_JAVA=...` | the same for Python and Java | as above |

For example, to check a cloud cluster signs in:

```powershell
$env:KUBEKEEL_LIVE_CONTEXT = "my-aks"
dotnet test tests/KubeKeel.Core.Tests --filter CloudSignIn --logger "console;verbosity=detailed"
```
