# Insights rules

**Insights** (in the header, or Ctrl+K → Insights) checks the cluster, or the current namespace, against a set of
rules. It reports what's broken now, what's risky, and what's insecure, with **why it matters**, **what to do**,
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

They're YAML too (`src/KubeKeel.Core/Insights/Rules`). A few that look across objects (is there a
PodDisruptionBudget for this Deployment? a NetworkPolicy in this namespace?) or use metrics run in code, but their
title, severity, why and fix are still in the YAML.

To stop checking one, press **Turn off this rule** under it (turn it back on at the bottom of the page).

## Your own rules

Put `.yaml` files in **`~/.kubekeel/insights`** and press *Reload rules*. A file holds one rule, or several under
`rules:`. A rule with a built-in's `id` replaces it, and `- id: <built-in> / disabled: true` turns one off for
everyone who uses your files.

```yaml
rules:
  - id: team-label
    title: No team label
    category: reliability          # health, resources, reliability or security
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
