# cs2-mac-kit (unofficial)

Build a native Apple-silicon Mac version of **Cities: Skylines II** from your own copy of the game.
It renders with Metal, upscales with MetalFX, generates frames, and runs the simulation natively on arm64.

**This repository contains no game files** and nothing made from them. It holds only:
- the kit's own source code;
- build scripts;
- a list of checksums.

`setup.sh` builds everything on your Mac:
- It takes the game data from **your** copy.
- It downloads Unity's runtime, Valve's Steam library and a few open-source libraries from their publishers.
- It converts the game's shaders and patches the game's code for macOS, on your machine only.

You need to own the game on Steam. The built game logs in through Steam like the Windows version. It starts only for a
Steam account that owns Cities: Skylines II, and it shows only the DLC that account owns.

This project is not affiliated with or endorsed by Colossal Order, Paradox Interactive, Unity or Valve. It is
an unofficial compatibility project. Use it only with a copy of the game you own.

---

## Tutorial

### 1. What you need

| | |
|---|---|
| **Mac** | Apple silicon (M1 or newer), 16 GB memory or more. Tested on an M1 Pro (32 GB). |
| **macOS** | macOS 15 or newer (frame generation uses MetalFX frame interpolation). |
| **Disk** | about 120 GB free: 96 GB for your game copy, about 15 GB for the build and downloads. An external SSD works. |
| **Steam** | Steam for Mac, installed, running and logged in with the account that owns the game. |
| **Time** | about 1-2 hours the first time, mostly downloads and shader conversion. |

### 2. Get your game files

You need the **Windows** version of the game files, exactly as Steam installs them (game version **1.6.2f1**).
Choose one of these:

**Option A - copy from a Windows PC.** In Steam on the PC: right-click Cities: Skylines II > Manage > Browse
local files. That opens the game folder (`...\steamapps\common\Cities Skylines II`). Copy the whole folder to the
Mac or to an external drive (about 96 GB with DLC).

**Option B - download it on the Mac with SteamCMD** (Valve's command-line Steam client):

```sh
mkdir -p ~/steamcmd && cd ~/steamcmd
curl -sqL "https://steamcdn-a.akamaihd.net/client/installer/steamcmd_osx.tar.gz" | tar zxvf -
./steamcmd.sh +@sSteamCmdForcePlatformType windows +force_install_dir ~/CS2Game \
              +login YOUR_STEAM_NAME +app_update 949230 validate +quit
```

SteamCMD asks for your password and Steam Guard code. It downloads the game and the DLC your account owns into
`~/CS2Game`.

Do not use a game folder that someone else gave you, or one with modified files. The kit checks every file and
refuses copies that are changed or that contain Steam-emulator files.

### 3. Install the tools

1. **Xcode command line tools:** `xcode-select --install`
2. **Rust:** install from https://rustup.rs (or `brew install rust`)
3. **Python 3.10 or newer:** macOS asks to install it the first time you run `python3`; or `brew install python`
4. **Steam for Mac:** https://store.steampowered.com/about/ (log in with your account)

The kit installs the rest itself: the .NET SDK and Python packages, into its own folder.

### 4. Check your game files and keep a verified copy

```sh
git clone <this repository> cs2-mac-kit && cd cs2-mac-kit
./setup.sh verify ~/CS2Game          # or the folder you copied in step 2
./setup.sh import ~/CS2Game
```

- **`verify`** compares every file with `game-manifest.tsv`, a list of checksums of the original 1.6.2f1 files.
  - Each DLC and radio pack is optional, but must be complete if its folder exists.
  - `verify` only reads your files.
- **`import`** checks again, then copies the game data into `~/CS2Mac/original`.
  - Later builds use that copy, so your Steam folder is never touched.
  - To keep everything on an external drive, put `CS2KIT_HOME=<your drive>/CS2Mac` in front of every
    `./setup.sh` command.

### 5. Build

```sh
./setup.sh build
```

| Stage | What happens | Time (M1 Pro) |
|---|---|---|
| tools, downloads | .NET SDK, Python packages; Unity 2022.3.71f1 Mac player and 2022.3.62f3 class libraries, Burst 1.8.27, HLSLcc, zstd, lz4, meshoptimizer, Steamworks.NET 20.2.0 redistributable (all checked against pinned checksums) | 10-20 min (about 6 GB) |
| player | the app is assembled from Unity's own Mac player | 1 min |
| data | game data copied from your verified copy; content linked, never modified | 2 min |
| managed | Mac class libraries; the kit's mods (Cs2Mac, Cs2Driver); small patches to 7 game assemblies | 2 min |
| shaders | every Direct3D 11 shader of the game translated to Metal | 20-40 min |
| natives | MetalFX/frame-generation plugin, WebKit UI host, Win32 compatibility layer, asset codecs | 5 min |
| burst | the game's Burst jobs compiled for arm64 | 2 min |
| steam, sign | Valve's Mac Steam library added; ad-hoc signature for your Mac | 1 min |

If a stage fails, the message names its log in `~/CS2Mac/work/logs`. Fix the cause, then run `./setup.sh build`
again: finished stages are skipped. Use `./setup.sh build --redo` to start over.

### 6. Install the launcher and play

```sh
./setup.sh launcher
```

This puts **Cities Skylines II.app** in /Applications. Start Steam first, then open the launcher. It:
- shows loading progress;
- starts the game fullscreen;
- writes logs to `~/CS2Mac/runs`.

**Settings:** Options > Graphics > Show advanced > **Apple silicon / Metal**.

| Setting | Default | What it does |
|---|---|---|
| Output resolution | Two thirds | Two thirds (balanced) shows about 55-57 fps in open views on an M1 Pro. Three quarters (sharp) is sharper and shows about 48 fps. |
| Frame generation | on, size Auto | Doubles the frames you see. |
| Dynamic resolution | on | Keeps frame time near the target. |

Expect about 55-57 fps shown in open views, 50 in forests and 35-40 close to dense forest. It depends on the city
and your Mac.

### 7. Troubleshooting

| Problem | What to do |
|---|---|
| `verify` reports many "different content" files | The game was updated: this kit is made for 1.6.2f1. Wait for an updated `game-manifest.tsv`, or download version 1.6.2f1 with SteamCMD's `download_depot` and the matching manifest ID. |
| `verify` reports a few changed or missing files | Use Steam's "Verify integrity of game files", then copy or download again. |
| A download fails its checksum | Delete that file from `~/CS2Mac/cache/dl` and run again. If it fails again, the publisher changed it; please open an issue. |
| The game quits right after starting | Steam is not running or not logged in, or that account does not own the game. Check `~/CS2Mac/runs/<latest>/player.log` for "Steam". |
| "app is damaged" or won't open | Run `./setup.sh build` again; the last stage re-signs the app. |
| Anything else | Open an issue with the stage, the log file and your Mac model. |

---

## How it works

| Folder | What |
|---|---|
| `setup.sh` | the whole recipe, one stage per function |
| `game-manifest.tsv` | SHA-256 and size of every game data file the build reads (hashes only, no content) |
| `tools/gamecheck.py` | verify/import |
| `tools/appdata.py` | graphics API list (D3D11 -> Metal) and the two startup lists |
| `tools/leakcheck.py` | run before every publish: fails if any file here comes from the game or other vendors |
| `src/native-macrender` | MetalFX upscaler, frame generation, loading screen (Objective-C++) and the Cs2Mac settings/hooks (C#) |
| `src/native-macrender/patcher`, `src/ilpatch` | Mono.Cecil patches applied on your Mac to the game assemblies |
| `src/native-ui` | WebKit host that runs the game's own HTML UI in place of the Windows-only UI middleware |
| `src/shaders` | Direct3D 11 bytecode -> Metal translation (HLSLcc + fixes) |
| `src/win32shim` | the Windows API calls the game makes, answered for macOS (no Steam functions) |
| `src/pipelineplugin` | asset codecs (zstd, lz4, meshoptimizer) |
| `src/burst` | settings for compiling the game's Burst jobs to arm64 |
| `src/driver` | startup helpers (window, save fix) and the benchmark harness |
| `src/launcher` | the launcher app |
