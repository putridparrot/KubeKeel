# Diagnostics recipes

A pod's **Diagnostics** tab collects dumps, traces, profiles, counters and logs from a running app, with no restart
and no change to its Deployment. It adds a *debug container* (an [ephemeral container](https://kubernetes.io/docs/concepts/workloads/pods/ephemeral-containers/))
beside the app's container, sharing its processes, and runs the runtime's own tools there.

What to run comes from **recipes**: YAML files describing the debug container and what it can collect. Three are
built in, written in the same format (`src/KubeKeel.Core/Diagnostics/Recipes`):

- **.NET**: [dotnet-monitor](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-monitor) (Microsoft's image).
  Memory and GC heap dumps, CPU traces, live counters, logs at Information.
- **Python**: [py-spy](https://github.com/benfred/py-spy). Stack dumps (with locals), CPU profiles and flame graphs.
- **Java**: `jcmd` from an [Eclipse Temurin](https://adoptium.net/) JDK. Thread dumps, heap summaries, class
  histograms, heap dumps (.hprof) and 30-second Flight Recordings (.jfr).

To add another runtime, put a `.yaml` file in **`~/.kubekeel/diagnostics`** and press *Reload recipes* in the tab. A
recipe with a built-in's `id` replaces it (for example, to use your own registry's copy of an image).

## Things to know first

- **The debug container can't be removed.** That's Kubernetes: an ephemeral container stays (idle) until the pod is
  replaced. KubeKeel names it `kubekeel-<recipe>-<container>` and reuses it when you connect again.
- **It runs as the app's user** by default (`runAsUser: target`). Most runtimes only let the same user attach.
- **Images**: pin them (a version tag, or `@sha256:` digest), and prefer official ones. The debug container sees the
  app's processes, files and memory.
- **Capabilities** such as `SYS_PTRACE` (py-spy, gdb, perf) are refused in namespaces whose Pod Security level is
  `baseline` or `restricted`. .NET's and Java's tools don't need any.

## Format

The built-in Java recipe, annotated:

```yaml
id: java                       # unique; also part of the container's name
name: Java (jcmd)              # shown in the Runtime list
description: Thread dumps, heap dumps and JFR recordings from a running JVM.

hints:                         # when to mark it "suggested" for a container (any one is enough)
  images: [ "temurin", "openjdk", "java", "jre", "jdk" ]   # substrings of the container's image
  env: [ "JAVA_" ]                                          # prefixes of env var names in the pod spec
  commands: [ "java" ]                                      # substrings of its command/args

container:
  image: eclipse-temurin:21-jdk
  # command: [...]             # without command or args: a keep-alive shell, for exec actions
  # args: [...]                # args alone go to the image's own entrypoint (as .NET's dotnet-monitor)
  # env: { NAME: value }
  runAsUser: target            # the app container's runAsUser, else the pod's, else defaultUser; or a number
  # defaultUser: 1000          # when the spec doesn't say (the image's USER isn't in the spec)
  # capabilities: [ SYS_PTRACE ]

# setup: <shell command>       # run once after the container starts (e.g. install a tool)

# the app's process id as the debug container sees it ({pid}); without this, 1
pid: >-
  for d in /proc/[0-9]*; do [ "$(cat $d/comm 2>/dev/null)" = java ] && { echo ${d#/proc/}; exit 0; }; done; echo 1

check:                         # proves it can see the app (its error is shown if not)
  exec: jcmd {pid} VM.version

actions:
  - id: threads
    name: Thread dump
    description: Every thread's stack, with locks.
    exec: jcmd {pid} Thread.print
    output: text               # text: shown in the app (copy or save); file: saved to a file you pick

  - id: heap-info
    name: Heap summary
    exec: jcmd {pid} GC.heap_info

  - id: histogram
    name: Class histogram
    description: Instances and bytes per class.
    exec: jcmd {pid} GC.class_histogram

  - id: heapdump
    name: Heap dump
    description: The whole Java heap (.hprof), for Eclipse MAT or VisualVM.
    # the JVM writes it in its own /tmp; the debug container reads it through /proc
    exec: rm -f /proc/{pid}/root/tmp/kubekeel.hprof; jcmd {pid} GC.heap_dump /tmp/kubekeel.hprof && sleep 1
    file: /proc/{pid}/root/tmp/kubekeel.hprof
    output: file
    saveAs: "{pod}-{time}.hprof"
    warning: The JVM pauses while the heap is written, and the dump holds whatever is in memory.

  - id: jfr
    name: Flight recording (30s)
    description: CPU, allocation, locks and I/O for 30 seconds (.jfr), for JDK Mission Control.
    exec: rm -f /proc/{pid}/root/tmp/kubekeel.jfr; jcmd {pid} JFR.start duration=30s filename=/tmp/kubekeel.jfr && sleep 33
    file: /proc/{pid}/root/tmp/kubekeel.jfr
    output: file
    saveAs: "{pod}-{time}.jfr"
```

An action is **either** `http:` **or** `exec:`:

| | |
|---|---|
| `exec: <shell command>` | runs with `sh -c` in the debug container. Its output is the result, or with `file:`, that file (read once the command finishes). |
| `http: { port, path, accept }` | a GET on a port **in the pod**, through a tunnel from KubeKeel: the tool can listen on `127.0.0.1` only, so nothing else in the cluster can reach it. For tools with an HTTP API and no shell (dotnet-monitor). |
| `output: text \| file` | `text` is shown in the tab; `file` streams to a file you pick (big dumps aren't held in memory). |
| `format: raw \| json \| metrics \| logs` | how text is tidied: `json` indented (an object of values as sorted lines), `metrics` and `logs` read dotnet-monitor's formats. |
| `saveAs` | the suggested file name. |
| `warning` | shown, and confirmed, before the action runs. |

Placeholders in `exec`, `file`, `http.path` and `saveAs`: `{pid}`, `{pod}`, `{namespace}`, `{time}`.

## Another example: Node.js

Node's inspector can be turned on in a running process with `SIGUSR1`; a diagnostic report needs nothing extra:

```yaml
id: node
name: Node.js
description: A diagnostic report (stacks, heap statistics, resources) from a running Node.js process.
hints:
  images: [ "node" ]
  commands: [ "node", "npm" ]
container:
  image: node:22-slim
  runAsUser: target
pid: >-
  for d in /proc/[0-9]*; do [ "$(cat $d/comm 2>/dev/null)" = node ] && { echo ${d#/proc/}; exit 0; }; done; echo 1
check:
  exec: kill -0 {pid}
actions:
  - id: report
    name: Diagnostic report
    description: Written by the process itself (process.report), then read back.
    exec: kill -USR2 {pid} && sleep 2 && ls -t /proc/{pid}/cwd/report.*.json | head -1 | xargs cat
    output: text
    format: json
```

(For the report, the app must be started with `--report-on-signal`: set `NODE_OPTIONS=--report-on-signal` in its
Deployment. Recipes can only use what the runtime offers without a restart.)
