# Backlog

Items marked *(check)* are done in code but haven't been looked at in the running app yet.

## Features

- [x] **Namespace filter**: one live namespace picker in the nav that every resource list follows
- [x] **Metrics (`kubectl top`)**: CPU/memory columns for pods (usage / requests) and nodes (% of allocatable)
      when the cluster runs metrics-server. Not yet seen against a real metrics-server.
- [x] **Search across all resources**: Search page; names of every type load once (metadata only), then
      matching is local. Terms can name a kind: `deploy web`
- [x] **Cluster events page**: live, warnings-only by default, text filter, links to the object
- [x] **Helm releases**: read-only list, with overview/notes, values, manifest and history per revision
- [x] **Helm actions**: rollback to a revision and uninstall, through the helm CLI
- [x] **Pod resources in the drawer** *(check)*: per-container CPU/memory used vs request and limit (Overview tab);
      requests/limits show even without metrics-server; ≥90% of a limit is highlighted
- [x] **Search shortcut** *(check)*: Ctrl+K (Cmd+K) from anywhere, except in the shell and YAML editor; plus a
      Search box in the header

## Branding and polish

- [x] **Logo**: an eight-spoke ship's wheel with a compass hub (`src/KubePilot.UI/wwwroot/img/kubepilot.svg`),
      in the header and as the favicon
- [x] **App icon files**: `appicon.ico`/`appicon.png` generated from `appicon.svg` (regenerate with `tools/icons`)
- [x] **Better loading experience**: splash with the logo; the progress bar fades in only after 300ms
- [x] **Nav group arrows on the left** *(check)*
- [x] **Nav search width** *(check)*: the menu was 400px + 2×10px margin in a 400px panel, so the panel scrolled
      sideways; it now fits and long names ellipsize
- [x] **"Apply YAML" link isn't bold** (nor Port Forwards; only Clusters is)
- [x] **Message bars overflow their container** *(check)*: FluentUI gives them width:100% plus padding;
      app.css now makes them border-box everywhere
- [x] **"Live · N" tooltip**: explains live updates and the object count (Polling and Reconnecting too)

## Header and settings

- [x] **App header** *(check)*: brand, active context · namespace, theme button (System → Light → Dark), settings
- [x] **kubectl/helm commands** *(check)*: a small button everywhere (hover shows the command, click copies); the
      setting to hide them was removed, as the button is unobtrusive
- [x] **Setting: drawer behaviour on switching resource type** *(check)*: closes (default), or stays on the last
      object, still live, until another row is picked or it's closed
- [ ] **Dark theme pass**: look over every page in dark mode for colours that don't adapt

## Status bar and navigation

- [x] **Status bar** *(check)*: cluster health (green/orange/red dot, server version, latency; /version every 30s,
      10s after a failure), the page's own status (Live · N pods, Events, Helm), recent action results (fade after
      8s), running port forwards (click for the page), metrics-server on/off, app version
- [x] **Namespace per cluster** *(check)*: each context remembers its last namespace, saved across restarts; the
      Clusters page shows it per row, and changes there or in the header apply both ways
- [x] **Packaging per OS** (CI): Windows zip, Linux tar.gz, macOS .app (arm64 + x64); GitHub Release on v* tags
- [ ] **macOS signing/notarisation** (needs an Apple developer account; until then right-click → Open)
- [ ] **Linux .deb / AppImage** that declares the WebKitGTK dependency; **Windows installer** (optional)

## Next: compared with Lens

- [x] **Cluster overview page** *(check)*: nodes ready, pod states, workloads not fully available, recent
      warnings, CPU/memory requests vs allocatable (and usage with metrics-server); everything links through
- [x] **Related objects in the drawer** *(check)*: a Deployment's pods (with status), a Service's endpoints/pods, a Node's
      pods, the pod a PVC is mounted in; each a link
- [x] **Problems stand out in lists** *(check)*: colour CrashLoopBackOff/Pending/high restarts, plus a "Problems only" filter
- [x] **Fuller pod details** *(check)*: env vars (linking their ConfigMaps/Secrets), volumes and mounts, probes, node
      selectors and tolerations
- [ ] **Secrets and ConfigMaps as data**: decoded Secret values with click-to-reveal; ConfigMap entries as fields
- [ ] **Multi-select and bulk actions** (delete/restart several)
- [ ] **Local terminal** already pointed at the current context, for your own kubectl/helm commands
- [ ] **Manage kubeconfig in the app**: import/paste a kubeconfig, rename or remove contexts
- [ ] **Permission-aware actions**: check what you're allowed to do and hide or disable the rest
- [ ] **Metrics over time**: charts per pod and node from Prometheus, where the cluster has it
- [ ] **Fuller Helm**: browse chart repos; install, upgrade, roll back, uninstall
- [ ] **Debugging**: node shell (privileged debug pod); ephemeral debug containers (`kubectl debug`)
- [ ] **Several clusters at once**, in tabs


## Feedback (QA)

- [x] **Progress indicator when a page is slow** *(check)*: a thin line along the header's bottom edge while the
      page loads (lists, Overview, Events, Helm, Search); it appears after 250ms so quick loads don't flash it
- [x] **Cancel a slow page when moving on** *(check)*: lists load in the background (the UI never waited on them);
      the steps before (finding the type, reading its columns) are now cancelled, and a superseded load can no
      longer replace the page you moved to (it could before: a slow Deployments could overwrite Pods)
- [x] **kubectl commands as a small button with the command as its tooltip** *(check)*: click copies; setting removed
- [x] **CronJob schedule in words** *(check)*: "Runs every Monday at 8:00 AM", the time zone, the next three runs,
      last scheduled/successful, suspended, concurrency
- [x] **Website: the name must be easy to change**: it's centralised in `AppIdentity` (see its rename checklist)
- [x] **See problems easily, incl. services and Helm** *(check)*: the Overview's "Other problems" lists Services
      with no ready pods (traffic to them fails), nodes under memory/disk/PID pressure, stuck or lost volume claims,
      and Helm releases that failed or are stuck pending; lists show ✗/⚠ with a "Problems only" filter
- [x] **More for Helm** *(check)*: a Resources tab (every object the release created, live, with its health, or
      "missing") and a Changes tab (side-by-side diff of values or manifest against the previous revision)
- [x] **Helm rollback/uninstall** *(check)*: via the helm CLI, from the release's panel, with a dry run and the exact command;
      if helm isn't installed, it says so and how to install it (tested against a real release)
- [x] **Namespace overwritten after restart** *(check)*: FluentCombobox changed its value by itself as its options loaded
      (an empty value, then its first option); both namespace boxes are now native selects, which only change when
      you pick something (two earlier patches that filtered its events didn't hold)
- [x] **A logs story: follow every pod named like "myapi", live** *(check)*: a Logs page (header) that follows all
      pods whose name contains the text (or a regex), merged and colour-coded, joining new pods as they start;
      it starts with "New lines only" (also a choice in the drawer's Logs tab)
- [x] **Details panel stops short of the status bar** *(check)*: the page is now a flex column, so the list and
      its panel fill to the status bar
- [x] **Status bar too thin** *(check)*: 28px (was 24)
- [x] **"No pods match its selector" needs more info** *(check)*: each such Service now gets a diagnosis (Overview
      "Why?", and in the Service's details panel): its selector, the workload that should make its pods and its state
      (scaled to 0 is shown as deliberate: ⚠, not ✗), and pods that nearly match with the exact label that differs
- [x] **One progress bar**: the line under the header was removed; pages show their own (added to Helm and Events)
- [x] **Slow to open/close details with many pods** *(check)*: the grid re-filtered and re-sorted every row on every
      render (it was given a new list each time); rows are now rebuilt only when data/filter/toggle change, and big
      busy lists (1,000+) rebuild at most once a second. The details panel shows its header and a progress bar at
      once, then its content
- [x] **Overview: problem text is the link** *(check)*: underlined, opens the explanation; explanations now include
      "How to fix" steps with the kubectl command (scale up, describe/logs, a selector patch for label typos — tested)
- [x] **False "wants 2 pods but has none running"** *(check)*: the Overview listed pods in every namespace, which
      namespace-only permissions refuse, so it saw no pods at all. It now uses the selected namespace's pods (like the
      Pods list), only checks Services once pods have loaded, and says when pods or capacity can't be listed
- [x] **Failures in a clear red** *(check)*: the app's own status colours (red/amber/green per theme) instead of
      FluentUI's pinkish --error; failed events (BackOff, Failed*, Unhealthy, OOM, Evicted...) are red, other
      warnings amber; problem rows get a red edge
- [x] **Helm details panel splitter** *(check)*: drag to resize, width remembered (like the resource lists)
- [x] **No "localhost/r/..." link-preview bubble on hover** *(check)*: the web view's status bubble; Photino doesn't expose WebView2's setting, so app links set their href aside while hovered and clicks navigate via Blazor (kubepilot.js)
- [x] **Setting: labels on the header buttons** *(check)*: on by default; off shows icons only (named on hover)
- [x] **Website** *(check)*: static site in `website/` (dark, techie: grid backdrop, terminal, an HTML mock of the
      Overview, features, install per OS); published to GitHub Pages by `.github/workflows/website.yml`, domain in
      `website/CNAME`. Needs: Pages source set to "GitHub Actions", and DNS for kubepilot.co.uk
- [ ] **Website screenshots**: real screenshots of the app (light and dark) to go with or replace the HTML mock
