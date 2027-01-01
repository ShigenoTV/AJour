; Installeur d'AJour, compilé avec Inno Setup 6 :
;   ISCC.exe /DVersion=0.6.0 /DSource=..\publish installeur\ajour.iss
#ifndef Version
  #error Indiquez la version avec /DVersion=x.y.z
#endif
#ifndef Source
  #define Source "..\publish"
#endif

[Setup]
; Ne jamais changer AppId : Windows s'en sert pour reconnaître une installation existante.
; SelfUpdater.cs l'utilise aussi, pour tenir à jour la version affichée dans les Paramètres.
AppId={{7A1F0B62-5C0E-4B7E-9D1B-2F6C5A9E41D3}
AppName=AJour
AppVersion={#Version}
AppVerName=AJour
AppPublisher=ShigenoTV
AppPublisherURL=https://github.com/ShigenoTV/AJour
AppSupportURL=https://github.com/ShigenoTV/AJour/issues
VersionInfoVersion={#Version}
DefaultDirName={autopf}\AJour
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
MinVersion=10.0.22000
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\assets\ajour.ico
UninstallDisplayIcon={app}\AJour.exe
WizardStyle=modern
OutputDir={#Source}
OutputBaseFilename=AJour-Setup
; AJour.exe est déjà compressé : lzma2 rapide suffit.
Compression=lzma2/fast

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "bureau"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; ignoreversion : réinstaller doit toujours remettre le fichier d'origine.
Source: "{#Source}\AJour.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\AJour"; Filename: "{app}\AJour.exe"
Name: "{autodesktop}\AJour"; Filename: "{app}\AJour.exe"; Tasks: bureau

[Run]
; runascurrentuser : garde les droits administrateur de l'installeur. Par défaut, « postinstall »
; repasse aux droits ordinaires, et Windows refuse alors de lancer AJour (erreur 740).
Filename: "{app}\AJour.exe"; Description: "{cm:LaunchProgram,AJour}"; Flags: nowait postinstall skipifsilent runascurrentuser

[UninstallDelete]
; Fichier créé par AJour pour joindre winget, et journaux. La liste des logiciels ignorés est gardée.
Type: files; Name: "{app}\Microsoft.Management.Deployment.winmd"
Type: filesandordirs; Name: "{commonappdata}\AJour\logs"
Type: dirifempty; Name: "{commonappdata}\AJour"
