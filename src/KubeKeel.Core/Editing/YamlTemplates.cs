namespace KubeKeel.Editing;

/// <param name="Id">The file's name without its extension and order prefix, e.g. "poddisruptionbudget".</param>
/// <param name="Yaml">The manifest, without the title/description header lines.</param>
public sealed record YamlTemplate(string Id, string Title, string Description, string Yaml);

/// <summary>
/// Starter manifests for Apply YAML: files in Editing/Templates, embedded in the assembly. Each starts with
/// <c># title:</c> and <c># description:</c> lines; a number prefix orders them (01-deployment.yaml). Files rather
/// than something generated from the API's OpenAPI schema: the schema lists every field, but not sensible
/// starting values (probes, requests, a PDB's minAvailable).
/// </summary>
public static class YamlTemplates
{
    private const string Prefix = "KubeKeel.Templates.";

    private static readonly Lazy<IReadOnlyList<YamlTemplate>> Loaded = new(Load);

    public static IReadOnlyList<YamlTemplate> All => Loaded.Value;

    private static IReadOnlyList<YamlTemplate> Load()
    {
        var assembly = typeof(YamlTemplates).Assembly;
        return assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".yaml", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(name =>
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                using var reader = new StreamReader(stream);
                return Parse(name[Prefix.Length..^".yaml".Length], reader.ReadToEnd());
            })
            .ToList();
    }

    public static YamlTemplate Parse(string fileName, string text)
    {
        var id = fileName.Contains('-') && char.IsAsciiDigit(fileName[0]) ? fileName[(fileName.IndexOf('-') + 1)..] : fileName;
        string? title = null, description = null;
        var body = new List<string>();

        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (title is null && line.StartsWith("# title:", StringComparison.Ordinal))
            {
                title = line["# title:".Length..].Trim();
            }
            else if (description is null && line.StartsWith("# description:", StringComparison.Ordinal))
            {
                description = line["# description:".Length..].Trim();
            }
            else
            {
                body.Add(line);
            }
        }

        return new YamlTemplate(id, title ?? id, description ?? string.Empty, string.Join("\n", body).Trim('\n') + "\n");
    }
}
