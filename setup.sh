#!/usr/bin/env bash
# cs2-mac-kit: build a native Apple-silicon Mac version of Cities: Skylines II from YOUR OWN copy of the game.
# Nothing from the game ships with this kit; everything is made on your Mac from your files. See README.md.
#
#   ./setup.sh verify  <game folder>          check a copy of the game against game-manifest.tsv (changes nothing)
#   ./setup.sh import  <game folder>          check it, then keep a verified copy in $CS2KIT_HOME/original
#   ./setup.sh build                          build $CS2KIT_HOME/CS2Mac.app (resumes where it stopped)
#   ./setup.sh launcher                       install the launcher app into /Applications
#   ./setup.sh doctor                         check the tools this needs
#
# CS2KIT_HOME defaults to ~/CS2Mac (about 120 GB with the game copy; it can be on an external drive).
set -euo pipefail
export COPYFILE_DISABLE=1 LC_ALL=C

KIT=$(cd "$(dirname "$0")" && pwd)
HOME_DIR=${CS2KIT_HOME:-$HOME/CS2Mac}
STORE=$HOME_DIR/original
CACHE=$HOME_DIR/cache
WORK=$HOME_DIR/work
APP=$HOME_DIR/CS2Mac.app
STAMPS=$WORK/stamps
LOG=$WORK/logs

say()  { printf '\n== %s\n' "$*"; }
die()  { printf '\nERROR: %s\n' "$*" >&2; exit 1; }
done_() { mkdir -p "$STAMPS"; touch "$STAMPS/$1"; }
is_done() { [[ -f "$STAMPS/$1" && -z "${CS2KIT_REDO:-}" ]]; }

# ---- pinned downloads (all public, from their original publishers) -------------------------------------------------
# name | url | sha256
DOWNLOADS=(
"unity71-mac-mono.pkg|https://download.unity3d.com/download_unity/c9bf13b0b844/MacEditorTargetInstaller/UnitySetup-Mac-Mono-Support-for-Editor-2022.3.71f1.pkg|2f88c6a55e3bc81bf08c4632ad6abe8182de1e916de73a764e448ba29a18832c"
"unity62-editor.pkg|https://download.unity3d.com/download_unity/96770f904ca7/MacEditorInstallerArm64/Unity-2022.3.62f3.pkg|0a17d62dd24d120d562385901de393d5b88f3d849b75365b5cdb0ccffa78c01b"
"hlslcc-3ea1fcd.tar.gz|https://github.com/Unity-Technologies/HLSLcc/archive/3ea1fcd6bd0ac445bc078de0bf32f0950188577b.tar.gz|f07b9c04c1090216b0d434d3b87ad986b2231257ecb76f42de9dd4c12224f2a0"
"burst-1.8.27.tgz|https://download.packages.unity.com/com.unity.burst/-/com.unity.burst-1.8.27.tgz|8ae8bc110aa9c5154fd91f59e907acc1935008b113b3933411981ec124b738a9"
"meshoptimizer-1.3.tar.gz|https://github.com/zeux/meshoptimizer/archive/refs/tags/v1.3.tar.gz|ca4f47d451201593904b9e3067fa54b65db94bc34ab5173864950862b748a145"
"zstd-1.5.7.tar.gz|https://github.com/facebook/zstd/releases/download/v1.5.7/zstd-1.5.7.tar.gz|eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3"
"lz4-1.10.0.tar.gz|https://github.com/lz4/lz4/releases/download/v1.10.0/lz4-1.10.0.tar.gz|537512904744b35e232912055ccf8ec66d768639ff3abe5788d90d792ec5f48b"
"steamworks.net-20.2.0.zip|https://github.com/rlabrecque/Steamworks.NET/releases/download/20.2.0/Steamworks.NET-Standalone_20.2.0.zip|938ac8037bc73c7ba21e9504d8d074a092600d2ec90ce6bf5b1e1988ba4988c0"
)

fetch() {
  mkdir -p "$CACHE/dl"
  for d in "${DOWNLOADS[@]}"; do
    IFS='|' read -r name url sha <<<"$d"
    f=$CACHE/dl/$name
    if [[ ! -f $f ]] || [[ "$(shasum -a 256 "$f" | cut -c1-64)" != "$sha" ]]; then
      echo "downloading $name"
      curl -fL --retry 3 -o "$f.part" "$url"
      mv "$f.part" "$f"
    fi
    got=$(shasum -a 256 "$f" | cut -c1-64)
    [[ "$got" == "$sha" ]] || die "$name: checksum $got, expected $sha (download damaged or changed upstream)"
  done
}

# ---- tools ---------------------------------------------------------------------------------------------------------
DN=""; PY=""
find_dotnet() {
  for c in "$CACHE/dotnet/dotnet" "$(command -v dotnet 2>/dev/null || true)"; do
    [[ -n $c && -x $c ]] && "$c" --list-sdks 2>/dev/null | grep -qE '^(8|9|1[0-9])\.' && { DN=$c; return 0; }
  done
  return 1
}
tools() {
  say "checking tools"
  [[ $(uname -m) == arm64 ]] || die "this needs an Apple-silicon Mac"
  xcrun clang --version >/dev/null 2>&1 || die "Xcode command line tools missing: run  xcode-select --install"
  xcrun swiftc --version >/dev/null 2>&1 || die "swiftc missing (Xcode command line tools)"
  command -v cargo >/dev/null || die "Rust missing: install from https://rustup.rs (or: brew install rust)"
  command -v python3 >/dev/null || die "python3 missing"
  python3 -c 'import sys; sys.exit(sys.version_info < (3, 10))' || die "python3 3.10 or newer needed"
  if ! find_dotnet; then
    echo "installing the .NET 8 SDK into $CACHE/dotnet (Microsoft's dotnet-install script)"
    mkdir -p "$CACHE"; curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$CACHE/dotnet-install.sh"
    bash "$CACHE/dotnet-install.sh" --channel 8.0 --install-dir "$CACHE/dotnet" >/dev/null
    find_dotnet || die ".NET SDK install failed"
  fi
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_ROLL_FORWARD=Major DOTNET_CLI_HOME=$CACHE/dotnethome
  PY=$CACHE/venv/bin/python3
  if [[ ! -x $PY ]] || ! "$PY" -c 'import UnityPy, lz4' 2>/dev/null; then
    echo "making a Python environment in $CACHE/venv (UnityPy, lz4)"
    python3 -m venv "$CACHE/venv"
    "$CACHE/venv/bin/pip" install -q UnityPy==1.25.4 lz4==4.4.5
  fi
  echo "tools ok: $(xcrun clang --version | head -1); $(cargo --version); .NET $("$DN" --version); $("$PY" --version)"
}

game_ready() {
  [[ -f "$STORE/.cs2-mac-kit-verified.json" ]] || die "no verified game copy in $STORE: run  ./setup.sh import <your game folder>  first"
  python3 "$KIT/tools/gamecheck.py" verify "$STORE" --quick >/dev/null || die "the saved copy in $STORE changed; run import again"
}

# ---- stages --------------------------------------------------------------------------------------------------------
stage_unpack() {
  is_done unpack && return 0; say "unpacking Unity's Mac player and class libraries"
  rm -rf "$CACHE/unity71" "$CACHE/unity62"
  pkgutil --expand-full "$CACHE/dl/unity71-mac-mono.pkg" "$CACHE/unity71"
  mkdir -p "$CACHE/unity62/x"; ( cd "$CACHE/unity62/x" && xar -xf "$CACHE/dl/unity62-editor.pkg" )
  payload=$(find "$CACHE/unity62/x" -name Payload -size +100M | head -1)
  mkdir -p "$CACHE/unity62/lib"
  ( cd "$CACHE/unity62/lib" && gunzip -c "$payload" | cpio -id --quiet '*MonoBleedingEdge/lib/mono/unityjit-macos/*.dll' )
  rm -rf "$CACHE/unity62/x"
  ls "$CACHE"/unity62/lib/*/Contents/MonoBleedingEdge/lib/mono/unityjit-macos/mscorlib.dll >/dev/null 2>&1 || \
    ls "$CACHE"/unity62/lib/*/*/Contents/MonoBleedingEdge/lib/mono/unityjit-macos/mscorlib.dll >/dev/null 2>&1 || \
    die "class libraries not found in the Unity 2022.3.62f3 package"
  for t in hlslcc-3ea1fcd meshoptimizer-1.3 zstd-1.5.7 lz4-1.10.0; do
    rm -rf "$CACHE/src/$t"; mkdir -p "$CACHE/src/$t"; tar -xzf "$CACHE/dl/$t.tar.gz" -C "$CACHE/src/$t" --strip-components 1
  done
  rm -rf "$CACHE/burst"; mkdir -p "$CACHE/burst"; tar -xzf "$CACHE/dl/burst-1.8.27.tgz" -C "$CACHE/burst"
  done_ unpack
}

P71() { echo "$CACHE/unity71/TargetSupport.pkg.tmp/Payload"; }
CLASSLIBS() { dirname "$(find "$CACHE/unity62/lib" -path '*unityjit-macos/mscorlib.dll' | head -1)"; }

stage_tools_build() {
  is_done toolsbuild && return 0; say "building the kit's patch tools"
  local T=$WORK/tools; rm -rf "$T"; mkdir -p "$T"
  for p in "$KIT"/src/ilpatch/*/*.csproj "$KIT/src/native-ui/tools/patch-longfile-open.csproj" \
           "$KIT/src/native-macrender/patcher/patcher.csproj" "$KIT/src/tools/pinvoke-stubs/pinvoke-stubs.csproj"; do
    n=$(basename "$p" .csproj)
    "$DN" build -c Release -o "$T/$n" -p:BaseIntermediateOutputPath="$WORK/obj/$n/" "$p" >"$LOG/build-$n.log" 2>&1 || die "building $n failed: $LOG/build-$n.log"
  done
  # HLSLcc (MIT) with the kit's fixes (MSAA texture arrays, matrix-array index) -> dx2msl, the D3D11-bytecode-to-Metal translator
  local H=$WORK/hlslcc; rm -rf "$H"; cp -R "$CACHE/src/hlslcc-3ea1fcd" "$H"
  ( cd "$H" && patch -p1 -s < "$KIT/src/shaders/hlslcc-fixes.patch" )
  mkdir -p "$H/obj"; local I="-I$H -I$H/include -I$H/src -I$H/src/internal_includes -I$H/src/cbstring"
  ( cd "$H/obj"
    for f in "$H"/src/*.cpp; do xcrun clang++ -O1 -std=c++11 -w $I -c "$f" -o "$(basename "${f%.cpp}").o"; done
    for f in "$H"/src/cbstring/*.c; do [[ -f $f ]] && xcrun clang -O1 -w $I -c "$f" -o "cb_$(basename "${f%.c}").o"; done
    xcrun clang++ -O1 -std=c++11 -w $I "$KIT/src/shaders/dx2msl.cpp" ./*.o -o "$H/dx2msl" ) >"$LOG/dx2msl.log" 2>&1 || die "dx2msl build failed: $LOG/dx2msl.log"
  done_ toolsbuild
}

stage_player() {
  is_done player && return 0; say "assembling the app from Unity's Mac player"
  local V; V=$(P71)/Variations/macos_x64arm64_player_nondevelopment_mono/UnityPlayer.app
  rm -rf "$APP"; ditto "$V" "$APP"
  mkdir -p "$APP/Contents/MonoBleedingEdge" "$APP/Contents/PlugIns" "$APP/Contents/Resources/Data/Resources"
  ditto "$(P71)/MonoBleedingEdge/etc" "$APP/Contents/MonoBleedingEdge/etc"
  ( cd "$APP/Contents/MonoBleedingEdge/etc/mono" && patch -s config < "$KIT/src/app/mono-config.diff" )
  ditto "$(P71)/Source/Player/MacPlayer/MacPlayerEntryPoint/Resources/MainMenu.nib" "$APP/Contents/Resources/MainMenu.nib"
  cp "$KIT/src/app/Info.plist" "$KIT/src/app/DefaultPreferences.plist" "$APP/Contents/" 2>/dev/null || true
  mv "$APP/Contents/DefaultPreferences.plist" "$APP/Contents/Resources/"
  printf '<?xml version="1.0" encoding="utf-8"?>\n<plist version="1.0">\n  <dict />\n</plist>\n' > "$APP/Contents/Resources/PrivacyInfo.xcprivacy"
  done_ player
}

stage_data() {
  is_done data && return 0; say "copying the game data from your verified copy"
  local G=$STORE/Cities2_Data D=$APP/Contents/Resources/Data
  for f in app.info boot.config globalgamemanagers globalgamemanagers.assets globalgamemanagers.assets.resS level0 \
           resources.assets resources.assets.resS resources.resource sharedassets0.assets sharedassets0.assets.resS \
           RuntimeInitializeOnLoads.json ScriptingAssemblies.json; do cp "$G/$f" "$D/$f"; done
  cp "$G/Resources/unity_builtin_extra" "$D/Resources/"
  cp "$APP/Contents/Resources/unity default resources" "$D/Resources/unity default resources"
  rm -f "$D/Content"; ln -s "$G/Content" "$D/Content"     # the game's content stays where you keep it, untouched
  "$PY" "$KIT/tools/appdata.py" "$D"
  done_ data
}

stage_managed() {
  is_done managed && return 0; say "managed code: Mac class libraries, the kit's mods, patches"
  local T=$WORK/tools M=$APP/Contents/Resources/Data/Managed CL; CL=$(CLASSLIBS)
  rm -rf "$M"; mkdir -p "$M"; cp "$STORE"/Cities2_Data/Managed/*.dll "$M/"
  cp "$(P71)"/Variations/mono/Managed/*.dll "$M/"                       # Unity's Mac engine modules
  # Mac builds of the .NET class libraries the game ships for Windows (Unity 2022.3.62f3's own; same code, Mac runtime)
  for n in mscorlib System System.Core System.Data System.Data.DataSetExtensions System.Drawing System.EnterpriseServices \
           System.IO.Compression System.IO.Compression.FileSystem System.Net.Http System.Numerics System.Runtime.Serialization \
           System.Runtime.Serialization.Formatters.Soap System.Security System.ServiceModel.Internals System.ServiceProcess \
           System.Transactions System.Windows.Forms System.Xml System.Xml.Linq System.ComponentModel.Composition \
           System.Configuration System.Configuration.Install Mono.Posix Mono.Security Mono.WebBrowser; do
    cp "$CL/$n.dll" "$M/$n.dll" || die "class library $n.dll missing in $CL"
  done
  cp "$CL/Facades/System.Runtime.dll" "$M/System.Runtime.dll"
  for p in native-macrender/managed/Cs2Mac driver/Cs2Driver; do
    n=$(basename "$p")
    "$DN" build -c Release -o "$WORK/$n" -p:GameManaged="$M" -p:BaseIntermediateOutputPath="$WORK/obj/$n/" "$KIT/src/$p.csproj" \
      >"$LOG/build-$n.log" 2>&1 || die "building $n failed: $LOG/build-$n.log"
  done
  run() { "$DN" "$T/$1/$1.dll" "${@:2}" >>"$LOG/patch.log" 2>&1 || die "patch step $1 failed: $LOG/patch.log"; }
  : >"$LOG/patch.log"
  run patch-cascadeload "$M/Game.dll" "$M/Game.dll.new";             mv "$M/Game.dll.new" "$M/Game.dll"
  run ilpatch "$M/Colossal.IO.AssetDatabase.dll" nulltask=Colossal.IO.AssetDatabase.SteamCloudDataSource::PopulateDataSource
  run ilpatch "$M/cohtml.Net.dll" noop=cohtml.Net.LibraryParams::Finalize
  run patch-longfile-open "$M/Colossal.IO.dll" "$M/Colossal.IO.dll.new"; mv "$M/Colossal.IO.dll.new" "$M/Colossal.IO.dll"
  run patch-storage "$M/Colossal.IO.dll" "$M/Colossal.IO.dll.new";     mv "$M/Colossal.IO.dll.new" "$M/Colossal.IO.dll"
  run patch-taskgroup "$M/Colossal.Core.dll" "$M/Colossal.Core.dll.new"; mv "$M/Colossal.Core.dll.new" "$M/Colossal.Core.dll"
  run ilpatch "$M/Unity.RenderPipelines.HighDefinition.Runtime.dll" callfalse=UnityEngine.NVIDIA.NVUnityPlugin::IsLoaded
  rm -rf "$WORK/patched"; run patcher "$M" "$WORK/Cs2Mac/Cs2Mac.dll" "$WORK/patched"
  cp "$WORK"/patched/{Game,Unity.RenderPipelines.HighDefinition.Runtime,UnityEngine.NVIDIAModule}.dll "$M/"   # not Core RP (debug only)
  cp "$WORK/Cs2Mac/Cs2Mac.dll" "$WORK/Cs2Driver/Cs2Driver.dll" "$M/"
  done_ managed
}

stage_shaders() {
  is_done shaders && return 0; say "converting the game's Direct3D shaders to Metal (takes a while)"
  local S=$WORK/shaders D=$APP/Contents/Resources/Data; rm -rf "$S"; cp -R "$KIT/src/shaders" "$S"
  mkdir -p "$S/hlslcc"; cp "$WORK/hlslcc/dx2msl" "$S/hlslcc/dx2msl"
  export CS2KIT_GAME_DATA=$STORE/Cities2_Data
  ( cd "$S" && "$PY" compute.py apply "$D" && "$PY" shader.py apply "$D" && "$PY" builtin.py apply "$D" ) >"$LOG/shaders.log" 2>&1 \
    || die "shader conversion failed: $LOG/shaders.log"
  tail -4 "$LOG/shaders.log"
  done_ shaders
}

stage_natives() {
  is_done natives && return 0; say "building the native plugins"
  local B=$WORK/native; rm -rf "$B"; mkdir -p "$B"; local PL=$APP/Contents/PlugIns FW=$APP/Contents/Frameworks
  # MetalFX upscaler, frame generation, loading screen
  cp -R "$KIT/src/native-macrender" "$B/nmr"; ( cd "$B/nmr" && sh build.sh ) >"$LOG/nmr.log" 2>&1 || die "libNVUnityPlugin: $LOG/nmr.log"
  cp "$B/nmr/out/libNVUnityPlugin.dylib" "$PL/"
  # UI host (WebKit in place of the Windows-only UI middleware)
  cp -R "$KIT/src/native-ui" "$B/ui"
  "$DN" "$WORK/tools/pinvoke-stubs/pinvoke-stubs.dll" "$STORE/Cities2_Data/Managed" cohtml_Unity3DPlugin "$B/cohtml_stub.cpp" 2>>"$LOG/ui.log"
  ( cd "$B/ui" && CARGO_TARGET_DIR="$B/ui/target" CS2_COHTML_STUB="$B/cohtml_stub.cpp" PROFILE=release ./build-macos.sh ) >>"$LOG/ui.log" 2>&1 || die "UI plugin: $LOG/ui.log"
  cp "$B/ui/target/aarch64-apple-darwin/release/libcohtml_Unity3DPlugin.dylib" "$PL/"
  # Win32 calls the game makes, answered for macOS (no Steam functions: Valve's own library handles Steam)
  xcrun clang -arch arm64 -dynamiclib -O2 -w -install_name @rpath/libwin32compat.dylib "$KIT/src/win32shim/win32shim.c" -o "$B/libwin32compat.dylib"
  xcrun clang -arch arm64 -dynamiclib -O2 -w -install_name @rpath/libw32extra.dylib "$KIT/src/win32shim/w32extra.c" -o "$B/libw32extra.dylib"
  cp "$B/libwin32compat.dylib" "$PL/"; cp "$B/libwin32compat.dylib" "$B/libw32extra.dylib" "$FW/"
  # asset pipeline codecs (zstd, lz4, meshoptimizer)
  local d=$B/pp; mkdir -p "$d"; local F="-arch arm64 -mmacosx-version-min=11.0 -O2" Z=$CACHE/src/zstd-1.5.7/lib L=$CACHE/src/lz4-1.10.0/lib Mo=$CACHE/src/meshoptimizer-1.3/src
  ( for f in "$Z"/common/*.c "$Z"/compress/*.c "$Z"/decompress/*.c "$L"/lz4.c; do xcrun clang $F -DZSTD_DISABLE_ASM -I"$Z" -I"$Z/common" -c "$f" -o "$d/$(basename "${f%.c}").o"; done
    for f in "$Mo"/*.cpp; do xcrun clang++ $F -std=c++17 -I"$Mo" -c "$f" -o "$d/mo_$(basename "${f%.cpp}").o"; done
    xcrun clang++ $F -std=c++17 -I"$Mo" -I"$Z" -I"$L" -c "$KIT/src/pipelineplugin/pipelineplugin.cpp" -o "$d/plugin.o"
    sed "s/^/_/" "$KIT/src/pipelineplugin/exports.txt" > "$d/exports.txt"
    xcrun clang++ $F -dynamiclib -install_name @rpath/libPipelinePlugin.dylib -Wl,-exported_symbols_list,"$d/exports.txt" "$d"/*.o -o "$PL/libPipelinePlugin.dylib"
  ) >"$LOG/pipeline.log" 2>&1 || die "PipelinePlugin: $LOG/pipeline.log"
  done_ natives
}

stage_burst() {
  is_done burst && return 0; say "compiling the game's Burst jobs for Apple silicon"
  local RT=$CACHE/burst/package/.Runtime W=$WORK/burst M=$APP/Contents/Resources/Data/Managed
  cp "$KIT/src/burst/bcl.runtimeconfig.json" "$KIT/src/burst/bcl.deps.json" "$RT/"
  if [[ ! -f "$RT/burst-lld-19-hostmac.real" ]]; then mv "$RT/burst-lld-19-hostmac" "$RT/burst-lld-19-hostmac.real"; fi
  cp "$KIT/src/burst/burst-lld-wrapper.zsh" "$RT/burst-lld-19-hostmac"; chmod +x "$RT/burst-lld-19-hostmac" "$RT/burst-lld-19-hostmac.real"
  rm -rf "$W"; mkdir -p "$W/out" "$W/tmp"
  local R=(); for a in Game Unity.Burst Unity.Collections Unity.Entities Unity.Mathematics Unity.Jobs Unity.Entities.Hybrid \
      Unity.Rendering.Hybrid Unity.Transforms Unity.Physics Colossal.Core Colossal.Collections Colossal.Mathematics \
      Unity.RenderPipelines.HighDefinition.Runtime Unity.RenderPipelines.Core.Runtime; do [[ -f $M/$a.dll ]] && R+=(--root-assembly="$M/$a.dll"); done
  "$DN" exec --runtimeconfig "$RT/bcl.runtimeconfig.json" "$RT/bcl.exe" --platform=macOS --target=ARMV8A_AARCH64 \
     --output="$W/out/lib_burst_generated" --assembly-folder="$M" "${R[@]}" --temp-folder="$W/tmp" --threads=6 >"$LOG/burst.log" 2>&1 \
     || die "Burst compile failed: $LOG/burst.log"
  local F; F=$(ls -d "$W"/out/lib_burst_generated*.bundle 2>/dev/null | head -1); [[ -n $F ]] || die "no Burst bundle: $LOG/burst.log"
  rm -rf "$APP/Contents/PlugIns/lib_burst_generated.bundle"; cp -R "$F" "$APP/Contents/PlugIns/lib_burst_generated.bundle"
  done_ burst
}

stage_art() {
  is_done art && return 0; say "loading-screen art from your game files"
  local U=$STORE/Cities2_Data/Content/Game/UI/Media L=$APP/Contents/Resources/loadscreen; mkdir -p "$L"
  sips -s format jpeg -s formatOptions 82 -Z 1760 "$U/Menu/Background2.jpg" --out "$L/Background.jpg" >/dev/null
  cp "$U/Menu/GameLogo.svg" "$L/GameLogo.svg"
  done_ art
}

stage_steam() {
  say "Steam: Valve's own Mac library (the game checks your Steam login and what you own through it)"
  # Valve's redistributable libsteam_api.dylib for SDK 1.57, the version the game was built with (Steamworks.NET 20.2.0).
  # It has every Steam function the game's own Windows steam_api64.dll has. --steamworks <SDK folder> uses yours instead.
  local lib
  if [[ -n ${STEAMWORKS:-} ]]; then
    lib=$(find "$STEAMWORKS" -path '*redistributable_bin/osx/libsteam_api.dylib' | head -1)
    [[ -n $lib ]] || die "libsteam_api.dylib not found under $STEAMWORKS/redistributable_bin/osx"
  else
    rm -rf "$CACHE/steamworks"; mkdir -p "$CACHE/steamworks"; unzip -q -o "$CACHE/dl/steamworks.net-20.2.0.zip" -d "$CACHE/steamworks"
    lib=$CACHE/steamworks/OSX-Linux-x64/steam_api.bundle/Contents/MacOS/libsteam_api.dylib
  fi
  cp "$lib" "$APP/Contents/PlugIns/libsteam_api.dylib"; cp "$lib" "$APP/Contents/Frameworks/libsteam_api.dylib"
  echo 949230 > "$HOME_DIR/steam_appid.txt"        # lets Steam match the game while it is started outside the Steam client
}

stage_sign() {
  say "signing (ad hoc, for this Mac only)"
  find "$APP" -name '._*' -delete 2>/dev/null || true
  xattr -cr "$APP"; codesign -f -s - --deep "$APP" >/dev/null 2>&1 || die "codesign failed"
  echo "built: $APP"
}

build() {
  game_ready; tools; mkdir -p "$WORK" "$LOG"
  say "downloads (checked against pinned checksums)"; fetch
  stage_unpack; stage_tools_build; stage_player; stage_data; stage_managed; stage_shaders; stage_natives; stage_burst; stage_art
  stage_steam; stage_sign
  say "done. Start it with the launcher (./setup.sh launcher), with Steam running and logged in."
}

launcher() {
  [[ -d $APP ]] || die "build the game first"
  local art=$WORK/launcher-art; mkdir -p "$art"; local U=$STORE/Cities2_Data/Content/Game/UI/Media
  cp "$U/Menu/Background2.jpg" "$U/Menu/GameLogo.svg" "$art/"
  rm -rf "$art/AppIcon.iconset"; xcrun swift "$KIT/src/launcher/make-icon.swift" "$U/Glyphs/Logo_white.svg" "$art/AppIcon.iconset" >/dev/null
  iconutil -c icns "$art/AppIcon.iconset" -o "$art/AppIcon.icns"
  OUT=${CS2KIT_LAUNCHER:-"/Applications/Cities Skylines II.app"} bash "$KIT/src/launcher/build.sh" "$HOME_DIR" "$art"
}

cmd=${1:-}; shift || true
case $cmd in
  verify)   python3 "$KIT/tools/gamecheck.py" verify "${1:?game folder}" ;;
  import)   python3 "$KIT/tools/gamecheck.py" import "${1:?game folder}" "$STORE" ;;
  build)    while [[ $# -gt 0 ]]; do case $1 in --steamworks) STEAMWORKS=$2; shift 2;; --redo) export CS2KIT_REDO=1; shift;; *) die "unknown option $1";; esac; done
            build ;;
  launcher) launcher ;;
  doctor)   tools ;;
  *) sed -n '2,12p' "$0"; exit 2 ;;
esac
