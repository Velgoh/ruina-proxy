param(
    [string]$GameDir = '',
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'

function Resolve-LorGameDir([string]$ExplicitDir) {
    if ($ExplicitDir) {
        if (Test-Path (Join-Path $ExplicitDir 'LibraryOfRuina_Data\Managed\Assembly-CSharp.dll')) {
            return (Resolve-Path $ExplicitDir).Path
        }
        throw "Provided -GameDir does not contain LibraryOfRuina_Data\Managed\Assembly-CSharp.dll: $ExplicitDir"
    }

    $steamPaths = New-Object System.Collections.Generic.List[string]
    foreach ($regPath in @(
        'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam',
        'HKLM:\SOFTWARE\Valve\Steam',
        'HKCU:\Software\Valve\Steam'
    )) {
        $prop = Get-ItemProperty -Path $regPath -ErrorAction SilentlyContinue
        if ($prop) {
            if ($prop.InstallPath) { $steamPaths.Add($prop.InstallPath) }
            if ($prop.SteamPath) { $steamPaths.Add(($prop.SteamPath -replace '/', '\')) }
        }
    }

    $libs = New-Object System.Collections.Generic.List[string]
    foreach ($sp in ($steamPaths | Select-Object -Unique)) {
        $libs.Add($sp)
        $vdf = Join-Path $sp 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            $matches = [regex]::Matches((Get-Content -Raw $vdf), '"path"\s+"([^"]+)"')
            foreach ($m in $matches) {
                $libs.Add(($m.Groups[1].Value -replace '\\\\', '\'))
            }
        }
    }
    $libs.Add('C:\Program Files (x86)\Steam')

    foreach ($lib in ($libs | Select-Object -Unique)) {
        $cand = Join-Path $lib 'steamapps\common\Library Of Ruina'
        if (Test-Path (Join-Path $cand 'LibraryOfRuina_Data\Managed\Assembly-CSharp.dll')) {
            return $cand
        }
    }
    return $null
}

if (Get-Process -Name 'LibraryOfRuina' -ErrorAction SilentlyContinue) {
    throw 'Library Of Ruina is currently running. Close the game before running install.ps1.'
}

$targetDir = Resolve-LorGameDir $GameDir
if (-not $targetDir) {
    throw 'Could not locate Library Of Ruina install via Steam registry/libraryfolders.vdf. Re-run with -GameDir "<path-to-Library Of Ruina>".'
}

$bridgeDir = Join-Path $targetDir 'RuinaCompanion'
$legacyDir = Join-Path $targetDir 'LibraryOfRuina_Data\Mods\RuinaCompanionBridge'

if ($Uninstall) {
    foreach ($rel in @('winhttp.dll', 'doorstop_config.ini')) {
        $p = Join-Path $targetDir $rel
        if (Test-Path $p) {
            Remove-Item $p -Force
            Write-Output "Removed $p"
        }
    }
    foreach ($d in @($bridgeDir, $legacyDir)) {
        if (Test-Path $d) {
            Remove-Item $d -Recurse -Force
            Write-Output "Removed $d"
        }
    }
    Write-Output "Uninstall complete. User saves in AppData\LocalLow\Project Moon\LibraryOfRuina\ were NOT touched."
    exit 0
}

$dllCandidates = @(
    (Join-Path $PSScriptRoot 'RuinaCompanion\RuinaCompanionBridge.dll'),
    (Join-Path $PSScriptRoot 'RuinaCompanionBridge.dll'),
    (Join-Path $PSScriptRoot 'src\bin\Release\RuinaCompanionBridge.dll')
)
$srcDll = $dllCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $srcDll) {
    throw 'RuinaCompanionBridge.dll not found next to install.ps1 (checked RuinaCompanion\, root, and src\bin\Release\).'
}

$srcIni = Join-Path $PSScriptRoot 'doorstop_config.ini'
if (-not (Test-Path $srcIni)) {
    throw "doorstop_config.ini not found at $srcIni"
}

New-Item -ItemType Directory -Force -Path $bridgeDir | Out-Null
$dstDll = Join-Path $bridgeDir 'RuinaCompanionBridge.dll'
Copy-Item $srcDll $dstDll -Force
Copy-Item $srcIni (Join-Path $targetDir 'doorstop_config.ini') -Force

$srcWinhttp = Join-Path $PSScriptRoot 'winhttp.dll'
$winhttpInstalled = $false
if (Test-Path $srcWinhttp) {
    Copy-Item $srcWinhttp (Join-Path $targetDir 'winhttp.dll') -Force
    $winhttpInstalled = $true
} elseif (Test-Path (Join-Path $targetDir 'winhttp.dll')) {
    $winhttpInstalled = $true
}

if (Test-Path $legacyDir) {
    Remove-Item $legacyDir -Recurse -Force
    Write-Output "Removed legacy Mods/ install: $legacyDir"
}

$hash = (Get-FileHash $dstDll -Algorithm SHA256).Hash
Write-Output "Installed RuinaCompanionBridge.dll to $dstDll"
Write-Output "SHA256: $hash"
Write-Output "Installed doorstop_config.ini to $targetDir"
Write-Output "User saves were NOT touched."
if (-not $winhttpInstalled) {
    Write-Warning "winhttp.dll (Unity Doorstop v4 x64) was not found alongside install.ps1 or in the game folder. Place x64 winhttp.dll into '$targetDir' before launching."
} else {
    Write-Output "Doorstop loader (winhttp.dll) ready. Launch Library Of Ruina normally from Steam."
}
