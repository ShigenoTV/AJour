using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace AJour;

/// <summary>Contrôle de la signature numérique d'un programme, par Windows lui-même.</summary>
internal static unsafe partial class Authenticode
{
    /// <summary>Lève une exception si le fichier n'est pas intact et signé par <paramref name="organization"/>.</summary>
    public static void Require(string path, string organization)
    {
        int code = Verify(path);
        if (code != 0) throw new InvalidOperationException($"signature numérique refusée par Windows (0x{code:X8})");
        if (Signer(path) is var signer && signer != organization)
            throw new InvalidOperationException($"fichier signé par « {signer} » au lieu de « {organization} »");
    }

    private static string? Signer(string path)
    {
#pragma warning disable SYSLIB0057 // Seule méthode de .NET qui lise le signataire d'un .exe
        using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        return certificate.SubjectName.EnumerateRelativeDistinguishedNames()
            .FirstOrDefault(n => !n.HasMultipleElements && n.GetSingleElementType().Value == "2.5.4.10") // Organisation
            ?.GetSingleElementValue();
    }

    private static int Verify(string path)
    {
        fixed (char* name = path)
        {
            var file = new FileInfo { Size = (uint)sizeof(FileInfo), Path = name };
            var data = new TrustData
            {
                Size = (uint)sizeof(TrustData),
                UiChoice = 2,         // WTD_UI_NONE
                RevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN
                UnionChoice = 1,      // WTD_CHOICE_FILE
                File = &file,
                StateAction = 1,      // WTD_STATEACTION_VERIFY
            };
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            int result = WinVerifyTrust(-1, &action, &data);
            data.StateAction = 2;     // WTD_STATEACTION_CLOSE : libère l'état alloué par Windows
            WinVerifyTrust(-1, &action, &data);
            return result;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo // WINTRUST_FILE_INFO
    {
        public uint Size;
        public char* Path;
        public nint Handle;
        public Guid* KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData // WINTRUST_DATA
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public FileInfo* File;
        public uint StateAction;
        public nint StateData;
        public char* UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(nint window, Guid* action, TrustData* data);
}
