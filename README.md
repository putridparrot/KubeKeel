
[![KubeKeel Build](https://github.com/putridparrot/KubeKeel/actions/workflows/dotnet-desktop.yml/badge.svg?branch=main)](https://github.com/putridparrot/KubeKeel/actions/workflows/dotnet-desktop.yml)

# KubeKeel

A Blazor based Kubernetes UI along the lines of kubectl.

# Operating Systems

KubeKeel is a Blazor desktop app hosted in [Photino](https://www.tryphotino.io/), so it runs on **Windows, macOS and Linux** using the operating system's own web view.

- **Windows** – uses WebView2, which ships with Windows 10/11.
- **macOS** – uses WKWebView, nothing extra to install.
- **Linux** – uses WebKitGTK; needs glibc 2.38 or later (Ubuntu 24.04+, Debian 13+, Fedora 39+). On Debian/Ubuntu the
  `.deb` installs everything it needs: `sudo apt install ./kubekeel_<version>_amd64.deb`. Elsewhere, install WebKitGTK 4.1
  and libnotify, then run the app from the `.tar.gz`.

# Building and running

Requires the .NET 10 SDK (or later).

```
dotnet run --project src/KubeKeel.Desktop
```

To produce a self-contained build for a platform, use one of `win-x64`, `linux-x64`, `osx-arm64` or `osx-x64`:

```
dotnet publish src/KubeKeel.Desktop -c Release -r linux-x64 --self-contained
```

## Packages and releases

The GitHub Actions workflow (`.github/workflows/dotnet-desktop.yml`) builds and tests on Windows and Linux, and
packages the app for each platform (macOS for releases and on demand):

| Platform | Package | Notes |
|---|---|---|
| Windows | `KubeKeel-<version>-win-x64.zip` | unzip and run `KubeKeel.exe` |
| Debian / Ubuntu | `kubekeel_<version>_amd64.deb` | Debian 13+ / Ubuntu 24.04+; `sudo apt install ./kubekeel_<version>_amd64.deb` installs WebKitGTK and the rest; then `kubekeel` or the app menu |
| Other Linux | `KubeKeel-<version>-linux-x64.tar.gz` | glibc 2.38+; needs WebKitGTK 4.1 and libnotify (e.g. Fedora: `sudo dnf install webkit2gtk4.1 libnotify`) |
| macOS | `KubeKeel-<version>-osx-arm64.zip`, `-osx-x64.zip` | `KubeKeel.app`; not notarized yet, so the first time: open it, then System Settings → Privacy & Security → **Open Anyway** |

Every run uploads the packages as workflow artifacts (kept 14 days). To make a release, push a version tag:

```
git tag v0.2.0
git push origin v0.2.0
```

The packages are then versioned `0.2.0` and attached to a new GitHub Release (a tag with a suffix, such as
`v0.2.0-beta.1`, makes a pre-release).

Projects:

<!-- the projects keep the app's first name, KubeKeel -->
- `src/KubeKeel.Core` – Kubernetes access (no UI)
- `src/KubeKeel.UI` – Razor components, pages and static assets (FluentUI)
- `src/KubeKeel.Desktop` – the Photino desktop host

# Resource views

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

# Port forwarding and shells

- **Port forward** (drawer of a Pod, Service or workload): listens on `127.0.0.1` and tunnels each connection
  like `kubectl port-forward`. For a Service or workload a ready pod is picked again for every connection, so a
  forward survives pod restarts. Running forwards are listed in the drawer and under **Port Forwards** in the
  navigation, and last until stopped or the app exits.
- **Shell** (Pod drawer tab): an interactive terminal (xterm.js, vendored in `src/KubeKeel.UI/wwwroot/lib/xterm`)
  running bash if the image has it, otherwise sh. Ctrl+Shift+C copies the selection.

The streaming logic is in `src/KubeKeel.Core/Streaming` behind `IPodStreams`, so it's tested without a cluster.

# Other views

- **Namespace**: one picker in the navigation; every list, Search, Events and Helm follow it.
- **Metrics**: pods and nodes get CPU/Memory columns when the cluster runs metrics-server
  (pods: usage / requests; nodes: usage and % of allocatable).
- **Search**: finds objects by name across every type. Names are loaded once (metadata only) and matched
  locally; a term can name the kind, e.g. `deploy web`.
- **Events**: live cluster events, warnings only by default, linking to the object each one is about.
- **Helm Releases**: read straight from Helm's storage (no helm CLI needed): status, values, manifest, notes
  and history for each revision.
