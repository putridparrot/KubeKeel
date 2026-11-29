using System.Runtime.InteropServices;
using System.Text;

namespace KubeKeel.Desktop;

/// <summary>Whether this process runs from an MSIX package (the Microsoft Store install) rather than an unzipped folder.</summary>
internal static class StorePackage
{
    private const int NoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE

    public static bool IsPackaged()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return false;
        }

        uint length = 0;
        return GetCurrentPackageFullName(ref length, null) != NoPackage;
    }

#pragma warning disable SYSLIB1054 // a plain DllImport: LibraryImport would need the whole project compiled /unsafe
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, StringBuilder? packageFullName);
#pragma warning restore SYSLIB1054
}
