using k8s;
using YamlDotNet.RepresentationModel;

namespace KubeKeel.Clusters;

/// <summary>What a pasted or imported kubeconfig holds, before it's added.</summary>
/// <param name="Contexts">Its context names, in file order.</param>
/// <param name="Problems">Why it can't be added (empty when it can).</param>
/// <param name="Clashes">Context names already in use: each needs a new name before adding.</param>
public sealed record KubeConfigPreview(IReadOnlyList<string> Contexts, IReadOnlyList<string> Problems, IReadOnlyList<string> Clashes)
{
    public bool CanAdd => Problems.Count == 0 && Contexts.Count > 0;
}

/// <summary>
/// Adds, renames and removes clusters in KubeKeel's own kubeconfig folder. It never writes anywhere else: the user's
/// own kubeconfig (KUBECONFIG or ~/.kube/config) is read-only to the app, and every change here refuses a file outside
/// <see cref="Folder"/>.
/// <para>
/// Files are edited as YAML nodes, so fields the app doesn't know about (preferences, extensions, exec settings) are
/// kept. Every change to an existing file backs it up first (<see cref="BackupFolder"/>, the last
/// <see cref="MaxBackups"/> kept), and writes through a temporary file so a file is never left half-written.
/// </para>
/// </summary>
public sealed class KubeConfigEditor
{
    public const int MaxBackups = 20;

    public KubeConfigEditor(string folder, string backupFolder)
    {
        Folder = Path.GetFullPath(folder);
        BackupFolder = Path.GetFullPath(backupFolder);
    }

    public string Folder { get; }
    public string BackupFolder { get; }

    // ---------- reading ----------

    /// <summary>Checks a kubeconfig's text and lists its contexts, and which of them clash with <paramref name="existingContexts"/>.</summary>
    public static KubeConfigPreview Parse(string yaml, IEnumerable<string> existingContexts)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return new([], ["It's empty."], []);
        }

        YamlMappingNode root;
        try
        {
            root = Load(yaml);
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml));
            KubernetesClientConfiguration.LoadKubeConfig(stream); // the client's own reading of it must work too
        }
        catch (Exception e)
        {
            return new([], [$"It isn't a kubeconfig that can be read: {FirstLine(e.Message)}"], []);
        }

        var problems = new List<string>();
        var contexts = Entries(root, "contexts").ToList();
        if (contexts.Count == 0)
        {
            problems.Add("It has no contexts.");
        }

        var clusters = Names(root, "clusters");
        var users = Names(root, "users");
        var names = new List<string>();
        foreach (var (name, entry) in contexts)
        {
            names.Add(name);
            var details = entry.Children.TryGetValue("context", out var d) ? d as YamlMappingNode : null;
            if (Scalar(details, "cluster") is not { } cluster || !clusters.Contains(cluster))
            {
                problems.Add($"Context {name} refers to a cluster that isn't in it.");
            }

            if (Scalar(details, "user") is { } user && !users.Contains(user))
            {
                problems.Add($"Context {name} refers to a user that isn't in it.");
            }
        }

        var duplicates = names.GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        problems.AddRange(duplicates.Select(n => $"Context {n} appears more than once."));

        var existing = existingContexts.ToHashSet(StringComparer.Ordinal);
        return new(names, problems, names.Where(existing.Contains).Distinct().ToList());
    }

    // ---------- adding ----------

    /// <summary>
    /// Saves a kubeconfig as a new file in <see cref="Folder"/>. Contexts named in <paramref name="renames"/> get their
    /// new names; clusters and users whose names are already taken (<paramref name="existingClusters"/>,
    /// <paramref name="existingUsers"/>) are renamed too, as kubeconfig merging would otherwise use the other
    /// definition. Relative certificate and key paths are made absolute against <paramref name="sourceDirectory"/>
    /// (the imported file's folder). Returns the file written.
    /// </summary>
    public string Add(string yaml, IReadOnlyDictionary<string, string>? renames = null,
        IEnumerable<string>? existingClusters = null, IEnumerable<string>? existingUsers = null, string? sourceDirectory = null)
    {
        var root = Load(yaml);
        renames ??= new Dictionary<string, string>();

        foreach (var (name, entry) in Entries(root, "contexts"))
        {
            if (renames.TryGetValue(name, out var renamed) && !string.IsNullOrWhiteSpace(renamed))
            {
                entry.Children[new YamlScalarNode("name")] = new YamlScalarNode(renamed.Trim());
                if (Scalar(root, "current-context") == name)
                {
                    root.Children[new YamlScalarNode("current-context")] = new YamlScalarNode(renamed.Trim());
                }
            }
        }

        RenameClashing(root, "clusters", "cluster", existingClusters);
        RenameClashing(root, "users", "user", existingUsers);

        if (sourceDirectory is not null)
        {
            MakePathsAbsolute(root, sourceDirectory);
        }

        var first = Entries(root, "contexts").Select(e => e.Name).FirstOrDefault() ?? "cluster";
        Directory.CreateDirectory(Folder);
        var path = UniquePath(SafeFileName(first));
        Write(path, root);
        return path;
    }

    // ---------- changing ----------

    /// <summary>Renames a context in one of the folder's files. Returns the backup made first.</summary>
    public string Rename(string file, string context, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0)
        {
            throw new ArgumentException("The new name can't be empty.", nameof(newName));
        }

        file = EnsureInFolder(file);
        var root = Load(File.ReadAllText(file));
        var entry = Entries(root, "contexts").FirstOrDefault(e => e.Name == context).Node
            ?? throw new KeyNotFoundException($"{context} isn't in {Path.GetFileName(file)}.");

        entry.Children[new YamlScalarNode("name")] = new YamlScalarNode(newName);
        if (Scalar(root, "current-context") == context)
        {
            root.Children[new YamlScalarNode("current-context")] = new YamlScalarNode(newName);
        }

        var backup = Backup(file);
        Write(file, root);
        return backup;
    }

    /// <summary>
    /// Removes a context from one of the folder's files, with its cluster and user unless another context in the file
    /// uses them. A file left with no contexts is deleted. Returns the backup made first.
    /// </summary>
    public string Remove(string file, string context)
    {
        file = EnsureInFolder(file);
        var root = Load(File.ReadAllText(file));
        var contexts = Sequence(root, "contexts");
        var entry = Entries(root, "contexts").FirstOrDefault(e => e.Name == context).Node
            ?? throw new KeyNotFoundException($"{context} isn't in {Path.GetFileName(file)}.");

        var details = entry.Children.TryGetValue("context", out var d) ? d as YamlMappingNode : null;
        contexts!.Children.Remove(entry);

        var others = Entries(root, "contexts")
            .Select(e => e.Node.Children.TryGetValue("context", out var o) ? o as YamlMappingNode : null)
            .ToList();
        RemoveUnused(root, "clusters", Scalar(details, "cluster"), others.Select(o => Scalar(o, "cluster")));
        RemoveUnused(root, "users", Scalar(details, "user"), others.Select(o => Scalar(o, "user")));

        if (Scalar(root, "current-context") == context)
        {
            root.Children.Remove(new YamlScalarNode("current-context"));
        }

        var backup = Backup(file);
        if (contexts.Children.Count == 0)
        {
            File.Delete(file);
        }
        else
        {
            Write(file, root);
        }

        return backup;
    }

    /// <summary>Puts a backup back (undo), as <paramref name="file"/> in the folder.</summary>
    public void Restore(string backup, string file)
    {
        file = EnsureInFolder(file);
        var text = File.ReadAllText(backup);
        Directory.CreateDirectory(Folder);
        WriteText(file, text);
    }

    // ---------- helpers ----------

    private string EnsureInFolder(string file)
    {
        var full = Path.GetFullPath(file);
        if (!string.Equals(Path.GetDirectoryName(full), Folder, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"KubeKeel only changes its own kubeconfig files (in {Folder}), not {full}.");
        }

        return full;
    }

    private string Backup(string file)
    {
        Directory.CreateDirectory(BackupFolder);

        // Two changes in the same millisecond (quick edits, a fast machine) mustn't share a name: the second would
        // overwrite the first's backup, and its undo with it. So a sequence number, the first free one, keeps them
        // apart; zero-padded so the names still sort in the order they were made.
        var now = DateTime.UtcNow;
        var stem = $"{Path.GetFileNameWithoutExtension(file)}-{now:yyyyMMdd-HHmmssfff}";
        string backup;
        var sequence = 0;
        do
        {
            backup = Path.Combine(BackupFolder, $"{stem}-{sequence++:D3}.yaml");
        } while (File.Exists(backup));

        File.Copy(file, backup, overwrite: false);
        File.SetLastWriteTimeUtc(backup, now); // a copy keeps the source's time; the backup's age is what's kept or pruned by
        RestrictToUser(backup);

        foreach (var old in new DirectoryInfo(BackupFolder).GetFiles("*.yaml")
                     .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name).Skip(MaxBackups))
        {
            old.Delete();
        }

        return backup;
    }

    private static void Write(string path, YamlMappingNode root)
    {
        var writer = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(writer, assignAnchors: false);
        var text = writer.ToString();
        if (text.EndsWith("...\n", StringComparison.Ordinal) || text.EndsWith("...\r\n", StringComparison.Ordinal))
        {
            text = text[..text.LastIndexOf("...", StringComparison.Ordinal)];
        }

        WriteText(path, text);
    }

    // write beside it, then replace: a crash mid-write leaves the old file, not half a new one
    private static void WriteText(string path, string text)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        RestrictToUser(temp);
        File.Move(temp, path, overwrite: true);
    }

    // kubeconfigs hold credentials: only the user may read them (kubectl warns about anything looser)
    private static void RestrictToUser(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private string UniquePath(string name)
    {
        var path = Path.Combine(Folder, name + ".yaml");
        for (var n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(Folder, $"{name}-{n}.yaml");
        }

        return path;
    }

    /// <summary>A context name made safe as a file name (an EKS ARN has ':' and '/').</summary>
    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat([':', '/', '\\', '@']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray()).Trim('-', '.');
        return safe.Length == 0 ? "cluster" : safe.Length > 60 ? safe[..60] : safe;
    }

    private static YamlMappingNode Load(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents.FirstOrDefault()?.RootNode as YamlMappingNode
               ?? throw new FormatException("expected a kubeconfig (a YAML mapping with contexts, clusters and users)");
    }

    private static YamlSequenceNode? Sequence(YamlMappingNode root, string key) =>
        root.Children.TryGetValue(key, out var node) ? node as YamlSequenceNode : null;

    private static IEnumerable<(string Name, YamlMappingNode Node)> Entries(YamlMappingNode root, string key) =>
        (Sequence(root, key)?.Children ?? []).OfType<YamlMappingNode>()
            .Select(n => (Name: Scalar(n, "name"), Node: n))
            .Where(e => e.Name is not null)
            .Select(e => (e.Name!, e.Node))
            .ToList();

    private static HashSet<string> Names(YamlMappingNode root, string key) =>
        Entries(root, key).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);

    private static string? Scalar(YamlMappingNode? node, string key) =>
        node is not null && node.Children.TryGetValue(key, out var value) && value is YamlScalarNode { Value: { Length: > 0 } text }
            ? text
            : null;

    // a cluster or user whose name is taken elsewhere gets a free one, and the contexts follow it
    private static void RenameClashing(YamlMappingNode root, string key, string reference, IEnumerable<string>? existing)
    {
        if (existing is null)
        {
            return;
        }

        var taken = existing.ToHashSet(StringComparer.Ordinal);
        var own = Names(root, key);
        foreach (var (name, node) in Entries(root, key).Where(e => taken.Contains(e.Name)))
        {
            var renamed = name + "-kubekeel";
            for (var n = 2; taken.Contains(renamed) || own.Contains(renamed); n++)
            {
                renamed = $"{name}-kubekeel-{n}";
            }

            own.Add(renamed);
            node.Children[new YamlScalarNode("name")] = new YamlScalarNode(renamed);
            foreach (var (_, context) in Entries(root, "contexts"))
            {
                if (context.Children.TryGetValue("context", out var d) && d is YamlMappingNode details && Scalar(details, reference) == name)
                {
                    details.Children[new YamlScalarNode(reference)] = new YamlScalarNode(renamed);
                }
            }
        }
    }

    private static void RemoveUnused(YamlMappingNode root, string key, string? name, IEnumerable<string?> stillUsed)
    {
        if (name is null || stillUsed.Contains(name) || Sequence(root, key) is not { } sequence)
        {
            return;
        }

        foreach (var (_, node) in Entries(root, key).Where(e => e.Name == name))
        {
            sequence.Children.Remove(node);
        }
    }

    private static readonly (string Section, string Inner, string Key)[] PathKeys =
    [
        ("clusters", "cluster", "certificate-authority"),
        ("users", "user", "client-certificate"),
        ("users", "user", "client-key"),
        ("users", "user", "tokenFile"),
    ];

    // relative paths are relative to the kubeconfig they're in; the copy lives elsewhere, so pin them down
    private static void MakePathsAbsolute(YamlMappingNode root, string baseDirectory)
    {
        foreach (var (section, inner, key) in PathKeys)
        {
            foreach (var (_, entry) in Entries(root, section))
            {
                if (entry.Children.TryGetValue(inner, out var i) && i is YamlMappingNode details
                    && Scalar(details, key) is { } path && !Path.IsPathRooted(path))
                {
                    details.Children[new YamlScalarNode(key)] = new YamlScalarNode(Path.GetFullPath(Path.Combine(baseDirectory, path)));
                }
            }
        }
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();
}
