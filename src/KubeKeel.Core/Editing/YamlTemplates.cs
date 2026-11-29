using System.Text;
using System.Text.RegularExpressions;

namespace KubeKeel.Editing;

/// <param name="Id">The file's name without its extension and order prefix, e.g. "poddisruptionbudget".</param>
/// <param name="Yaml">The manifest, without the header lines (title, description, param), placeholders and all.</param>
public sealed record YamlTemplate(string Id, string Title, string Description, string Yaml)
{
    /// <summary>Where it came from: "built-in", or the file's path.</summary>
    public string Source { get; init; } = "built-in";

    /// <summary>Help for placeholders, from <c># param name: help</c> header lines.</summary>
    public IReadOnlyDictionary<string, string> Help { get; init; } = new Dictionary<string, string>();

    /// <summary>The values to ask for, in the order they first appear.</summary>
    public IReadOnlyList<TemplateParameter> Parameters => TemplatePlaceholders.Find(Yaml, Help);
}

/// <param name="Default">From the first <c>{{name:default}}</c>; null when no occurrence gives one.</param>
public sealed record TemplateParameter(string Name, string? Default, string? Help);

/// <summary>
/// <c>{{name}}</c> and <c>{{name:default}}</c> in a template, filled in from a form before it's inserted (or applied).
/// Plain text substitution, before the YAML is parsed. A name starts with a letter or _, so Helm's <c>{{ .Values.x }}</c>
/// isn't mistaken for one.
/// </summary>
public static partial class TemplatePlaceholders
{
    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_-]*)\s*(?::(.*?))?\s*\}\}")]
    private static partial Regex Placeholder();

    public static IReadOnlyList<TemplateParameter> Find(string text, IReadOnlyDictionary<string, string>? help = null)
    {
        var found = new List<TemplateParameter>();
        foreach (Match match in Placeholder().Matches(text))
        {
            var name = match.Groups[1].Value;
            var value = match.Groups[2].Success ? match.Groups[2].Value.Trim() : null;
            var index = found.FindIndex(p => p.Name == name);
            if (index < 0)
            {
                found.Add(new TemplateParameter(name, value, help?.GetValueOrDefault(name)));
            }
            else if (found[index].Default is null && value is not null)
            {
                found[index] = found[index] with { Default = value };
            }
        }

        return found;
    }

    /// <summary>Each placeholder replaced by its value, else its default; one with neither is left as it is.</summary>
    public static string Fill(string text, IReadOnlyDictionary<string, string> values)
    {
        var defaults = Find(text).ToDictionary(p => p.Name, p => p.Default);
        return Placeholder().Replace(text, m =>
        {
            var name = m.Groups[1].Value;
            return values.TryGetValue(name, out var value) && value.Length > 0 ? value
                : defaults[name] is { } fallback ? fallback
                : m.Value;
        });
    }

    public static bool HasAny(string text) => Placeholder().IsMatch(text);
}

/// <summary>
/// Starter manifests for Apply YAML: files in Editing/Templates, embedded in the assembly, and the user's own
/// (~/.kubekeel/templates/*.yaml, the same format; one with a built-in's id replaces it). Each starts with
/// <c># title:</c> and <c># description:</c> lines, and optionally <c># param name: help</c> for its placeholders; a
/// number prefix orders them (01-deployment.yaml). Files rather than something generated from the API's OpenAPI schema:
/// the schema lists every field, but not sensible starting values (probes, requests, a PDB's minAvailable).
/// </summary>
public static class YamlTemplates
{
    private const string Prefix = "KubeKeel.Templates.";

    public sealed record LoadResult(IReadOnlyList<YamlTemplate> Templates, IReadOnlyList<string> Errors);

    private static readonly Lazy<IReadOnlyList<YamlTemplate>> BuiltIn = new(LoadBuiltIn);

    /// <summary>The built-in templates.</summary>
    public static IReadOnlyList<YamlTemplate> All => BuiltIn.Value;

    /// <summary>The built-in templates, then the user's (a user template with a built-in's id takes its place).</summary>
    public static LoadResult Load(string? userFolder)
    {
        var templates = All.ToList();
        var errors = new List<string>();

        if (userFolder is not null && Directory.Exists(userFolder))
        {
            foreach (var file in Directory.EnumerateFiles(userFolder, "*.yaml").Concat(Directory.EnumerateFiles(userFolder, "*.yml")).Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var template = Parse(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file)) with { Source = file };
                    Validate(template);

                    var index = templates.FindIndex(t => t.Id.Equals(template.Id, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0)
                    {
                        templates[index] = template;
                    }
                    else
                    {
                        templates.Add(template);
                    }
                }
                catch (Exception e) when (e is YamlParseException or IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{Path.GetFileName(file)}: {e.Message}");
                }
            }
        }

        return new LoadResult(templates, errors);
    }

    private static IReadOnlyList<YamlTemplate> LoadBuiltIn()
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

    /// <summary>The file a template with this title is saved as (its id from the title).</summary>
    public static string FileFor(string userFolder, string title) => Path.Combine(userFolder, Slug(title) + ".yaml");

    /// <summary>Saves YAML (placeholders and all) as a template in the user's folder, replacing one of the same name.</summary>
    /// <returns>The file written.</returns>
    public static string Save(string userFolder, string title, string description, string yaml)
    {
        Directory.CreateDirectory(userFolder);
        var path = FileFor(userFolder, title);

        var text = new StringBuilder()
            .Append("# title: ").Append(OneLine(title)).Append('\n')
            .Append("# description: ").Append(OneLine(description)).Append('\n')
            .Append(yaml.ReplaceLineEndings("\n").Trim('\n')).Append('\n')
            .ToString();

        File.WriteAllText(path, text);
        return path;
    }

    public static YamlTemplate Parse(string fileName, string text)
    {
        var id = fileName.Contains('-') && char.IsAsciiDigit(fileName[0]) ? fileName[(fileName.IndexOf('-') + 1)..] : fileName;
        string? title = null, description = null;
        var help = new Dictionary<string, string>();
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
            else if (line.StartsWith("# param ", StringComparison.Ordinal) && line.IndexOf(':') is > 8 and var colon)
            {
                help[line[8..colon].Trim()] = line[(colon + 1)..].Trim();
            }
            else
            {
                body.Add(line);
            }
        }

        return new YamlTemplate(id, title ?? id, description ?? string.Empty, string.Join("\n", body).Trim('\n') + "\n") { Help = help };
    }

    /// <summary>Throws if the template, filled with its defaults (or "x"), isn't YAML: a broken file is reported, not offered.</summary>
    private static void Validate(YamlTemplate template)
    {
        var sample = template.Parameters.ToDictionary(p => p.Name, p => p.Default ?? "x");
        _ = YamlJson.ParseDocuments(TemplatePlaceholders.Fill(template.Yaml, sample));
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();

    private static string Slug(string title)
    {
        var slug = Regex.Replace(title.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "template" : slug;
    }
}
