# Lance l'interface, clique sur « Analyser mon PC » et vérifie que des périphériques s'affichent.
# Rien n'est installé : seule l'analyse, en lecture seule, est déclenchée.
param([string]$Exe, [string]$Capture, [switch]$Pawnio)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$app = Start-Process (Resolve-Path $Exe) -PassThru
try {
    $byName = { param($name) New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $name) }
    $byPid = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id)

    $window = $null
    for ($i = 0; $i -lt 60 -and -not $window; $i++) {
        Start-Sleep 1
        if ($app.HasExited) { throw "AJour s'est arrêté (code $($app.ExitCode))" }
        $window = [Windows.Automation.AutomationElement]::RootElement.FindFirst('Children', $byPid)
    }
    if (-not $window) { throw "La fenêtre n'est pas apparue" }

    $button = $window.FindFirst('Descendants', (& $byName 'Analyser mon PC'))
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()

    $boxes = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)
    $count = 0
    for ($i = 0; $i -lt 60 -and $count -eq 0; $i++) {
        Start-Sleep 1
        if ($app.HasExited) { throw "AJour s'est arrêté (code $($app.ExitCode))" }
        $count = $window.FindAll('Descendants', $boxes).Count
    }

    # L'onglet affiche « Logiciels (n) » dès que winget propose au moins une mise à jour.
    $tabs = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::TabItem)
    $software = ''
    for ($i = 0; $i -lt 60 -and $software -notmatch '\d'; $i++) {
        Start-Sleep 1
        $software = $window.FindAll('Descendants', $tabs) | ForEach-Object { $_.Current.Name } | Where-Object { $_ -like 'Logiciels*' }
    }
    Write-Host "Onglet : $software"

    # Ignorer un logiciel doit le retirer du compte et enregistrer le choix.
    if ($software -match '\((\d+)\)') {
        $before = [int]$Matches[1]
        $tab = $window.FindAll('Descendants', $tabs) | Where-Object { $_.Current.Name -like 'Logiciels*' }
        $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep 1
        $ignore = $window.FindFirst('Descendants', (& $byName 'Ignorer...'))
        # Le bouton est verrouillé tant que Windows Update n'a pas répondu.
        for ($i = 0; $i -lt 300 -and -not $ignore.Current.IsEnabled; $i++) { Start-Sleep 1 }
        Write-Host "Bouton « Ignorer » disponible après $i s"
        $ignore.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $item = $null
        for ($i = 0; $i -lt 10 -and -not $item; $i++) {
            Start-Sleep 1
            # Le menu est une fenêtre à part.
            $item = [Windows.Automation.AutomationElement]::RootElement.FindAll('Children', $byPid) |
                ForEach-Object { $_.FindFirst('Descendants', (& $byName 'Ignorer toutes les versions')) } | Select-Object -First 1
        }
        if (-not $item) { throw "Le menu « Ignorer » ne s'est pas ouvert" }
        $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep 2
        $after = $window.FindAll('Descendants', $tabs) | ForEach-Object { $_.Current.Name } | Where-Object { $_ -like 'Logiciels*' }
        Write-Host "Après « Ignorer » : $after, enregistré : $(Get-Content "$env:ProgramData/AJour/logiciels-ignores.json" -Raw)"
        if ($after -notmatch "\b$($before - 1)\b") { throw "Le logiciel ignoré est toujours compté" }
    }

    # Les deux onglets de diagnostic doivent s'afficher sans erreur.
    $texts = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
    foreach ($name in 'État de santé', 'Températures') {
        $tab = $window.FindAll('Descendants', $tabs) | Where-Object { $_.Current.Name -like "$name*" }
        $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep 12
        if ($app.HasExited) { throw "AJour s'est arrêté (code $($app.ExitCode))" }
        Write-Host "--- $($tab.Current.Name)"
        $window.FindAll('Descendants', $texts) | ForEach-Object { $_.Current.Name } | Where-Object { $_.Length -gt 1 } | Write-Host
    }

    if ($Pawnio) {
        $window.FindFirst('Descendants', (& $byName 'Activer...')).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep 3
        $window.FindFirst('Descendants', (& $byName 'Installer')).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        for ($i = 0; $i -lt 90 -and -not $window.FindFirst('Descendants', (& $byName 'PawnIO est installé.')); $i++) { Start-Sleep 1 }
        Start-Sleep 10
        Write-Host "--- Après $i s"
        $window.FindAll('Descendants', $texts) | ForEach-Object { $_.Current.Name } | Where-Object { $_.Length -gt 1 } | Write-Host
        if ($i -ge 90) { throw "PawnIO n'a pas été installé" }
        if ($window.FindFirst('Descendants', (& $byName 'Activer...'))) { throw "PawnIO est installé, mais AJour ne le voit pas" }
    }
    $screen = [Windows.Forms.SystemInformation]::VirtualScreen
    $image = New-Object Drawing.Bitmap $screen.Width, $screen.Height
    [Drawing.Graphics]::FromImage($image).CopyFromScreen($screen.Location, [Drawing.Point]::Empty, $screen.Size)
    $image.Save([IO.Path]::Combine($PWD, $Capture))
    Write-Host "$count périphériques visibles dans la liste"
    if ($count -eq 0) { throw "Aucun périphérique affiché" }
}
finally {
    if (-not $app.HasExited) { $app.Kill() }
}
