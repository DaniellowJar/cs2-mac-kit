#!/bin/sh
# Builds the MetalFX backend for Unity's NVIDIA module (arm64).
set -e
cd "$(dirname "$0")"
mkdir -p out
xcrun clang++ -arch arm64 -std=c++17 -fobjc-arc -O2 -mmacosx-version-min=14.0 -dynamiclib \
  -install_name @rpath/libNVUnityPlugin.dylib -framework Foundation -framework AppKit -framework Metal -framework MetalFX -framework QuartzCore \
  -o out/libNVUnityPlugin.dylib nvup_metalfx.mm gputime.mm mtllabels.mm framegen.mm loadscreen.mm
nm -gU out/libNVUnityPlugin.dylib | grep -c " _NVUP_\| _UnityPlugin"
