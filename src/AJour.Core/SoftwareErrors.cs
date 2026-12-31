namespace AJour;

/// <summary>Traduit les échecs de winget en consignes utiles.</summary>
public static class SoftwareErrors
{
    public static string Describe(string status, int hr, uint installerCode) => (unchecked((uint)hr) switch
    {
        0x8A150011 => "l'installateur ne correspond pas à l'empreinte SHA-256 du catalogue, il a été refusé",
        0x8A15002B => "aucune mise à jour applicable à cette installation",
        0x8A150056 => "l'éditeur refuse l'installation en administrateur, mettez ce logiciel à jour depuis lui-même",
        0x8A150101 or 0x8A150103 or 0x8A150111 => "le logiciel est ouvert, fermez-le puis réessayez",
        0x8A150102 => "une autre installation est en cours, réessayez plus tard",
        0x8A150105 => "espace disque insuffisant",
        0x8A150107 => "connexion Internet requise",
        0x8A15010A or 0x8A15010B => "redémarrez Windows, puis réessayez",
        0x8A15010C => "installation annulée",
        0x8A15010F => "bloqué par une stratégie de votre organisation",
        0x8A150113 => "logiciel incompatible avec ce PC",
        0x8A150114 => "l'éditeur ne permet pas la mise à jour, désinstallez puis réinstallez ce logiciel",
        _ => $"échec de winget ({status})",
    }) + (hr != 0 ? $" [0x{hr:X8}]" : "") + (installerCode != 0 ? $", code de l'installateur {installerCode}" : "");
}
