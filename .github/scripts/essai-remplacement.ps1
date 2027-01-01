# Rejoue la dernière étape d'une mise à jour : la nouvelle version, lancée depuis un dossier
# temporaire, doit remplacer l'ancien fichier, redémarrer à sa place et effacer le dossier.
param([string]$Exe)
$ErrorActionPreference = 'Stop'
$staging = "$env:windir\Temp\AJour-$([guid]::NewGuid().ToString('N'))"
$target = Join-Path (New-Item -ItemType Directory "$env:RUNNER_TEMP\dossier avec espaces") 'AJour.exe'
New-Item -ItemType Directory $staging | Out-Null
Copy-Item $Exe "$staging\AJour.exe"
Set-Content $target 'ancienne version'

# Un programme qui se ferme dans 3 secondes joue l'ancienne version.
$old = Start-Process pwsh '-NoProfile', '-Command', 'Start-Sleep 3' -PassThru
Start-Process "$staging\AJour.exe" '--remplacer', "`"$target`"", $old.Id

$new = $null
for ($i = 0; $i -lt 60 -and -not ($new -and -not (Test-Path $staging)); $i++) {
    Start-Sleep 1
    $new = Get-Process AJour -ErrorAction SilentlyContinue | Where-Object Path -eq $target
}
try {
    if (-not $new) { throw "La nouvelle version n'a pas redémarré à son emplacement" }
    if (Test-Path $staging) { throw 'Le dossier temporaire est toujours là' }
    if ((Get-FileHash $target).Hash -ne (Get-FileHash $Exe).Hash) { throw "Le fichier n'a pas été remplacé" }
    Write-Host "Remplacement réussi en $i s"
}
finally { $new | Stop-Process -Force }
