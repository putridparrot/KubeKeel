# Insights rules

**Insights** (in the header, or Ctrl+K → Insights) checks the cluster, or the current namespace, against a set of
rules. It reports what's broken now, what's risky, what's insecure, and what's paid for but not used, with **why it matters**, **what to do**,
and the **values each finding is based on**. The details panel shows the same insights for the object you've
selected, from the rules that can judge it on its own.

A scan only reads, once (press *Scan again* to refresh). It lists the kinds the rules need, never Secrets unless a
rule of yours asks for them. Findings in `kube-system` and other `*-system` namespaces are hidden unless you turn on
*System namespaces*, because add-ons there often need privileges by design.

## Built-in rules

| Category | Rules |
|---|---|
| Health | container keeps crashing; image can't be pulled; many restarts; pod stuck pending; replicas unavailable; Job failed; volume claim not bound; node not ready; node under pressure; killed for running out of memory |
| Resources | no memory limit; no CPU or memory request; close to its memory limit (needs metrics-server); quota nearly used up |
| Reliability | only one replica; no PodDisruptionBudget; no readiness probe |
| Security | privileged; may run as root; privilege escalation allowed; powerful capabilities; writable root filesystem; shares the node's namespaces; mounts a path from the node; image not pinned; secret in a plain environment variable; cluster admin granted; role allows everything; no NetworkPolicy |
| Efficiency | asks for far more CPU than it uses, or far more memory (both need Prometheus); held back by its CPU limit (needs Prometheus); volume claim nothing mounts; autoscaler can't measure use; finished Job kept |

They're YAML too (`src/KubeKeel.Core/Insights/Rules`). A few that look across objects (is there a
PodDisruptionBudget for this Deployment? a NetworkPolicy in this namespace?) or use metrics run in code, but their
title, severity, why and fix are still in the YAML.

To stop checking one, press **Turn off this rule** under it (turn it back on at the bottom of the page).

### Requests against use

A request is reserved on its node whether it's used or not, so requests far above use mean paying for more nodes
than the work needs. Requests can't be judged from one reading of metrics-server, so these rules use the cluster's
**Prometheus** (the one the Metrics tabs find, or the one set in *Settings → Prometheus, per cluster*). A scan asks
it a few questions for the whole cluster or namespace (not one per pod): each container's CPU and memory over the
last 7 days, and how often it was throttled over the last day. The footer of the page says where that came from, or
why the rules were skipped (no Prometheus, or no permission to proxy to it).

A Deployment, StatefulSet or DaemonSet is judged on every pod it ran in those 7 days (by their names, so a rollout
doesn't wipe its history), with a day of history at least, and reported once, on the workload:

- **Asks for far more CPU than it uses**: the request is at least twice the 95th percentile of its use plus a
  quarter, and lowering it would give back 100m or more per replica. The fix suggests that figure.
- **Asks for far more memory than it uses**: the same against the most it ever used plus a fifth (memory can't be
  taken back without killing the container), giving back 128Mi or more.
- **Held back by its CPU limit**: its pods running now were throttled in a quarter or more of the time they ran.
  The fix suggests a limit half as much again (or a quarter above its busiest, if more).

Each finding shows the request, the use, the history it's based on and the CPU or memory held back across its
replicas. If an autoscaler scales the workload on that resource's use, the finding says so: an autoscaler measures
use against the request, so a lower request means more replicas unless its target changes too. Workloads run by an
operator, which would put its requests back, aren't judged.

Some runtimes report use only for each pod as a whole, not per container (Docker Desktop's, for one). There a pod's
use stands for its container when it has just the one, and the finding's history says it was measured for the whole
pod; a pod of several containers can't be split between them, so it isn't judged. Jobs, CronJobs and pods without a
controller aren't judged either.

The figures above are the defaults. Change them in **Settings → Insights → Efficiency thresholds** (or *Reset to
defaults*); Insights applies them straight away, and asks Prometheus again only if the history or throttling window
changed. They're saved in `settings.json` under `Efficiency`:

| Setting | Default | |
|---|---|---|
| `HistoryDays` | 7 | how far back use is read (1–30) |
| `MinimumHistoryHours` | 24 | less history than this and a workload isn't judged |
| `CpuHeadroomPercent` | 25 | a suggested CPU request: the 95th percentile of use plus this |
| `MemoryHeadroomPercent` | 20 | a suggested memory request: the most used plus this |
| `MinimumReductionPercent` | 50 | reported only if the suggested request is at least this much lower |
| `MinimumCpuSavingMillicores` | 100 | ...and gives back at least this much CPU per replica |
| `MinimumMemorySavingMi` | 128 | ...and at least this much memory (MiB) per replica |
| `ThrottledPercent` | 25 | throttled in this share of the time it runs, or more |
| `ThrottleWindowHours` | 24 | how far back throttling is read (1–168) |
| `ThrottleLimitIncreasePercent` | 50 | a throttled container's suggested CPU limit: its limit plus this (or its busiest plus the CPU headroom, if more) |

### Why was it killed for memory?

A *Killed for running out of memory* finding has **Diagnose…** next to it, on Insights and in the details panel. It
reads the pod again, with its other replicas, its node, their events and its memory use now, and lists the likely
causes, each with what it's based on and what to do:

- **the node ran out**, not the container: no memory limit, or a node under memory pressure (and a request far below
  the limit, so the scheduler overfilled it);
- **a sidecar or init container** is what runs out, not the app; an injected one (a service mesh proxy) has its limit
  set by whatever injects it;
- **the runtime's heap is as big as the limit**: Java's `-Xmx` or `MaxRAMPercentage`, .NET's `DOTNET_GCHeapHardLimit`
  (hexadecimal), Node.js's `--max-old-space-size`, Go's `GOMEMLIMIT`; or, for Java with no heap setting, memory
  outside the heap;
- **it needs more than its limit, or leaks**: every replica is killed, or it's back near the limit soon after a
  restart;
- **only this replica**: something it alone was doing; or **a spike**, when it otherwise runs well under the limit.

Each cause is *likely* or *possible*, and when nothing points anywhere it says so rather than guess. Where a new limit
is the answer, *Raise the limit…* opens the usual fix (previewed and dry-run first) on the pod's Deployment or
StatefulSet; where a heap dump would tell, it links to the pod's Diagnostics tab. It only reads; settings that come
from a ConfigMap or Secret, a node you may not read, and a cluster without metrics-server are listed as not checked.

**With Prometheus** (the one the Metrics tab uses, found or set in Settings → Metrics), it also reads the container's
memory over time and its restarts, across the pods of its ReplicaSet (or StatefulSet), past ones included. It looks
back over about four of its usual runs between kills (from an hour to three days), shows the chart with the limit on
it, cuts the history into runs at each restart, and says what most of the kills looked like:

| What the runs show | Cause | What it offers |
|---|---|---|
| Rises, then settles close to the limit | Its limit is too low for its work | A new limit a quarter above what it was killed at |
| Climbs steadily from every start until it's killed | It leaks (with how fast, and how long twice the limit would last) | A heap dump; a bigger limit only buys time |
| Killed while well under the limit | Spikes: sudden needs, not its usual use | Where to look; a limit to cover them |
| Killed sooner after starting than Prometheus records | It runs out as it starts | A bigger limit, then see where it settles |

Those replace the guess made from its use right now. When the runs disagree, or none were recorded (it hasn't been
killed in that time, or its runs are too short), it says so and keeps the guess. Where the runtime reports only whole
pods' memory (Docker Desktop), it uses that and says so. Prometheus needs to be reachable through the API server
(permission to proxy to its Service); kube-state-metrics gives the restarts, and without it a drop to under half is
taken as one.

### Why does it keep crashing?

*Container keeps crashing* and *Container restarts a lot* findings have **Diagnose…** too. It reads the pod again,
the last lines its previous run logged (where it ended), its events, and its Deployment's ReplicaSets, and lists the
likely causes in the same way:

- **how it ended**: exit code 0 (its command finishes: a Deployment restarts it anyway; a task belongs in a Job),
  127 or *executable file not found* (its command isn't in the image), 126 (it can't be run), *exec format error* (an
  image built for another CPU), 139 (a segfault), 134 (it aborts itself), and 137 or 143 when nothing else explains
  them (stopped from outside);
- **its probes**: restarted for failing its liveness or startup probe, with why the check failed and what the probe
  allows. When it was killed about as soon as the probe allows, with nothing listening yet, it's *killed before it
  has started*: add a startupProbe or a longer initial delay;
- **what it logged last**: a host:port it can't connect to, a name that doesn't resolve, a setting that isn't set
  (and whether it's in the container's environment), a missing file, a read-only filesystem or permission refused
  (with its security context), a port already taken, its own heap running out, credentials or a certificate refused.
  The lines a cause came from are marked in the log it shows;
- **the latest rollout**: when it runs a revision rolled out lately, and especially when the previous revision still
  has ready pods, it says so, with what changed (image, environment, command), and offers *Roll back…* (the usual
  rollback, confirmed first).

Killed for memory, it hands over to the memory diagnosis (*Diagnose memory…*). It only reads; what it couldn't read
(events, logs, ReplicaSets) is listed as not checked.

### Why is it stuck Pending?

*Pod stuck pending* findings have **Diagnose…** as well. Not yet on a node, it reads the scheduler's reason for each
node ("0/3 nodes are available: 1 node(s) had untolerated taint …, 2 Insufficient memory") and checks each against
the cluster, the reason on most nodes first:

- **not enough CPU or memory**: what it asks for (its requests, or its largest init container's) against the most
  free on any node (what the node offers pods, less what its pods ask for), and whether any node is that big at all;
- **taints** it doesn't tolerate (noting the control plane's own), and **cordoned** nodes;
- a **node selector** no node matches, with the values the nodes do have;
- **anti-affinity** with more replicas than nodes, and **pod affinity** with nothing to be next to;
- a **volume** that can't be bound (the claim, its StorageClass and provisioner), or one in another zone;
- a **host port** taken everywhere, nodes at their **pod limit**, nodes **not ready**.

On a node but not starting, it says what it's waiting for: a volume it mounts that's missing (the ConfigMap or Secret
named), configuration it can't find, an image it can't pull, an init container still running (with its logs) or
crashing (*Diagnose …* opens the crash diagnosis for it), or a pod network that can't be set up. It only reads; nodes
or pods it may not list are noted, and the scheduler's message is then taken as it is.

## Your own rules

Put `.yaml` files in **`~/.kubekeel/insights`** and press *Reload rules*. A file holds one rule, or several under
`rules:`. A rule with a built-in's `id` replaces it, and `- id: <built-in> / disabled: true` turns one off for
everyone who uses your files.

The quickest start is a built-in rule. In **Settings → Insights**, press *View* next to one to see its YAML, then:

- **Make a copy**: the rule under a new id (`<id>-copy`) in a file of its own, to change as you like. The built-in
  is turned off when you save (untick that to keep both).
- **Override**: the rule with the same id, which replaces the built-in. Later versions of KubeKeel won't update
  yours; delete the file to go back to the built-in.

Either way it opens in an editor that checks the rule as you type; *Save* writes the file and reloads the rules.
*Test* runs the rule as it is in the editor, saved or not, over the current context and namespace: it lists just
the kinds the rule looks at, now, and shows what it would find and the values each finding is based on. It only
reads; nothing in the cluster is changed.
Your own rules show *Edit* there instead, which opens their file. A few built-ins check something in code
(`analyzer:`): a copy of one of those can change its wording, severity and fix, but not what it looks for.

```yaml
rules:
  - id: team-label
    title: No team label
    category: reliability          # health, resources, reliability, security or efficiency
    severity: warning              # info, warning or critical
    kinds: [ Deployment, StatefulSet ]
    when:
      - path: metadata.labels.team
        exists: false
    message: "{metadata.name} has no team label, so its alerts go nowhere"
    why: Alerts are routed by the team label.
    fix: Add metadata.labels.team (and the same on the pod template).

  - id: approved-registry
    title: Image from outside our registry
    category: security
    severity: critical
    target: podSpec                # every kind with a pod spec: Pods, Deployments, CronJobs...
    each: [ "containers[*]", "initContainers[*]" ]
    when:
      - path: image
        notMatches: '^registry\.example\.com/'
    message: "{name} pulls {image}"
    why: Only images we've scanned and signed may run.
    fix: Mirror the image into registry.example.com.
```

### What a rule says

| | |
|---|---|
| `kinds` | which kinds it checks (`Deployment`; `Deployment.apps` to pick a group). Needed unless `target: podSpec`. |
| `target: podSpec` | paths start from the pod spec: a Pod's `spec`, or a workload's pod template. A scan reports pods run by a controller (a Deployment's) on the controller, once. |
| `each` | a path to a list (or several): the condition is checked, and reported, per item. A finding names the item by its `name`. |
| `when` | the condition: a list (all must hold) of tests, or `all:` / `any:` / `not:` of others. |
| `show` | more paths whose values are shown with each finding. |
| `message` | one line per finding. `{path}` is filled in from the item, `{$.path}` from the target. |
| `why`, `fix` | shown under the rule (`fix` keeps its line breaks, for a YAML snippet). |

### Paths and tests

A path is from the current item (`each`), or the target: `securityContext.privileged`, `env[*].name`,
`status.conditions[?(@.type=='Ready')].status`. Start it with `$.` for the target (the pod spec) from inside
`each`, or `$object.` for the whole object (`$object.metadata.name`). Quote it in YAML when it has `[` in a list.

| Test | True when |
|---|---|
| `exists: true` / `false` | the path has a value / doesn't |
| `equals: x` / `notEquals: x` | a value is x / none is (so `notEquals` is true when it's not set) |
| `in: [a, b]` / `notIn: [a, b]` | a value is one of them / none is |
| `matches: regex` / `notMatches: regex` | a value matches (.NET regular expressions) / none does |
| `above`, `below`, `atLeast`, `atMost: n` | a value compares so; quantities work (`above: 1Gi`, `atMost: 500m`) |
| `containsAny: [a, b]` | a list (`capabilities.add`) has one of them |
| `olderThan: 5m` | a timestamp is longer ago than this (`30s`, `5m`, `2h`, `1d`) |

Every value a test looks at is shown with the finding, so it's clear why it was reported.

## One-click fixes

A rule can carry an `autofix:`, shown as **Fix…** beside each finding (and **Fix all** under a rule, for the same
change to every one). Nothing changes until you've seen the exact patch and pressed Apply; **Dry run** first asks the
server to check it (validation, admission webhooks, your permissions) without saving anything.

The built-in fixes are the ones safe to automate: set a memory limit or requests (you pick the values), lower an
over-sized request or raise a throttling CPU limit (suggested from its use, which you can change), run more
replicas, `runAsNonRoot`, `allowPrivilegeEscalation: false`, a read-only root filesystem, and (opened in Apply YAML
to review, since they're new objects) a PodDisruptionBudget or a NetworkPolicy. Changes that need judgement, such as
removing privileges or host access, stay as advice.

```yaml
id: no-cpu-limit-for-batch
title: Batch job without a CPU limit
category: resources
severity: info
target: podSpec
kinds: [ CronJob ]
each: "containers[*]"
when:
  - path: resources.limits.cpu
    exists: false
message: "{name} can take every core on its node"
why: Our batch jobs share nodes with the APIs.
autofix:
  title: Set a CPU limit
  ask:                                   # asked for first, as {{name}} in the patch
    - name: cpu
      label: CPU limit
      default: "{resources.requests.cpu|500m}"   # {path|fallback}: from the finding, else 500m
  patch: |                               # merged into the pod template (the object itself without target: podSpec)
    containers:
      - name: "{name}"
        resources:
          limits:
            cpu: "{{cpu}}"
  warning: The job runs slower if it needs more than this.
```

- **`patch:`** is merged into the object as a *strategic merge patch* for built-in kinds: lists such as `containers`
  merge by `name`, so naming one container leaves the others alone. Custom resources get a JSON merge patch. For a
  `target: podSpec` rule it's written relative to the pod spec, and lands in the workload's pod template (a running
  Pod's spec can't be changed, so bare Pods aren't offered the fix).
- **`create:`** is a new object instead (YAML, comments allowed), opened in Apply YAML to review and apply.
- `{path}` placeholders are filled in from the finding as in a message; `{{name}}` from `ask:`. Write YAML flow
  maps with a space after the brace (`{ app: web }`) so they aren't taken for a placeholder.
- **`warning:`** is shown above the preview: say what could break.
