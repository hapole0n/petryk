#!/usr/bin/env bash
# Downloads the speech models into the folder where the widget and petryk-listen look for them. Every archive is checked
# against the SHA-256 pinned here (the table in docs/THIRD_PARTY.md) before it is unpacked. What is already there stays.
#
#   tools/get-models.sh [--vosk] [folder]
#
#   --vosk   also the Ukrainian Vosk model (78 MB), the second engine. Without it the keyword spotter works alone.
#   folder   default: $PETRYK_MODELS, else the data folder of the widget
#
# Runs on Linux, macOS and in Git Bash on Windows. Needs curl, tar with bzip2, and unzip for --vosk.
set -euo pipefail

vosk=0
if [ "${1:-}" = --vosk ]; then vosk=1; shift; fi
case "$(uname -s)" in
    MINGW* | MSYS*) data="$(cygpath -u "$LOCALAPPDATA")" ;;
    Darwin) data="$HOME/Library/Application Support" ;;
    *) data="${XDG_DATA_HOME:-$HOME/.local/share}" ;;
esac
models="${1:-${PETRYK_MODELS:-$data/Petryk/models}}"
sherpa=https://github.com/k2-fsa/sherpa-onnx/releases/download

sha256() { if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d' ' -f1; }

# fetch URL SHA-256 FILE
fetch() {
    echo "downloading ${1##*/}"
    curl --fail --location --silent --show-error --retry 3 --output "$3" "$1"
    local got
    got="$(sha256 "$3")"
    if [ "$got" != "$2" ]; then
        echo "SHA-256 of ${1##*/} is $got, expected $2" >&2
        exit 1
    fi
}

mkdir -p "$models/sherpa"
tmp="$(mktemp -d "$models/.download.XXXXXX")"
trap 'rm -rf "$tmp"' EXIT

kws=sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01
if [ ! -d "$models/sherpa/$kws" ]; then
    fetch "$sherpa/kws-models/$kws.tar.bz2" f170013b4716e41b62b9bfd809687c207cef798ef9bc6534d524e17af9b6561a "$tmp/kws.tar.bz2"
    tar -xjf "$tmp/kws.tar.bz2" -C "$tmp"
    mv "$tmp/$kws" "$models/sherpa/"
fi
if [ ! -f "$models/sherpa/silero_vad.onnx" ]; then
    fetch "$sherpa/asr-models/silero_vad.onnx" 9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6 "$tmp/vad.onnx"
    mv "$tmp/vad.onnx" "$models/sherpa/silero_vad.onnx"
fi
uk=vosk-model-small-uk-v3-nano
if [ "$vosk" = 1 ] && [ ! -d "$models/vosk/$uk" ]; then
    fetch "https://alphacephei.com/vosk/models/$uk.zip" d6b50be0a2d20f891720f3a83c98290bb2d396fd666142dbf716e8ad302f8233 "$tmp/uk.zip"
    unzip -q "$tmp/uk.zip" -d "$tmp"
    mkdir -p "$models/vosk"
    mv "$tmp/$uk" "$models/vosk/"
fi
echo "models in $models"
