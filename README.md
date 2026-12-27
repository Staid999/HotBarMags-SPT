# HotbarMags

A client-side SPT plugin that lets you start loading compatible magazines by assigning an ammunition stack to a hotbar/quick slot and pressing that slot's key.

## Features

- Allows ammunition stacks to be assigned to quick slots.
- Starts loading compatible magazines using loose ammunition reachable by the player.
- Queues compatible magazines and loads them one round at a time.
- Displays a loading ring, magazine count, and status text on the HUD.
- Adds a first-person weapon/hand movement effect while loading.
- Press the assigned quick-slot key again to stop an active load.
- Loading is interrupted when the player aims, fires, or sprints.

## Installation (players)

1. Download the compiled `HotbarMags.dll` from the mod release.
2. Place it in `BepInEx/plugins/HotbarMags/` inside your SPT installation.
3. Launch SPT.

This repository contains the source project. It does not include the compiled DLL or SPT game files.

## Building from source

### Requirements

- The .NET 10 SDK.
- A local SPT installation containing `BepInEx/core` and `BepInEx/interop`.

### Build

From this repository's directory, run:

```powershell
dotnet build .\HotbarMags.csproj -p:GameDir="C:\Path\To\Your\SPT"
```

Replace the example path with your actual SPT game directory. The project also accepts the `SPT_GAME_DIR` environment variable if you prefer not to pass the path on every build.

The output DLL will be under `bin/Debug/net10.0/HotbarMags.dll` (or the corresponding configuration folder).

## Dependencies

The project references the BepInEx core and SPT IL2CPP interop assemblies from the local SPT installation. Those game assemblies are not included in this repository.

## Compatibility

The plugin uses SPT/EFT game APIs and Harmony patches. Compatibility depends on the SPT/game version and should be confirmed against the version listed on the mod's release page.

## License

This project is released under the MIT License. See [LICENSE](LICENSE).
