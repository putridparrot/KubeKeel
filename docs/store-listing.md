# Microsoft Store listing

Text for the KubeKeel submission in Partner Center, ready to paste. Keep it in step with the website when features
change. Limits are Partner Center's.

## Pricing and availability

| Field | Value |
|---|---|
| Price | Free |
| Markets | All |
| Visibility | **Private audience** for the first release (a known user group with our own Microsoft account): install it from the Store, check it starts and connects, then a new submission makes it public. |

## Properties

| Field | Value |
|---|---|
| Category | Developer tools |
| Privacy policy URL | `https://www.kubekeel.com/privacy.html` |
| Website | `https://www.kubekeel.com` |
| Support contact | `https://github.com/putridparrot/KubeKeel/issues` |
| Product declarations | none apply (no accessibility claims needed; not a game) |

## Store listing (English)

**Product name**: KubeKeel

**Short description** (shown on the listing's first screen):

> A fast desktop cockpit for Kubernetes: every resource live, problems, security risks and over-sized workloads explained and fixed in a click, crashes and Helm failures diagnosed, logs, shells and port-forwards.

**Description** (up to 10,000 characters):

> KubeKeel is a desktop app for working with Kubernetes clusters. It uses your existing kubeconfig and your own permissions, and installs nothing in the cluster: if kubectl works, KubeKeel does too.
>
> SEE EVERYTHING, LIVE
> Every resource your cluster serves, custom resources included, in lists that update as things change. Columns like kubectl's, CPU and memory from metrics-server, problems flagged in the row, and the kubectl command behind every view and action.
>
> FIND WHAT'S WRONG, AND FIX IT
> Insights checks your cluster against 36 rules for health, resources, reliability, security and efficiency: crash loops, containers killed for running out of memory, missing limits, containers that may run as root, unpinned images, wide-open RBAC, namespaces with no NetworkPolicy, and requests far above what is used. Each finding says why it matters, what to do, and the values behind it. Where a fix can be automated safely, it's one click: previewed, checked by the server with a dry run, applied, and undoable. When a container keeps crashing, is killed for running out of memory, or a pod is stuck pending, KubeKeel works out why, with the evidence. With Prometheus in the cluster, it compares what each workload asks for with what it used over the last week, and suggests the requests and limits to set.
>
> WHY DID MY HELM RELEASE FAIL?
> A failed or stuck release is explained in plain words, with the evidence: the pod that's crashing and its last log lines, a failed hook, the warning events, and a rollback to the last revision that worked.
>
> DEBUG RUNNING APPS
> Logs that follow every pod matching a name, merged and colour-coded, with levels, folded stack traces and JSON fields you can filter on. A terminal into any container, debug containers for images with no shell, a shell on a node, and port-forwards that survive pod restarts. Collect dumps, traces and counters from running .NET, Java and Python apps without restarting them.
>
> SAFE ON PRODUCTION
> Protect a context and KubeKeel changes nothing there until you allow it for a while. Every change it makes is kept in a change log, with what the object looked like before and how to undo it.
>
> AND MORE
> Search every object by name with Ctrl+K, or run commands from it. Apply YAML with server-side apply and dry runs, starting from templates that ask for their values. Light and dark themes. Write and test your own Insights rules in the app, and add templates and diagnostics recipes as YAML files.
>
> KubeKeel is open source (MIT). It collects nothing about you and talks only to your clusters.

**What's new in this version** (up to 1,500 characters; 1.2.0):

> • Efficiency insights: with Prometheus in the cluster, KubeKeel compares each workload's CPU and memory requests with what it used over the last week, spots CPU held back by its limit, and suggests new values to apply in one click. It also finds volume claims nothing mounts, autoscalers that can't measure use, and finished Jobs left behind. The thresholds are in Settings.
> • Find out why a container keeps crashing, why it was killed for running out of memory (with its memory history), and why a pod is stuck pending.
> • View, copy, edit and test Insights rules in the app. Each group of findings now names the workloads in it.
> • ResourceQuota and LimitRange details on screen: what's used against each limit, and the defaults pods get.
> • Clusters show sign-in failures, and the namespace picker fits its column.
> • The window comes back on screen if it was last on a monitor that's no longer there.
> • Security update: ASP.NET Core 10.0.16 (CVE-2026-136568).

(1.0.0 said "First release in the Microsoft Store.")

**Product features** (up to 20, 200 characters each):

1. Live views of every Kubernetes resource, custom resources included, with kubectl-like columns and metrics
2. Insights: 36 rules for health, resources, reliability, security and efficiency, each explained with the values behind it
3. One-click fixes with a preview, a server dry run and undo
4. Helm: history, values, manifests and diffs, and why a release failed, with a rollback
5. Logs that follow every matching pod, with levels, stack traces and JSON fields
6. Shells, debug containers, node shells and port-forwards that survive restarts
7. Runtime diagnostics for .NET, Java and Python apps, without a restart
8. Protected contexts and a change log with undo, for working safely on production
9. The kubectl command behind every view and action
10. Search everything and run commands with Ctrl+K
11. Works out why a container crashes, runs out of memory, or a pod is stuck pending
12. Right-sizing with Prometheus: requests and limits compared with a week of real use, and new values suggested

**Keywords** (up to 7): Kubernetes, kubectl, k8s, Helm, DevOps, cluster, containers

**Screenshots** (at least one; 1366×768 or larger): from `website/img/screens`. Partner Center takes PNG or JPG, so
convert the `.webp` files. In this order, with these captions (up to 200 characters each), so the problem-finding
comes first:

| # | Screenshot | Caption |
|---|---|---|
| 1 | overview | A namespace at a glance: pods needing attention, workloads not ready, capacity and the latest warnings |
| 2 | insights | Insights checks 36 rules, grouped by rule, and names the workloads each one found |
| 3 | insight-fix | One-click fixes: see the change first, dry-run it on the server, apply it, undo it |
| 4 | helm-why | Why a Helm release failed, with the evidence and a rollback to the last good revision |
| 5 | logs | Logs from every matching pod, merged, with levels, stack traces and JSON fields |
| 6 | diagnostics | Dumps, traces and counters from running .NET, Java and Python apps, without a restart |
| 7 | deployments | Every resource live, with kubectl-style columns and problems flagged in the row |
| 8 | changes | Every change KubeKeel makes is logged, with what it looked like before and how to undo it |

To convert them on Windows (no extra tools; Windows decodes WebP itself), into `dist/store-screenshots`, numbered in
that order:

```
powershell.exe -NoProfile -STA -Command {
  Add-Type -AssemblyName PresentationCore
  $names = 'overview','insights','insight-fix','helm-why','logs','diagnostics','deployments','changes'
  New-Item -ItemType Directory -Force dist/store-screenshots | Out-Null
  for ($i = 0; $i -lt $names.Count; $i++) {
    $in = [IO.File]::OpenRead((Resolve-Path "website/img/screens/$($names[$i]).webp"))
    $frame = [Windows.Media.Imaging.BitmapDecoder]::Create($in, 'PreservePixelFormat', 'OnLoad').Frames[0]; $in.Close()
    $png = New-Object Windows.Media.Imaging.PngBitmapEncoder; $png.Frames.Add($frame)
    $out = [IO.File]::Create("$PWD/dist/store-screenshots/{0:D2}-$($names[$i]).png" -f ($i + 1)); $png.Save($out); $out.Close()
  }
}
```

**Copyright**: © 2026 mtbsoftware. Open source under the MIT licence.

## Submission options

**Restricted capability (runFullTrust)** justification:

> KubeKeel is a desktop app for managing Kubernetes clusters. It reads the user's kubeconfig (~/.kube/config), keeps its settings in the user's home folder, and runs local tools the user's kubeconfig and workflow need: kubectl, helm, and the clusters' sign-in plugins (such as kubelogin for Azure Kubernetes Service). That needs full trust.

Partner Center may only offer the restricted-capability box (no separate notes field). Then put both in it, the
justification and the first notes paragraph below shortened; the 1.0.0 submission used:

> KubeKeel is a desktop app for managing Kubernetes clusters. It reads the user's kubeconfig (~/.kube/config), keeps its settings in the user's home folder, and runs local tools the user's clusters need: kubectl, helm, and cluster sign-in plugins (such as kubelogin for Azure Kubernetes Service). That needs full trust.
>
> To test it: it needs a Kubernetes cluster and kubeconfig, as kubectl does. Without one it opens on the Clusters page, which says no contexts were found. Enabling Kubernetes in Docker Desktop (Settings > Kubernetes) gives it a cluster to show. It sends data only to the user's own clusters.

**Notes for certification** (when there's a separate field for them):

> KubeKeel needs a Kubernetes cluster and a kubeconfig file (as kubectl uses) to show anything. Without one, it opens on the Clusters page, which says no kubeconfig contexts were found and where it looked. To try it with a cluster: enable Kubernetes in Docker Desktop (Settings → Kubernetes), or install kind or minikube; KubeKeel then lists the cluster and opens its Overview. It sends no data anywhere except to the user's own clusters, and (when not installed from the Store) GitHub, to check for a newer release.
