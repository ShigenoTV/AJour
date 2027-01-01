using System.Runtime.InteropServices;
using Microsoft.Management.Deployment;

namespace AJour;

/// <summary>
/// Crée les objets de l'API winget dans le processus de winget (« Programme d'installation
/// d'application », fourni avec Windows 11).
/// </summary>
internal static partial class WingetFactory
{
    private const uint LocalServer = 0x4;
    // winget est enregistré par utilisateur : sans cet indicateur, un programme élevé ne le voit pas.
    private const uint AllowLowerTrustRegistration = 0x4000000;

    private static readonly Guid IidInspectable = new("AF86E2E0-B12D-4C6A-9C5A-D7AA65101E90");

    public static PackageManager CreateManager()
    {
        EnsureMetadata();
        return Create("C53A4F16-787E-42A4-B304-29EFFB4BF597", PackageManager.FromAbi);
    }

    /// <summary>
    /// Pour dialoguer avec winget depuis un programme élevé, Windows a besoin de la description de ses
    /// interfaces (.winmd), et ne la cherche que dans le dossier du .exe. On y pose donc ce petit
    /// fichier, masqué, pour qu'AJour reste distribuable en un seul fichier.
    /// </summary>
    private static void EnsureMetadata()
    {
        string path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "Microsoft.Management.Deployment.winmd");
        using var resource = typeof(WingetFactory).Assembly.GetManifestResourceStream("winget.winmd")!;
        if (new FileInfo(path) is { Exists: true } existing && existing.Length == resource.Length) return;
        try
        {
            using (var file = File.Create(path)) resource.CopyTo(file);
            File.SetAttributes(path, FileAttributes.Hidden);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"impossible d'écrire à côté d'AJour ({ex.Message}). Placez AJour dans un dossier modifiable", ex);
        }
    }

    public static FindPackagesOptions CreateFindOptions() =>
        Create("572DED96-9C60-4526-8F92-EE7D91D38C1A", FindPackagesOptions.FromAbi);

    public static CreateCompositePackageCatalogOptions CreateCatalogOptions() =>
        Create("526534B8-7E46-47C8-8416-B1685C327D37", CreateCompositePackageCatalogOptions.FromAbi);

    public static PackageMatchFilter CreateFilter() =>
        Create("D02C9DAF-99DC-429C-B503-4E504E4AB000", PackageMatchFilter.FromAbi);

    public static InstallOptions CreateInstallOptions() =>
        Create("1095F097-EB96-453B-B4E6-1613637F3B14", InstallOptions.FromAbi);

    private static T Create<T>(string clsid, Func<nint, T> wrap)
    {
        int hr = CoCreateInstance(new Guid(clsid), 0, LocalServer | AllowLowerTrustRegistration, IidInspectable, out nint ptr);
        if (hr < 0)
            throw new InvalidOperationException(
                $"winget est introuvable ou trop ancien. Installez ou mettez à jour « Programme d'installation d'application » depuis le Microsoft Store (0x{hr:X8})");
        try { return wrap(ptr); }
        finally { Marshal.Release(ptr); }
    }

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}
