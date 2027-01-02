#!/usr/bin/env bash
# Собрать игру без движка: копии библиотек Unity -> Engine -> связка. Папка игры не меняется.
set -e -o pipefail
cd "$(dirname "$0")"
LINE=${1:-0.90}
GAME=${2:-$(cd ../.. && pwd)}
SUB=; [ "$LINE" = 0.89 ] && { SUB=0.89/; [ -z "$2" ] && GAME=$(cd "${VTMP_GAME_089:-../../mp_poc_work/_game089_full_20261226}" && pwd); }
M="$GAME/VoxelTycoon_Data/Managed"
Q="-c Release --nologo -v q -p:GameLine=$LINE -p:MpSkipDeploy=true"
mkdir -p "bin/$SUB"
# содержимое исходников и библиотек; время файлов в счёт не идёт: правка бывает со старой датой (вернули файл из копии)
look() {
  local at
  for at in "$@"; do
    if [ -d "$at" ]; then find "$at" \( -name bin -o -name obj \) -prune -o -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.dll' -o -name '*.json' -o -name '*.strings' \) -print0 | sort -z | xargs -0 -r sha1sum
    elif [ -e "$at" ]; then sha1sum "$at"; fi
  done
}
# step <имя> <что получается> <из чего, через пробел> <команда…>: шаг пропускается, если не изменилось ни то, из чего он сделан,
# ни то, что получилось. Библиотеки игры не меняются без обновления, им хватает размера и даты
step() {
  local name=$1 made=$2 from=$3 kept="bin/${SUB}step-$1" sum; shift 3
  sum=$({ look $from ../GameLine.props; echo "$*"; stat -c '%n %s %Y' "$M"/*.dll; } | sha1sum)
  [ -e "$made" ] && [ "$(cat "$kept" 2>/dev/null)" = "$sum $(look "$made" | sha1sum)" ] && return
  rm -f "$kept"
  "$@"
  echo "$sum $(look "$made" | sha1sum)" > "$kept"
}
# сама сборка сверяет только время файлов, поэтому её промежуточную библиотеку убираем: раз дошло до сборки, она устарела
compile() { rm -f "$1"; dotnet build "${@:2}"; }

PATCH=Patcher/bin/Release/net8.0/SimPatcher.dll
ENGINE="Engine/bin/${SUB}Release/net48/SimEngine.dll"
LIVE=LiveTest; [ "$LINE" = 0.89 ] && LIVE=LiveTest89
# чаще всего с прошлой сборки не изменилось ничего: тогда хватает одной сверки всего разом, а не по шагам
whole() {
  { look Patcher Engine Host Runner ../src ../GameLine.props ../tools/gen_locales.py $PATCH $ENGINE "bin/${SUB}open" "bin/${SUB}engine" "bin/${SUB}mods" \
      "Host/bin/${SUB}Release/net48/SimGame.exe" ../src/bin/$LIVE/VoxelTycoonMP.dll Runner/bin/Release/net8.0/SimRunner.dll
    sha1sum build.sh; stat -c '%n %s %Y' "$M"/*.dll; } | sha1sum
}
if [ -z "$SIMGAME_KEEP_MOD" ] && [ "$(cat "bin/${SUB}step-all" 2>/dev/null)" = "$(whole)" ]; then echo "готово: ничего не изменилось"; exit; fi
rm -f "bin/${SUB}step-all"
step patcher $PATCH Patcher compile Patcher/obj/Release/net8.0/SimPatcher.dll Patcher/Patcher.csproj -c Release --nologo -v q
step open "bin/${SUB}open" $PATCH dotnet $PATCH open "$M" "bin/${SUB}open"
step engine $ENGINE "Engine bin/${SUB}open" compile Engine/obj/${SUB}Release/net48/SimEngine.dll Engine/Engine.csproj $Q
step link "bin/${SUB}engine" "$PATCH $ENGINE bin/${SUB}open" dotnet $PATCH link "bin/${SUB}open" $ENGINE "$M" "bin/${SUB}engine"
step host "Host/bin/${SUB}Release/net48/SimGame.exe" "Host $ENGINE bin/${SUB}open" compile Host/obj/${SUB}Release/net48/SimGame.exe Host/SimGame.csproj $Q
# мод для прогонов: сборка с LiveTest, как у стенда
if [ -z "$SIMGAME_KEEP_MOD" ]; then
  MOD="bin/${SUB}mods/multiplayer_poc"; mkdir -p "$MOD/localization"
  step mod ../src/bin/$LIVE/VoxelTycoonMP.dll ../src compile ../src/obj/${LIVE,,}/VoxelTycoonMP.dll ../src/VoxelTycoonMP.csproj -c Release -p:MpLiveTest=true -p:MpSkipDeploy=true -p:GameLine=$LINE "-p:IntermediateOutputPath=obj\\${LIVE,,}\\" "-p:OutDir=bin\\$LIVE\\" --nologo -v q
  cp ../src/mod.json "$MOD/"
  step modlink "$MOD/VoxelTycoonMP.dll" "$PATCH $ENGINE ../src/bin/$LIVE/VoxelTycoonMP.dll" dotnet $PATCH mod ../src/bin/$LIVE/VoxelTycoonMP.dll $ENGINE "$M" "$MOD/VoxelTycoonMP.dll"
  # генератор переводов пишет в <папка>/Content/multiplayer_poc; свою папку ему собираем рядом, игру не трогаем
  locales() {
    local fake="bin/${SUB}locales"; mkdir -p "$fake/Content/base"
    cp -r "$GAME/Content/base/localization" "$fake/Content/base/"
    PYTHONUTF8=1 python ../tools/gen_locales.py --game-dir "$fake" > /dev/null
    cp "$fake"/Content/multiplayer_poc/localization/* "$MOD/localization/"
  }
  step locales "$MOD/localization" "../tools/gen_locales.py ../src" locales
fi
step runner Runner/bin/Release/net8.0/SimRunner.dll Runner compile Runner/obj/Release/net8.0/SimRunner.dll Runner/Runner.csproj -c Release --nologo -v q
[ -n "$SIMGAME_KEEP_MOD" ] || whole > "bin/${SUB}step-all"
echo "готово: Host/bin/${SUB}Release/net48/SimGame.exe"
