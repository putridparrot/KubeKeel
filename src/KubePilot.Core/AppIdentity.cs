namespace KubePilot;

/// <summary>
/// The app's name and the identifiers derived from it, in one place, so a rename is a small change.
/// </summary>
/// <remarks>
/// Renaming the app: change <see cref="DisplayName"/> (and <see cref="DataFolderName"/> if the settings folder should
/// follow; existing users' settings then start from defaults). Then update the few places that can't read a C#
/// constant:
/// <list type="bullet">
///   <item>src/KubePilot.Desktop/wwwroot/index.html: the page title and the splash text (shown before .NET starts)</item>
///   <item>src/KubePilot.Desktop/KubePilot.Desktop.csproj: AssemblyName (the executable) and ApplicationTitle</item>
///   <item>.github/workflows/dotnet-desktop.yml: package names, the macOS bundle name and CFBundleIdentifier</item>
///   <item>README.md, and the logo's aria-label in src/KubePilot.UI/wwwroot/img/kubepilot.svg</item>
///   <item>website/ (index.html: title, meta tags, brand, footer; CNAME: the domain)</item>
/// </list>
/// Code namespaces and project names (KubePilot.*) don't need to change.
/// </remarks>
public static class AppIdentity
{
    /// <summary>The product name, as shown to users (window title, header, status bar...).</summary>
    public const string DisplayName = "KubePilot";

    /// <summary>
    /// The server-side-apply field manager recorded in the cluster for everything the app changes. Deliberately not
    /// derived from <see cref="DisplayName"/>: the cluster remembers it in each object's managedFields, so changing it
    /// after the app has been used splits ownership of those fields between the old and new names (and applies
    /// under the new name then conflict with fields the old name still owns). Change it only before real use.
    /// </summary>
    public const string FieldManager = "kubepilot";

    /// <summary>The folder (in the user's home) for settings and window state.</summary>
    public const string DataFolderName = ".kubepilot";

    /// <summary>~/.kubepilot</summary>
    public static string DataFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DataFolderName);

    /// <summary>A file in <see cref="DataFolder"/>, e.g. settings.json.</summary>
    public static string DataFile(string fileName) => Path.Combine(DataFolder, fileName);

    /// <summary>"~/.kubepilot/settings.json", for telling users where something is kept.</summary>
    public static string DisplayPath(string fileName) => $"~/{DataFolderName}/{fileName}";
}
