namespace KubePilot;

/// <summary>
/// The app's name and the identifiers derived from it, in one place, so a rename is a small change.
/// </summary>
/// <remarks>
/// Renaming the app: change <see cref="DisplayName"/> (and <see cref="DataFolderName"/> if the settings folder should
/// follow; existing users' settings then start from defaults). Then update the few places that can't read a C#
/// constant:
/// <list type="bullet">
///   <item>src/KubePilot.Desktop/wwwroot/index.html: the page title, the splash text (shown before .NET starts) and
///         the style bundle's name (AssemblyName.styles.css)</item>
///   <item>src/KubePilot.Desktop/KubePilot.Desktop.csproj: AssemblyName (the executable) and ApplicationTitle</item>
///   <item>.github/workflows/dotnet-desktop.yml: package names, the macOS bundle name and CFBundleIdentifier</item>
///   <item>README.md, and the logo's aria-label in src/KubePilot.UI/wwwroot/img/kubepilot.svg</item>
///   <item>website/ (site.js: SITE.name; index.html: data-default-name and the default text; CNAME and the og:image
///         URL: the domain)</item>
///   <item>tools/screenshots (the demo namespace), then retake the website's screenshots</item>
/// </list>
/// Code namespaces and project names (KubePilot.*, from the app's first name) don't need to change.
/// </remarks>
public static class AppIdentity
{
    /// <summary>The product name, as shown to users (window title, header, status bar...).</summary>
    public const string DisplayName = "KubeKeel";

    /// <summary>
    /// The server-side-apply field manager recorded in the cluster for everything the app changes. Deliberately not
    /// derived from <see cref="DisplayName"/>: the cluster remembers it in each object's managedFields, so changing it
    /// after the app has been used splits ownership of those fields between the old and new names (and applies
    /// under the new name then conflict with fields the old name still owns). Change it only before real use.
    /// (Changed from "kubepilot" with the rename, before the first release.)
    /// </summary>
    public const string FieldManager = "kubekeel";

    /// <summary>
    /// The GitHub repository (owner/name): releases, the update check, links. Still the app's first name: change it
    /// when the repository is renamed (GitHub redirects the old name meanwhile, API included).
    /// </summary>
    public const string Repository = "putridparrot/KubePilot";

    public const string RepositoryUrl = $"https://github.com/{Repository}";

    /// <summary>The running app's version ("0.2.0"; a CI build's "0.1.0-ci.57" keeps its suffix), without the commit hash.</summary>
    public static string Version
    {
        get
        {
            var assembly = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(AppIdentity).Assembly;
            var version = System.Reflection.CustomAttributeExtensions
                              .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion
                          ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var plus = version.IndexOf('+');
            return plus < 0 ? version : version[..plus];
        }
    }

    /// <summary>The folder (in the user's home) for settings and window state.</summary>
    public const string DataFolderName = ".kubekeel";

    /// <summary>The folder under the app's previous name, moved to <see cref="DataFolderName"/> on first run.</summary>
    public const string PreviousDataFolderName = ".kubepilot";

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>~/.kubekeel</summary>
    public static string DataFolder => Path.Combine(Home, DataFolderName);

    /// <summary>A file in <see cref="DataFolder"/>, e.g. settings.json.</summary>
    public static string DataFile(string fileName) => Path.Combine(DataFolder, fileName);

    /// <summary>
    /// Run at startup, before anything reads settings: moves the folder from the app's previous name (settings,
    /// window position) to the current one, once. Does nothing if there's no old folder or the new one exists already.
    /// </summary>
    public static void MoveDataFolderFromPreviousName()
    {
        try
        {
            var previous = Path.Combine(Home, PreviousDataFolderName);
            if (Directory.Exists(previous) && !Directory.Exists(DataFolder))
            {
                Directory.Move(previous, DataFolder);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // in use or not allowed: start from defaults rather than fail to start
        }
    }

    /// <summary>"~/.kubekeel/settings.json", for telling users where something is kept.</summary>
    public static string DisplayPath(string fileName) => $"~/{DataFolderName}/{fileName}";
}
