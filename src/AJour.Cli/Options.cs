namespace AJour;

/// <summary>Arguments de la ligne de commande. Toute option inconnue est une erreur.</summary>
internal sealed record Options
{
    public string Command { get; init; } = "scan";
    public string? ExportPath { get; init; }
    public string? PackagePath { get; init; }
    public string? Sha256 { get; init; }
    public string[] Ids { get; init; } = [];
    public bool All { get; init; }
    public bool Apply { get; init; }
    public bool Yes { get; init; }
    public bool AcceptEula { get; init; }
    public bool NoRestorePoint { get; init; }

    public const string Help = """
        AJour : mise à jour des pilotes (Windows Update, NVIDIA) et des logiciels (winget)

        Commandes
          scan                       Liste les périphériques et leurs pilotes (par défaut)
          check                      Cherche les mises à jour proposées par Windows Update et NVIDIA
          install                    Installe les mises à jour choisies (simulation sans --apply)
          install-package <fichier>  Installe un paquet .zip ou .cab (simulation sans --apply)
          health                     Vérifie l'état de santé du PC
          apps                       Cherche les mises à jour de logiciels
          apps-install               Met à jour les logiciels choisis (simulation sans --apply)

        Options
          --export <fichier.json>    Exporte le résultat en JSON (scan, check, health et apps)
          --id <id[,id...]>          Mises à jour à installer (pour un pilote, le début suffit)
          --all                      Toutes, sauf pilotes plus anciens et logiciels ignorés ou de version inconnue
          --sha256 <empreinte>       Empreinte attendue, obligatoire avec install-package
          --apply                    Installe réellement ; sans cette option, rien n'est modifié
          --yes                      Ne demande pas de confirmation
          --accept-eula              Accepte les contrats de licence des éléments choisis
          --no-restore-point         Installe sans point de restauration (déconseillé)
          --help                     Affiche cette aide

        Codes de sortie
          0 succès   1 erreur   2 arguments incorrects   3 droits administrateur manquants
          4 au moins un échec   5 point de restauration impossible   6 annulé
          3010 succès, redémarrage requis
        """;

    /// <exception cref="ArgumentException">Message destiné à l'utilisateur.</exception>
    public static Options Parse(string[] args)
    {
        var options = new Options();
        int i = 0;
        if (args.Length > 0 && !args[0].StartsWith('-'))
        {
            options = options with { Command = args[0].ToLowerInvariant() };
            i = 1;
        }

        string Value()
        {
            string name = args[i];
            if (++i >= args.Length || args[i].StartsWith("--")) throw new ArgumentException($"valeur manquante après {name}");
            return args[i];
        }

        for (; i < args.Length; i++)
        {
            options = args[i].ToLowerInvariant() switch
            {
                "--export" => options with { ExportPath = Value() },
                "--id" => options with { Ids = [.. options.Ids, .. Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] },
                "--sha256" => options with { Sha256 = Value() },
                "--all" => options with { All = true },
                "--apply" => options with { Apply = true },
                "--yes" => options with { Yes = true },
                "--accept-eula" => options with { AcceptEula = true },
                "--no-restore-point" => options with { NoRestorePoint = true },
                "--help" or "-h" or "/?" => options with { Command = "help" },
                _ when options is { Command: "install-package", PackagePath: null } && !args[i].StartsWith('-')
                    => options with { PackagePath = args[i] },
                _ => throw new ArgumentException($"argument inconnu : {args[i]}"),
            };
        }
        options.Validate();
        return options;
    }

    private void Validate()
    {
        if (Command is not ("scan" or "check" or "install" or "install-package" or "health" or "apps" or "apps-install" or "help"))
            throw new ArgumentException($"commande inconnue : {Command}");
        if (Command == "help") return;
        if (ExportPath is not null && Command is not ("scan" or "check" or "health" or "apps"))
            throw new ArgumentException("--export s'utilise avec scan, check, health ou apps");
        if ((All || Ids.Length > 0 || AcceptEula) && Command is not ("install" or "apps-install"))
            throw new ArgumentException("--all, --id et --accept-eula s'utilisent avec install ou apps-install");
        if (All && Ids.Length > 0) throw new ArgumentException("choisissez --all ou --id, pas les deux");
        if (Command is ("install" or "apps-install") && Apply && !All && Ids.Length == 0)
            throw new ArgumentException("précisez --all ou --id avec --apply");
        if ((Apply || Yes || NoRestorePoint) && Command is not ("install" or "install-package" or "apps-install"))
            throw new ArgumentException("--apply, --yes et --no-restore-point s'utilisent avec une commande d'installation");
        if (Sha256 is not null && Command != "install-package")
            throw new ArgumentException("--sha256 s'utilise avec install-package");
        if (Command == "install-package")
        {
            if (PackagePath is null) throw new ArgumentException("indiquez le paquet .zip ou .cab");
            if (Sha256 is null || Sha256.Length != 64 || !Sha256.All(char.IsAsciiHexDigit))
                throw new ArgumentException("--sha256 est obligatoire (64 caractères hexadécimaux)");
        }
    }

    /// <summary>Applique --all ou --id à la liste proposée. Sans l'un ni l'autre : tout (simulation seulement).</summary>
    /// <exception cref="ArgumentException">Identifiant introuvable ou ambigu.</exception>
    public List<UpdateInfo> Select(IReadOnlyList<UpdateInfo> updates)
    {
        if (Ids.Length == 0) return [.. updates.Where(u => u.Comparison != UpdateComparison.Older)];
        var selected = new List<UpdateInfo>();
        foreach (string id in Ids)
        {
            var matches = updates.Where(u => u.UpdateId.StartsWith(id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1)
                throw new ArgumentException(matches.Count == 0 ? $"aucune mise à jour ne correspond à {id}" : $"{id} correspond à plusieurs mises à jour");
            if (!selected.Contains(matches[0])) selected.Add(matches[0]);
        }
        return selected;
    }

    /// <summary>Même principe pour les logiciels, avec l'identifiant winget complet.</summary>
    /// <exception cref="ArgumentException">Identifiant introuvable.</exception>
    public List<SoftwareUpdate> Select(IReadOnlyList<SoftwareUpdate> updates) => Ids.Length == 0
        ? [.. updates.Where(u => u.InstalledVersion is not null)]
        : [.. Ids.Distinct(StringComparer.OrdinalIgnoreCase).Select(id =>
            updates.FirstOrDefault(u => u.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"aucune mise à jour ne correspond à {id}"))];
}
