THIS IS VERY MUCH UNDER DEVELOPMENT AND IS A BIT OF A MESS WHILST I TRY THINGS OUT.

_I'm developing this in a public repository so, until the notice above is removed one can assume this is still very much subject to lots of changes and I'm using this to learn more about Kubernetes, so some areas may need more attention to be of use._

[![KubePilot Build](https://github.com/putridparrot/KubePilot/actions/workflows/dotnet-desktop.yml/badge.svg?branch=main)](https://github.com/putridparrot/KubePilot/actions/workflows/dotnet-desktop.yml)

# KubePilot

A Blazor based Kubernetes UI along the lines of kubectl.

# Operating Systems

KubePilot is a Blazor desktop app hosted in [Photino](https://www.tryphotino.io/), so it runs on **Windows, macOS and Linux** using the operating system's own web view.

- **Windows** – uses WebView2, which ships with Windows 10/11.
- **macOS** – uses WKWebView, nothing extra to install.
- **Linux** – needs WebKitGTK, e.g. `sudo apt install libwebkit2gtk-4.1-0` on Debian/Ubuntu.

# Building and running

Requires the .NET 10 SDK (or later).

```
dotnet run --project src/KubePilot.Desktop
```

To produce a self-contained build for a platform, use one of `win-x64`, `linux-x64`, `osx-arm64` or `osx-x64`:

```
dotnet publish src/KubePilot.Desktop -c Release -r linux-x64 --self-contained
```

Projects:

- `src/KubePilot.Core` – Kubernetes access (no UI)
- `src/KubePilot.UI` – Razor components, pages and static assets (FluentUI)
- `src/KubePilot.Desktop` – the Photino desktop host

# Code Generation

As the moment, whilst I play with the AKS API's and KubernetesClient, the source code for the pages and NavBar are generated from the CodeGenerator project, so any changes to the general way things work should be changed in the YAML file and any relevent changes too the handlerbars template and/or actual code, should be changed in the YAML first, run the code generator and then copy the files to the relevent folder. 

It's done this way so it's easy to make changes across all generaic list pages and is not automatically overwriting the originals to allow the developer to copy across the bits they might wish to test.

Obviously the intention is to move generalised code into shared libraries, but for now this has been a successful way of making changes and testing.
