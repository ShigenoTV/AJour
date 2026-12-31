namespace AJour;

/// <summary>Regroupe les classes de périphériques Windows en catégories lisibles.</summary>
public static class DeviceCategories
{
    public const string ToHandle = "À traiter";
    public const string Unknown = "Autres périphériques";
    public const string System = "Composants système";
    public const string Software = "Composants logiciels";

    /// <summary>Ordre d'affichage : ce qui compte le plus pour l'utilisateur d'abord.</summary>
    private static readonly string[] Order =
    [
        ToHandle, "Cartes graphiques", "Réseau", "Bluetooth", "Audio", "Stockage", "Écrans",
        "Clavier, souris et saisie", "Caméras et scanners", "Imprimantes", "USB",
        "Processeur", "Sécurité", Unknown, System, Software,
    ];

    /// <param name="deviceClass">Nom de classe Windows (PNPClass), indépendant de la langue.</param>
    public static string Of(string? deviceClass) => deviceClass?.ToUpperInvariant() switch
    {
        "DISPLAY" => "Cartes graphiques",
        "NET" => "Réseau",
        "BLUETOOTH" => "Bluetooth",
        "MEDIA" or "AUDIOENDPOINT" => "Audio",
        "DISKDRIVE" or "HDC" or "SCSIADAPTER" or "CDROM" => "Stockage",
        "MONITOR" => "Écrans",
        "KEYBOARD" or "MOUSE" or "HIDCLASS" => "Clavier, souris et saisie",
        "CAMERA" or "IMAGE" => "Caméras et scanners",
        "PRINTER" => "Imprimantes",
        "USB" or "USBDEVICE" => "USB",
        "PROCESSOR" => "Processeur",
        "SECURITYDEVICES" or "BIOMETRIC" or "SMARTCARDREADER" => "Sécurité",
        "SYSTEM" or "COMPUTER" or "FIRMWARE" or "BATTERY" => System,
        "SOFTWAREDEVICE" or "SOFTWARECOMPONENT" or "PRINTQUEUE" or "VOLUME" or "VOLUMESNAPSHOT" => Software,
        _ => Unknown,
    };

    public static int Rank(string category) => Array.IndexOf(Order, category);

    /// <summary>Longues listes de composants Windows internes : repliées par défaut.</summary>
    public static bool IsCollapsed(string category) => category is System or Software;
}
