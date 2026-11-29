# YAML templates

**Apply YAML → Insert a template…** (or **Ctrl+K → New …**) starts a manifest from a template. KubeKeel has 15 built
in (Deployment, Service, Ingress, StatefulSet, CronJob, NetworkPolicy and more), and you can add your own.

## Placeholders

A template can ask for values: write `{{name}}`, or `{{name:default}}` for one with a starting value. Picking the
template shows a field for each, then inserts the YAML with them filled in.

```yaml
# title: API with a log shipper
# description: Our API, with the Fluent Bit sidecar every service needs
# param name: The app's name (also its label)
# param image: The API image, with a version tag
apiVersion: apps/v1
kind: Deployment
metadata:
  name: {{name:my-api}}
spec:
  replicas: {{replicas:2}}
  selector:
    matchLabels:
      app: {{name}}
  template:
    metadata:
      labels:
        app: {{name}}
    spec:
      containers:
        - name: api
          image: {{image}}
        - name: logs
          image: fluent/fluent-bit:3.2
```

- A name is used everywhere it appears; the default can be given on any one of them (`{{name:my-api}}` above).
- `# param <name>: <help>` lines (optional) show help under a field.
- A placeholder is plain text substitution, before the YAML is read: quote it where YAML needs quotes
  (`schedule: "{{schedule:0 * * * *}}"`).
- Names start with a letter or `_`, so Helm's `{{ .Values.x }}` and Prometheus's `{{ $labels.x }}` aren't mistaken
  for placeholders.

**Apply** and **Dry run** also ask for any placeholders still in the editor (say, a template you pasted). If the braces
belong in the YAML (a Go template in a ConfigMap, say), choose *Apply as it is*.

## Your own templates

Save what's in the editor with **Save as template…**, or put `.yaml` files in **`~/.kubekeel/templates`**:

- the first lines are `# title:` and `# description:` (as above); the file's name is its id
- a template with a built-in's id (e.g. `deployment.yaml`) takes its place, so your team's version is the one offered;
  delete the file to get the built-in back
- a file that isn't valid YAML (with its defaults filled in) is reported at the top of Apply YAML, not offered

The built-in templates are in `src/KubeKeel.Core/Editing/Templates`, in the same format.
