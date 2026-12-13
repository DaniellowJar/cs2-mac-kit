# Where every file of the built app comes from

`setup.sh build` puts together `CS2Mac.app` from four sources. None of them is stored in this repository.

| Source | Files | Fetched from |
|---|---|---|
| **Your game copy** (`~/CS2Mac/original`, checked against `game-manifest.tsv`) | `Data/Content`, `Data/StreamingAssets`, game assemblies in `Data/Managed`, asset files, `boot.config`, `*.json`, `Resources/*`, the loading-screen and launcher art (made from `Content/Game/UI/Media`) | you |
| **Unity** | `MacOS/UnityPlayer`, `UnityPlayer.dylib`, `MonoBleedingEdge/`, engine modules `UnityEngine.*.dll`, `MainMenu.nib`, `Resources/PlayerIcon.icns` | `download.unity3d.com`: Mac Mono support 2022.3.71f1 (player), editor 2022.3.62f3 (Mac class libraries `mscorlib.dll`, `System*.dll`, `Mono.*.dll`) |
| **Valve** | `PlugIns/libsteam_api.dylib` (and its copy in `Frameworks/`) | Steamworks SDK 1.57 redistributable inside the Steamworks.NET 20.2.0 release on GitHub, or your own Steamworks SDK (`--steamworks`) |
| **Built from this kit's source** | everything below | your Mac |

## Built from this kit

| File | Source | Notes |
|---|---|---|
| `PlugIns/libNVUnityPlugin.dylib` | `src/native-macrender` | MetalFX upscaling, frame generation, GPU timing, loading screen. Uses the game's NVIDIA plugin interface. |
| `PlugIns/libcohtml_Unity3DPlugin.dylib` | `src/native-ui` | WebKit host for the game's HTML UI. Its export list is generated from the game's own assemblies (`src/tools/pinvoke-stubs`). |
| `PlugIns/libwin32compat.dylib`, `libw32extra` | `src/win32shim` | Windows API calls answered for macOS. Contains no Steam functions. |
| `PlugIns/libPipelinePlugin.dylib` | `src/pipelineplugin` | zstd, lz4, meshoptimizer (downloaded source, pinned) |
| `PlugIns/lib_burst_generated.bundle` | `src/burst` + Unity Burst 1.8.27 compiler | The game's Burst jobs compiled for arm64 |
| `Data/Managed/Cs2Mac.dll` | `src/native-macrender/managed` | Mac graphics settings, tree LOD and shadow fixes, settings menu |
| `Data/Managed/Cs2Driver.dll` | `src/driver` | Startup helpers |
| `MonoBleedingEdge/etc/mono/config` | Unity's file + `src/app/mono-config.diff` | Maps Windows library names to the Mac libraries above |
| `Info.plist`, `DefaultPreferences.plist` | `src/app` | |

## Changed on your Mac (never stored here)

| File | Change | Tool |
|---|---|---|
| `globalgamemanagers` | graphics API list Direct3D 11 -> Metal (4 bytes) | `tools/appdata.py` |
| `ScriptingAssemblies.json`, `RuntimeInitializeOnLoads.json` | load `Cs2Driver` | `tools/appdata.py` |
| `globalgamemanagers.assets`, `resources.assets`, `sharedassets0.assets`, `Resources/unity_builtin_extra` | each shader's Direct3D 11 bytecode translated to Metal | `src/shaders` (HLSLcc + `hlslcc-fixes.patch`) |
| `Game.dll` | loading cascade; long-path file open; Mac hooks for Cs2Mac | `src/ilpatch`, `src/native-macrender/patcher` |
| `Colossal.IO.dll`, `Colossal.IO.AssetDatabase.dll`, `Colossal.Core.dll`, `cohtml.Net.dll` | file storage and task-group fixes; Steam Cloud listing made asynchronous-safe; UI finalizer | `src/ilpatch`, `src/native-ui/tools` |
| `Unity.RenderPipelines.HighDefinition.Runtime.dll`, `UnityEngine.NVIDIAModule.dll` | the NVIDIA upscaler path routed to MetalFX | `src/ilpatch`, patcher |

The game's own Steam check is left as it is. If Steam is not running, or the account does not own the game, the
game quits, exactly as on Windows.
