#!/usr/bin/env bash
# Собрать игру без движка: копии библиотек Unity -> Engine -> связка. Папка игры не меняется.
set -e
cd "$(dirname "$0")"
LINE=${1:-0.90}
GAME=${2:-$(cd ../.. && pwd)}
SUB=; [ "$LINE" = 0.89 ] && { SUB=0.89/; [ -z "$2" ] && GAME=$(cd "${VTMP_GAME_089:-../../mp_poc_work/_game089_full_20261226}" && pwd); }
M="$GAME/VoxelTycoon_Data/Managed"
Q="-c Release --nologo -v q -p:GameLine=$LINE -p:MpSkipDeploy=true"
# build <проект> <его промежуточная библиотека> <параметры>. Сама сборка сверяет только время файлов и не замечает правку со
# старой датой: вернули файл из копии, сменили игру. Поэтому помним содержимое и при отличии собираем проект заново
build() {
  local dir name sum; dir=$(dirname "$1"); name=$(basename "$1" .csproj)
  sum=$({ find "$dir" \( -name bin -o -name obj \) -prune -o \( -name '*.cs' -o -name '*.csproj' \) -print0 | sort -z | xargs -0 sha1sum
          sha1sum ../GameLine.props; stat -c '%n %s %Y' "$M"/*.dll; } | sha1sum)
  [ "$(cat "bin/${SUB}built-$name" 2>/dev/null)" = "$sum" ] || rm -f "$2"
  dotnet build "$1" "${@:3}"
  mkdir -p "bin/$SUB"; echo "$sum" > "bin/${SUB}built-$name"
}
build Patcher/Patcher.csproj Patcher/obj/Release/net8.0/SimPatcher.dll -c Release --nologo -v q
PATCH=Patcher/bin/Release/net8.0/SimPatcher.dll
dotnet $PATCH open "$M" "bin/${SUB}open"
build Engine/Engine.csproj Engine/obj/${SUB}Release/net48/SimEngine.dll $Q
dotnet $PATCH link "bin/${SUB}open" "Engine/bin/${SUB}Release/net48/SimEngine.dll" "$M" "bin/${SUB}engine"
build Host/SimGame.csproj Host/obj/${SUB}Release/net48/SimGame.exe $Q
# мод для прогонов: сборка с LiveTest, как у стенда
if [ -z "$SIMGAME_KEEP_MOD" ]; then
  LIVE=LiveTest; [ "$LINE" = 0.89 ] && LIVE=LiveTest89
  build ../src/VoxelTycoonMP.csproj ../src/obj/${LIVE,,}/VoxelTycoonMP.dll -c Release -p:MpLiveTest=true -p:MpSkipDeploy=true -p:GameLine=$LINE "-p:IntermediateOutputPath=obj\\${LIVE,,}\\" "-p:OutDir=bin\\$LIVE\\" --nologo -v q
  MOD="bin/${SUB}mods/multiplayer_poc"; mkdir -p "$MOD/localization"
  cp ../src/mod.json "$MOD/"
  dotnet $PATCH mod ../src/bin/$LIVE/VoxelTycoonMP.dll "Engine/bin/${SUB}Release/net48/SimEngine.dll" "$M" "$MOD/VoxelTycoonMP.dll"
  # генератор переводов пишет в <папка>/Content/multiplayer_poc; свою папку ему собираем рядом, игру не трогаем
  FAKE="bin/${SUB}locales"; mkdir -p "$FAKE/Content/base"
  cp -r "$GAME/Content/base/localization" "$FAKE/Content/base/"
  PYTHONUTF8=1 python ../tools/gen_locales.py --game-dir "$FAKE" > /dev/null
  cp "$FAKE"/Content/multiplayer_poc/localization/* "$MOD/localization/"
fi
build Runner/Runner.csproj Runner/obj/Release/net8.0/SimRunner.dll -c Release --nologo -v q
echo "готово: Host/bin/${SUB}Release/net48/SimGame.exe"
