<img src="assets/ajour.svg" alt="" width="96">

# AJour

Application Windows 11 x64 qui met à jour les pilotes (via Windows Update, et chez NVIDIA pour les cartes GeForce) et les logiciels (via winget), avec point de restauration. Deux programmes partagent le même cœur : une interface graphique et une ligne de commande.

## Télécharger

Tout est dans les [Releases](https://github.com/ShigenoTV/AJour/releases/latest) :

- `AJour-Setup.exe` installe AJour dans `Program Files`, avec un raccourci dans le menu Démarrer. C'est le choix conseillé. Il se désinstalle dans Paramètres > Applications.
- `AJour.exe` fonctionne sans installation.
- `AJour.Cli.exe` est la version en ligne de commande.

Ces fichiers ne sont pas signés : SmartScreen peut afficher un avertissement au premier lancement. `SHA256SUMS.txt` permet de vérifier le fichier.

Pour publier une nouvelle version, changez `<Version>` dans `Directory.Build.props` et envoyez le code sur `main`. GitHub compile, teste, puis crée le tag et la release.

## Arborescence

```
AJour/
├── README.md
├── Directory.Build.props       réglages communs, version de .NET
├── nuget.config                source des paquets : nuget.org
├── installeur/ajour.iss        installeur (Inno Setup 6)
├── src/
│   ├── app.manifest            requireAdministrator, commun aux deux programmes
│   ├── AJour.Core/             le cœur, sans aucun affichage
│   │   ├── DriverScanner.cs    module 1 : inventaire (WMI)
│   │   ├── UpdateChecker.cs    module 2 : recherche (Windows Update Agent)
│   │   ├── SafetyManager.cs    module 3 : élévation, point de restauration, journal
│   │   ├── DriverInstaller.cs  module 4 : téléchargement, SHA-256, installation
│   │   ├── NvidiaSource.cs     recherche et installation chez NVIDIA
│   │   ├── Authenticode.cs     contrôle de la signature d'un .exe
│   │   ├── PcInfo.cs           carte mère, processeur, chipset AMD
│   │   ├── IgnoreList.cs       logiciels ignorés
│   │   ├── HealthChecker.cs    état de santé du PC
│   │   ├── SelfUpdater.cs      mise à jour d'AJour lui-même
│   │   ├── UpdateService.cs    enchaîne les 4 modules avec les garde-fous
│   │   ├── Com.cs              client COM partagé par WMI et Windows Update
│   │   ├── DeviceCategories.cs catégories de périphériques
│   │   └── Models.cs           données et export JSON
│   ├── AJour.Software/         mise à jour des logiciels (API winget)
│   ├── AJour.App/              interface graphique (WPF)
│   └── AJour.Cli/              ligne de commande
└── tests/AJour.Tests/          tests de la logique pure (xUnit)
```

## Compiler

Le SDK .NET 9 ou 10 suffit : `winget install Microsoft.DotNet.SDK.10`. Depuis la racine du dépôt :

```powershell
# Interface graphique, un seul .exe autonome
dotnet publish src/AJour.App -c Release -r win-x64 -o publish

# Interface graphique légère (demande le .NET Desktop Runtime sur le PC)
dotnet publish src/AJour.App -c Release -r win-x64 -o publish-leger -p:Autonome=false

# Installeur, après la première commande (demande Inno Setup 6)
ISCC.exe /DVersion=0.6.0 installeur\ajour.iss

# Ligne de commande (environ 11 Mo, .NET inclus)
dotnet publish src/AJour.Cli -c Release -r win-x64 -o publish

# Tests (nécessitent le runtime de la version ciblée)
dotnet test tests/AJour.Tests --filter "Reel!=oui" -p:CibleNet=net10.0-windows
```

Ajoutez `-p:CibleNet=net10.0-windows` à n'importe quelle commande pour passer en .NET 10. C'est recommandé : le support de .NET 8 et 9 a pris fin le 10 novembre 2026. .NET 8 n'est pas pris en charge, car `Com.cs` utilise `ComVariant`, apparu avec .NET 9.

La ligne de commande est prévue pour Native AOT (`-p:PublishAot=true`), variante non testée. WPF ne prend en charge ni AOT ni le trimming.

## Interface graphique

1. **Analyser mon PC** affiche aussitôt tous les périphériques, classés par catégorie, puis interroge Windows Update et winget. Rien n'est modifié. Les mises à jour et les problèmes sont regroupés en tête, dans « À traiter ».
2. Cochez les mises à jour. Celles qui sont plus récentes ou qui comblent un pilote manquant sont cochées d'office.
3. **Installer les pilotes** demande confirmation, télécharge, crée un point de restauration, puis installe.
4. Dans l'onglet **Logiciels**, **Mettre à jour les logiciels** fait de même avec winget. Le point de restauration y est coché d'office, mais facultatif. **Ignorer...** écarte une version ou un logiciel entier ; **Afficher les ignorés** permet de revenir en arrière.

5. **État de santé** vérifie les disques, la mémoire, les plantages récents, la sécurité et Windows. **Températures** lit les sondes toutes les 2 secondes tant que l'onglet est ouvert.

Il n'y a pas de mode simulation ici : tout ce qui précède la confirmation est en lecture seule. Le point de restauration est obligatoire pour les pilotes.

## Ligne de commande

Ouvrez un terminal **administrateur**. Depuis un terminal normal, Windows demande l'élévation et ouvre une seconde fenêtre.

```powershell
.\AJour.Cli.exe scan --export drivers.json
.\AJour.Cli.exe check
.\AJour.Cli.exe health
.\AJour.Cli.exe install --all                  # simulation
.\AJour.Cli.exe install --id 1a2b3c4d --apply  # installation réelle
.\AJour.Cli.exe apps
.\AJour.Cli.exe apps-install --id Mozilla.Firefox --apply
.\AJour.Cli.exe install-package pilote.zip --sha256 <empreinte> --apply
```

`--help` donne toutes les options et les codes de sortie. Les journaux sont dans `C:\ProgramData\AJour\logs`.

## Réel ou simulé (ligne de commande)

| Fonction | Comportement |
|---|---|
| `scan`, `check`, `health`, `apps`, `--export` | Réel, en lecture seule |
| `install`, `install-package`, `apps-install` sans `--apply` | Simulation : rien n'est installé |
| `install --apply` | Réel : téléchargement, point de restauration, installation |
| `install-package --apply` | Réel : SHA-256, point de restauration, `pnputil` |
| `apps-install --apply` | Réel : point de restauration, puis mise à jour par winget |
| Redémarrage | Jamais automatique, seulement signalé |
| Retour arrière | Non inclus : utilisez le point de restauration ou le Gestionnaire de périphériques |

## Limites à connaître

- **SHA-256 et Windows Update** : l'API ne publie aucun SHA-256 de référence. L'agent Windows Update contrôle lui-même les fichiers ; le programme journalise leur SHA-256 comme trace. La comparaison à une empreinte attendue n'existe que pour `install-package`.
- **Version proposée** : l'API ne donne que la date du pilote. La version affichée est lue dans le titre, et la comparaison se fait sur la date.
- **Point de restauration** : s'il ne peut pas être créé (Protection du système désactivée, par exemple), rien n'est installé, sauf avec `--no-restore-point`. Le programme lève un instant la limite Windows d'un point par 24 h, puis remet le réglage d'origine.
- **Pilotes interactifs** : ceux qui peuvent demander une saisie sont ignorés et signalés.
- **NVIDIA** : AJour interroge le service JSON de la page de téléchargement de nvidia.com, sans rien envoyer sur votre PC. NVIDIA ne le documente pas : s'il change, AJour le signale. Seules les GeForce de bureau couvertes par le pilote actuel sont prises en charge, pas les portables. Le fichier (environ 1 Go) doit porter la signature de NVIDIA, puis la fenêtre d'installation de NVIDIA s'ouvre.
- **AMD** : aucun service officiel ne donne la dernière version des pilotes de chipset. AJour affiche la version installée et ouvre la page d'AMD qui correspond à la carte mère.
- **État de santé** : tout est en lecture seule, avec les informations que Windows donne lui-même. Un point que Windows ne renseigne pas est marqué « non vérifié », jamais « bon ». Les plantages et erreurs portent sur 30 jours.
- **Températures** : lues avec [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (licence MPL-2.0). Le processeur et la carte mère demandent le pilote noyau [PawnIO](https://pawnio.eu), installé par winget seulement si vous cliquez sur **Activer...**. Certains anti-triches peuvent le refuser ; il se désinstalle dans Paramètres > Applications.
- **Mise à jour d'AJour** : au lancement, AJour demande à GitHub le numéro de la dernière release. Le bouton en haut télécharge `AJour.exe`, compare son SHA-256 à celui publié par GitHub, remplace l'ancien fichier et redémarre. `AJour.Cli.exe` se met à jour à la main.
- **Logiciels** : seul le catalogue « winget » est interrogé, pas le Microsoft Store. winget refuse un installateur dont le SHA-256 diffère du catalogue. Certains éditeurs refusent l'installation en administrateur ; AJour le signale.
- **Fichier annexe** : à la première recherche de logiciels, AJour pose un petit fichier masqué (`Microsoft.Management.Deployment.winmd`) à côté de lui. Windows l'exige pour joindre winget depuis un programme administrateur.
- **Signature** : aucune option ne la contourne. Windows refuse les pilotes non signés.
