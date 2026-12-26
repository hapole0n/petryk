#!/usr/bin/env bash
# Runs the real code of the widget and writes what films.py draws from. Needs the models: tools/get-models.sh
set -euo pipefail
cd "$(dirname "$0")/../.."
data=tools/film/data
mkdir -p "$data"
dotnet build tools/film --nologo -v quiet
film() { dotnet run --no-build --project tools/film -- "$@"; }
film timeline tests/data/calls.wav > "$data/timeline.json"
film place 376 186 > "$data/place.json"   # widths of both modes at 125 %, measured on the sheet that WPF drew (docs/acceptance/recheck_sheet_dark_60.png)
film hare 64 60 > "$data/hare.rgba" 2> "$data/hare.names"   # on a taskbar of 60 px every pixel becomes 2 x 2
