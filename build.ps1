param(
    [string]$GameDir = '',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

function Resolve-LorGameDir([string]$ExplicitDir) {
    if ($ExplicitDir -and (Test-Path (Join-Path $ExplicitDir 'LibraryOfRuina_Data\Managed\Assembly-CSharp.dll'))) {
        return $ExplicitDir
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

$resolved = Resolve-LorGameDir $GameDir
if (-not $resolved) {
    Write-Error 'Could not locate Library Of Ruina install (Assembly-CSharp.dll not found). Pass -GameDir "<path-to-Library Of Ruina>".'
    exit 1
}

$managed = Join-Path $resolved 'LibraryOfRuina_Data\Managed'
dotnet build (Join-Path $PSScriptRoot 'src\RuinaCompanionBridge.csproj') -c $Configuration "-p:GameDir=$resolved" "-p:LorManagedDir=$managed"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
