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

## Live tests

Skipped unless an environment variable points them at a cluster:

| Variable | Test | Changes anything? |
|---|---|---|
| `KUBEKEEL_LIVE_CONTEXT=<context>` | signs in (credential plugins included: kubelogin, aws eks get-token...) and reads; on failure, prints the message the app would show | no |
| `KUBEKEEL_LIVE_INSIGHTS=<context>` | scans with the built-in Insights rules and prints the findings | no |
| `KUBEKEEL_LIVE_DOTNET=<context>/<namespace>/<pod>` | the .NET diagnostics recipe against a running app in a container called `app` | adds a debug container (can't be removed): use a throwaway pod |
| `KUBEKEEL_LIVE_PYTHON=...`, `KUBEKEEL_LIVE_JAVA=...` | the same for Python and Java | as above |

For example, to check a cloud cluster signs in:

```powershell
$env:KUBEKEEL_LIVE_CONTEXT = "my-aks"
dotnet test tests/KubeKeel.Core.Tests --filter CloudSignIn --logger "console;verbosity=detailed"
```
