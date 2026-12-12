# Romestead Companions 1.0.1

Source for the companion-only release submitted to Nexus Mods. The game runs on Windows. This release targets Romestead EA 0.26.2_4, Steam Build 25855223.

## Build on Windows

Use the .NET SDK 10.0.401 and a locally installed Steam copy of the game. The build targets .NET 8 for compatibility with the runtime shipped by the game. The SDK can restore the .NET 8 reference packs through NuGet if needed.

From the root of this source tree, run the following in PowerShell. Set `$game` to the folder that contains your installed copy of `Romestead.exe`.

```powershell
$game = 'C:\Program Files (x86)\Steam\steamapps\common\Romestead'
$work = Join-Path (Get-Location) 'artifacts\build-1.0.1'
$zip = Join-Path (Get-Location) 'artifacts\Romestead-Companions-1.0.1.zip'
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $zip) | Out-Null
.\Release\Build-NexusRelease.ps1 -GameDirectory $game -WorkDirectory $work -Archive $zip
```

The script builds all three projects with `PublicMod=true`. It uses the game's local assemblies as references and packages only the three Mod DLLs, the launcher and the player README. Use fresh output paths for each invocation. The uploaded ZIP and its five entries are identified in [SHA256SUMS.txt](SHA256SUMS.txt). The archive hash includes ZIP entry timestamps. A build in a different checkout can also have different compiler debug metadata.

## Runtime behavior

- [The launcher](Release/package/Play-Romestead-Companions.cmd) starts the player's installed `Romestead.exe` with `RomesteadPanel.dll` as a .NET startup hook. It sets the environment variable for that launch and leaves the game executable and configuration files in place.
- [The guard process](SharedBehavior/GuardProcess.cs) starts a second instance of the installed game when the host activates the companion. The companion [joins the host's loopback IP/LAN session](Guard/NativeGuardBootstrap.cs).
- [The manual task process](Panel/PanelTaskProcess.cs) uses the installed game's runtime to load [the task worker](Bot/PackagedTaskStartup.cs). The [worker's game session](Bot/GameSession.cs) connects to `127.0.0.1`. [Profiles for companion saves and session files](SharedBehavior/CompanionProfile.cs) are stored locally for each companion.
- The public build uses local gameplay rules. Autonomous play and model-led harvest are disabled. The release requires no API key.

Generative AI was used in development and for the embedded companion badge. Player installation instructions are in [the package README](Release/package/README.md).
