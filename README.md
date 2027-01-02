[![KubeKeel Build](https://github.com/putridparrot/KubeKeel/actions/workflows/dotnet-desktop.yml/badge.svg?branch=main)](https://github.com/putridparrot/KubeKeel/actions/workflows/dotnet-desktop.yml)

**This project is currently maintained by a single developer. Issues and feature requests are welcome, but pull requests are not currently being accepted**

# KubeKeel

A fast desktop cockpit for Kubernetes, for Windows, macOS and Linux. It watches every resource live, puts what's
broken up front, explains why, and fixes it in a click, or shows you the kubectl that would. It uses your kubeconfig
and your permissions, and installs nothing in the cluster.

**[Website](https://www.kubekeel.com)** · **[User guide](https://www.kubekeel.com/guide.html)** · **[Download](https://github.com/putridparrot/KubeKeel/releases/latest)**

![The Overview page](website/img/screens/overview.webp)

## What it does

- **Every resource, live**: discovers what the cluster serves (CRDs included) and keeps each list current with watches;
  kubectl-like columns, CPU and memory with metrics-server, problems flagged, the kubectl behind every view and action.
- **Insights**: 36 rules for health, resources, reliability, security and efficiency (crash loops, OOM kills, missing
  limits, root containers, unpinned images, wide-open RBAC, no NetworkPolicy, requests far above use with Prometheus,
  CPU throttling, unused volume claims...), each with why it matters and the values behind it.
- **One-click fixes, with undo**: memory limits, requests, replicas, `runAsNonRoot`, PodDisruptionBudgets and more;
  previewed, dry-run on the server, applied, and undoable.
- **Why did my Helm release fail?**: Helm's error in plain words, the pod behind it with its last log lines, failed
  hooks, events, and a rollback.
- **Runtime diagnostics**: dumps, traces, counters and stack dumps from running .NET, Java and Python apps, no
  restart; more runtimes as YAML recipes.
- **Logs** that follow every pod matching a name: merged, levels, stack traces folded, JSON as filterable fields.
- **Shells, debug containers, node shells and port-forwards** (forwards survive pod restarts).
- **Helm**: releases, history, values, manifests, diffs, health of what they created; roll back, uninstall.
- **Apply YAML** with server-side apply and dry runs, from templates that ask for their values.
- **Ctrl+K**: search every object by name, or run commands (`>`), like VS Code.
- **Safe on production**: protect a context and KubeKeel changes nothing there until you allow it for a while; every
  change it makes is in a change log, with what it was before and undo.
- **Yours to extend**: Insights rules, templates and diagnostics recipes are YAML files in `~/.kubekeel`.

The [user guide](website/guide.html) covers every page. Formats for your own files:
[Insights rules](docs/insights-rules.md), [YAML templates](docs/yaml-templates.md),
[diagnostics recipes](docs/diagnostics-recipes.md).

# Operating systems

KubeKeel is a Blazor desktop app hosted in [Photino](https://www.tryphotino.io/), so it runs on **Windows, macOS and Linux** using the operating system's own web view.

- **Windows** – uses WebView2, which ships with Windows 10/11. Install it from the
  [Microsoft Store](https://apps.microsoft.com/detail/9PP44RHMVFRQ), which keeps it up to date, or with winget:
  `winget install --id 9PP44RHMVFRQ --source msstore`. Without the Store, unzip the `win-x64.zip` from the
  [latest release](https://github.com/putridparrot/KubeKeel/releases/latest) and run the app.
- **macOS** – uses WKWebView, nothing extra to install.
- **Linux** – uses WebKitGTK; needs glibc 2.38 or later (Ubuntu 24.04+, Debian 13+, Fedora 39+). On Debian/Ubuntu the
  `.deb` installs everything it needs (see [Installing on Debian / Ubuntu](#installing-on-debian--ubuntu)). Elsewhere, install WebKitGTK 4.1
  and libnotify, then run the app from the `.tar.gz`.

## Installing on Debian / Ubuntu

Debian 13+ and Ubuntu 24.04+ (and derivatives such as Linux Mint 22 and Pop!_OS 24.04). The `.deb` from the
[latest release](https://github.com/putridparrot/KubeKeel/releases/latest) installs with apt, which brings in WebKitGTK
and everything else it needs:

```
# download the latest release's .deb
curl -s https://api.github.com/repos/putridparrot/KubeKeel/releases/latest \
  | grep -o 'https://[^"]*_amd64\.deb' | head -1 | xargs curl -LO

# install it (apt-get works the same: sudo apt-get install ./kubekeel_*_amd64.deb)
sudo apt install ./kubekeel_*_amd64.deb
```

The `./` matters: it tells apt to install the file rather than look for a package called `kubekeel` in its sources.
Then start **KubeKeel** from the app menu, or run `kubekeel`. It's installed in `/opt/kubekeel`.

- **Update**: download the newer `.deb` the same way and install it the same way; apt replaces the old version.
- **Remove**: `sudo apt remove kubekeel` (your settings in `~/.kubekeel` are left; delete the folder to remove them too).

KubeKeel isn't in an apt repository yet, so `apt upgrade` doesn't update it: install each new release's `.deb`.

Cloud clusters that sign in through a credential plugin (`kubelogin` for AKS, `aws eks get-token`, `gke-gcloud-auth-plugin`)
work as they do with kubectl; when a sign-in fails, the app says what the plugin said and what to do.

# Building and running

Requires the .NET 10 SDK (or later).

```
dotnet run --project src/KubeKeel.Desktop
```

To produce a self-contained build for a platform, use one of `win-x64`, `linux-x64`, `osx-arm64` or `osx-x64`:

```
dotnet publish src/KubeKeel.Desktop -c Release -r linux-x64 --self-contained
```

Tests: `dotnet test KubeKeel.slnx` (Core and UI components; no cluster needed). Live tests against a cluster, the
smoke test and the website screenshots are described in [docs/testing.md](docs/testing.md).

## Packages and releases

The GitHub Actions workflow (`.github/workflows/dotnet-desktop.yml`) builds and tests on Windows and Linux, and
packages the app for each platform (macOS for releases and on demand):

| Platform | Package | Notes |
|---|---|---|
| Windows | `KubeKeel-<version>-win-x64.zip` | unzip and run `KubeKeel.exe` |
| Debian / Ubuntu | `kubekeel_<version>_amd64.deb` | Debian 13+ / Ubuntu 24.04+; `sudo apt install ./kubekeel_<version>_amd64.deb` installs WebKitGTK and the rest; then `kubekeel` or the app menu |
| Other Linux | `KubeKeel-<version>-linux-x64.tar.gz` | glibc 2.38+; needs WebKitGTK 4.1 and libnotify (e.g. Fedora: `sudo dnf install webkit2gtk4.1 libnotify`) |
| macOS | `KubeKeel-<version>-osx-arm64.zip`, `-osx-x64.zip` | Apple Silicon and Intel; unzip and move `KubeKeel.app` to Applications. Releases after 1.2.0 are signed and notarized (see [docs/macos-signing.md](docs/macos-signing.md)); for 1.2.0 and earlier, the first time: open it, then System Settings → Privacy & Security → **Open Anyway** |

Every run uploads the packages as workflow artifacts (kept 14 days). To make a release, push a version tag:

```
git tag v0.2.0
git push origin v0.2.0
```

The packages are then versioned `0.2.0` and attached to a new GitHub Release (a tag with a suffix, such as
`v0.2.0-beta.1`, makes a pre-release). The same tag redeploys the website (`.github/workflows/website.yml`) and builds
the Microsoft Store package: see [MS-STORE.md](MS-STORE.md) for submitting it and trying a release.

## Projects

- `src/KubeKeel.Core` – Kubernetes access and the logic (no UI): resources, Insights, diagnostics, Helm, logs
- `src/KubeKeel.UI` – Razor components, pages and static assets (FluentUI)
- `src/KubeKeel.Desktop` – the Photino desktop host
- `tests/KubeKeel.Core.Tests`, `tests/KubeKeel.UI.Tests` (bUnit)
- `website/` – the static website and user guide; `tools/` – packaging, screenshots, smoke test

# How it works

## Resource views

There are no hand-written pages per resource type. KubeKeel discovers what each cluster serves
(`/api` and `/apis`, including CRDs) and shows every listable type in one generic, live view:

- The list is kept up to date with Kubernetes watches (list, then watch; re-list when the watch expires),
  so changes appear without refreshing. Types that can't be watched (e.g. metrics) are polled.
- Built-in kinds get kubectl-like columns (`src/KubeKeel.Core/Resources/ResourceColumns.cs`);
  custom resources use the `additionalPrinterColumns` from their CRD; anything else shows Name/Age.
- The navigation is grouped into Workloads, Network, Config, Storage, Access Control, Cluster, and one
  section per custom resource API group (`ResourceCatalog.cs`).

To give a built-in kind better columns, add an entry to `ResourceColumns` and a test in
`tests/KubeKeel.Core.Tests`.

## Changes to clusters

Every write (patch, create, delete) goes through one place, `GuardedKubeApi`: refused for a protected context unless
changes are allowed, and recorded in the change log (`~/.kubekeel/changes.jsonl`) with the object as it was before.
Secrets' contents are never written to it.

## Port forwarding and shells

- **Port forward** (drawer of a Pod, Service or workload): listens on `127.0.0.1` and tunnels each connection
  like `kubectl port-forward`. For a Service or workload a ready pod is picked again for every connection, so a
  forward survives pod restarts.
- **Shell** (Pod drawer tab): an interactive terminal (xterm.js, vendored in `src/KubeKeel.UI/wwwroot/lib/xterm`)
  running bash if the image has it, otherwise sh. Ctrl+Shift+C copies the selection.

The streaming logic is in `src/KubeKeel.Core/Streaming` behind `IPodStreams`, so it's tested without a cluster.

## Your data

Everything the app keeps is in `~/.kubekeel`: `settings.json`, `changes.jsonl`, `logs/` (its own log, a week),
and your `insights/`, `templates/` and `diagnostics/` files. Nothing is sent anywhere, except an optional check of
GitHub for a newer release.
