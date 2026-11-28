# Construit AV1 Encod (aucune installation de .NET nécessaire pour l'utiliser) :
#   .\build.ps1                       → exe autonome portable   .\dist\AV1Encod.exe
#   .\build.ps1 -Msi                  → + installateur          .\dist\AV1Encod.msi
#   .\build.ps1 -Version 1.2.0 -Msi   → version précise (c'est ce que fait la CI à partir du tag v1.2.0)
param([string]$Version, [switch]$Msi)

$ErrorActionPreference = 'Stop'
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:DebugType=none', '-nologo')
if ($Version) { $common += "-p:Version=$Version" }

# tableau d'arguments explicite : avec $args, PowerShell 7 coupe « -p:Version=1.2.3 » en deux arguments
function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) a échoué ($LASTEXITCODE)" }
}

function Show-File([string]$Path) {
    $f = Get-Item $Path
    "{0}  ({1:N1} Mo)" -f $f.FullName, ($f.Length / 1MB)
}

Push-Location $PSScriptRoot
try {
    # aucun texte de l'interface sans traduction (sinon la construction s'arrête)
    & .\tools\check-translations.ps1

    # exe portable : un seul fichier, à poser où l'on veut
    Invoke-Dotnet (@('publish', 'AV1Encod.csproj', '-o', 'dist', '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true') + $common)
    Show-File dist\AV1Encod.exe

    if ($Msi) {
        # MSI : application publiée en fichiers séparés (rien à décompresser au lancement), installée dans Program Files
        $files = Join-Path $PSScriptRoot 'dist\msi-files'
        if (Test-Path $files) { Remove-Item $files -Recurse -Force }
        Invoke-Dotnet (@('publish', 'AV1Encod.csproj', '-o', $files, '-p:PublishSingleFile=false') + $common)

        $msiArgs = @('build', 'installer\AV1Encod.Installer.wixproj', '-c', 'Release', '-nologo', "-p:PublishDir=$files\", '-o', 'dist')
        if ($Version) { $msiArgs += "-p:Version=$Version" }
        Invoke-Dotnet $msiArgs
        Show-File dist\AV1Encod.msi
    }
}
finally { Pop-Location }
