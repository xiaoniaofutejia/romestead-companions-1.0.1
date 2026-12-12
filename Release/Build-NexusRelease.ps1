param(
    [string]$GameDirectory = 'E:\SteamLibrary\steamapps\common\romestead',
    [Parameter(Mandatory)][string]$WorkDirectory,
    [Parameter(Mandatory)][string]$Archive
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$game = (Resolve-Path -LiteralPath $GameDirectory).Path
if (!(Test-Path -LiteralPath (Join-Path $game 'Romestead.exe') -PathType Leaf)) { throw 'Romestead installation not found.' }
if ((Test-Path -LiteralPath $WorkDirectory) -or (Test-Path -LiteralPath $Archive)) { throw 'Choose a new build directory and archive name.' }
$work = (New-Item -ItemType Directory -Path $WorkDirectory).FullName
$package = (New-Item -ItemType Directory -Path (Join-Path $work 'package')).FullName
$mod = (New-Item -ItemType Directory -Path (Join-Path $package 'RomesteadAI')).FullName

function Build($projectFile, $name) {
    $output = Join-Path $work $name
    dotnet build (Join-Path $project $projectFile) -c Release -p:PublicMod=true -p:GameDir="$game" --nologo -v:q -o "$output"
    if ($LASTEXITCODE -ne 0) { throw "$name build failed." }
}
Build 'Panel/RomesteadPanel.csproj' 'panel'
Build 'Guard/RomesteadGuard.csproj' 'guard'
Build 'Bot/RomesteadBot.csproj' 'worker'

foreach ($relative in @('panel/RomesteadPanel.dll', 'guard/RomesteadGuard.dll', 'worker/RomesteadTaskWorker.dll')) {
    Copy-Item -LiteralPath (Join-Path $work $relative) -Destination $mod
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'package/README.md'),(Join-Path $PSScriptRoot 'package/Play-Romestead-Companions.cmd') -Destination $package

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($package, $Archive, [IO.Compression.CompressionLevel]::Optimal, $false)
Get-FileHash -LiteralPath $Archive | Format-List Path,Hash
