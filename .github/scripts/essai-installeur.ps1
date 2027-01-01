# Installe AJour, rejoue une mise à jour par le bouton, puis désinstalle. Rien ne doit rester.
param([string]$Setup, [string]$Version)
$ErrorActionPreference = 'Stop'
$app = "$env:ProgramFiles\AJour\AJour.exe"
$menu = "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\AJour.lnk"
$desktop = "$env:PUBLIC\Desktop\AJour.lnk"
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{7A1F0B62-5C0E-4B7E-9D1B-2F6C5A9E41D3}_is1'

function Invoke-Checked($program, $arguments) {
    $process = Start-Process $program $arguments -PassThru -Wait
    if ($process.ExitCode) { throw "$program : code $($process.ExitCode)" }
}

Invoke-Checked (Resolve-Path $Setup).Path @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/TASKS=bureau')
foreach ($file in $app, $menu, $desktop) { if (-not (Test-Path $file)) { throw "Absent après l'installation : $file" } }
$target = (New-Object -ComObject WScript.Shell).CreateShortcut($menu).TargetPath
if ($target -ne $app) { throw "Le raccourci mène à $target" }
if ((Get-ItemProperty $key).DisplayVersion -ne $Version) { throw 'Version absente des Paramètres Windows' }

# Après une mise à jour par le bouton, les Paramètres Windows doivent afficher la nouvelle version.
Set-ItemProperty $key DisplayVersion '0.0.1'
$staging = "$env:windir\Temp\AJour-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $staging | Out-Null
Copy-Item $app $staging
Start-Process "$staging\AJour.exe" '--remplacer', "`"$app`"", 999999 # Aucun programme à attendre
$new = $null
for ($i = 0; $i -lt 60 -and -not ($new -and -not (Test-Path $staging)); $i++) {
    Start-Sleep 1
    $new = Get-Process AJour -ErrorAction SilentlyContinue | Where-Object Path -eq $app
}
if (-not $new) { throw "AJour n'a pas redémarré" }
$shown = (Get-ItemProperty $key).DisplayVersion
$new | Stop-Process -Force
$new | Wait-Process -ErrorAction SilentlyContinue
if ($shown -ne $Version) { throw "Les Paramètres Windows affichent encore $shown" }

Invoke-Checked "$env:ProgramFiles\AJour\unins000.exe" @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
for ($i = 0; $i -lt 20 -and (Test-Path (Split-Path $app)); $i++) { Start-Sleep 1 }
foreach ($file in (Split-Path $app), $menu, $desktop, $key) { if (Test-Path $file) { throw "Reste après la désinstallation : $file" } }
Write-Host 'Installation, mise à jour et désinstallation réussies'
