#!/bin/bash
# Builds and tests build/Alfaaz-Mac.zip. Needs an Apple silicon Mac with Xcode tools and uv.
set -euo pipefail
cd "$(dirname "$0")/.."
export MACOSX_DEPLOYMENT_TARGET=13.0
MODEL_URL=https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-large-v3-turbo.bin
MODEL_SHA=1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69

rm -rf build
APP="build/Alfaaz-Mac/Alfaaz.app" RES="build/Alfaaz-Mac/Alfaaz.app/Contents/Resources"
mkdir -p "$APP/Contents/MacOS" "$RES/src"
swiftc -O -swift-version 5 -parse-as-library -target arm64-apple-macosx13.0 mac/Alfaaz.swift -o "$APP/Contents/MacOS/Alfaaz"

if [ ! -f models/speech.bin ]; then
    curl -fsSL --retry 3 -o models/speech.part "$MODEL_URL" & download=$!
fi
uv python install 3.12 --install-dir build/uv
mv "$(dirname "$(dirname "$(find "$PWD/build/uv" -path '*/bin/python3.12' -type f | head -1)")")" "$RES/python"
uv pip install --python "$RES/python/bin/python3" --python-platform aarch64-apple-darwin --only-binary :all: \
    --break-system-packages --link-mode copy -r mac/requirements.txt
if [ -n "${download:-}" ]; then
    wait "$download"
    mv models/speech.part models/speech.bin
fi
echo "$MODEL_SHA  models/speech.bin" | shasum -a 256 -c

cp mac/Info.plist "$APP/Contents/"
cp mac/speech.py windows-src/reader.py windows-src/roman.py "$RES/src/"
cp -R models "$RES/models"
cp "mac/Kaise chalayein.txt" build/Alfaaz-Mac/
mkdir build/Alfaaz.iconset
for size in 16 32 128 256 512; do
    sips -z $size $size mac/icon.png --out "build/Alfaaz.iconset/icon_${size}x$size.png" >/dev/null
    sips -z $((size * 2)) $((size * 2)) mac/icon.png --out "build/Alfaaz.iconset/icon_${size}x$size@2x.png" >/dev/null
done
iconutil -c icns build/Alfaaz.iconset -o "$RES/Alfaaz.icns"

# Compiled files that do not depend on file times, because the app never writes into itself.
"$RES/python/bin/python3" -m compileall -q -j 0 --invalidation-mode unchecked-hash "$RES/python/lib" "$RES/src" >/dev/null || true

# Every program inside must run on macOS 13, use nothing from this Mac, and be signed.
find "$APP" -type f \( -perm -100 -o -name '*.so' -o -name '*.dylib' \) -print0 | while IFS= read -r -d '' file; do
    file -b "$file" | grep -q Mach-O || continue
    lowest=$(otool -l "$file" | awk '/minos|LC_VERSION_MIN_MACOSX/ {seen=1} $1=="minos" || (seen && $1=="version") {print $2; exit}')
    if [ "${lowest%%.*}" -gt 13 ]; then echo "Needs macOS $lowest: $file" >> build/problems; fi
    own=$(otool -D "$file" | tail -n +2) # a library also lists its own name, which is not a file it needs
    outside=$(otool -L "$file" | tail -n +2 | awk '{print $1}' | grep -E '^(/opt/homebrew|/usr/local|/Users)/' | grep -vxF "${own:-none}" || true)
    if [ -n "$outside" ]; then echo "$file needs $outside" >> build/problems; fi
    codesign --force --sign - "$file" 2>/dev/null
done
if [ -f build/problems ]; then cat build/problems; exit 1; fi
codesign --force --sign - "$APP"

ditto -c -k --sequesterRsrc --keepParent build/Alfaaz-Mac build/Alfaaz-Mac.zip

# Tests use the app as a friend gets it: unzipped, in another folder.
T=$(mktemp -d)
ditto -x -k build/Alfaaz-Mac.zip "$T"
APP="$T/Alfaaz-Mac/Alfaaz.app" RES="$T/Alfaaz-Mac/Alfaaz.app/Contents/Resources"
codesign --verify --deep --strict "$APP"
PY="$RES/python/bin/python3"
"$PY" -B "$RES/src/speech.py" --selftest
"$PY" -B "$RES/src/reader.py" test/text.png | tee "$T/text.txt"
grep -qx 'Subscribe karo 25 videos' "$T/text.txt"
grep -qx 'नमस्ते दोस्तो' "$T/text.txt"
"$PY" -B "$RES/src/reader.py" test/big-hindi.png | grep -x 'आज का वीडियो शुरू करते हैं'
"$PY" -B "$RES/src/speech.py" test/english.wav | tail -1 | tee "$T/speech.txt"
"$PY" -c 'import json,sys; assert len(json.load(open(sys.argv[1])).get("text","").split()) > 10' "$T/speech.txt"
open "$APP"
sleep 15
pgrep -f "$T.*MacOS/Alfaaz"
pgrep -f "$T.*reader.py"
screencapture -x build/screen.png || true
pkill -f "$T.*MacOS/Alfaaz"
codesign --verify --deep --strict "$APP" # running it must not change it
ls -l build/Alfaaz-Mac.zip
