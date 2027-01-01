#!/usr/bin/env bash
# Собрать игру без движка: копии библиотек Unity -> Engine -> связка. Папка игры не меняется.
set -e
cd "$(dirname "$0")"
LINE=${1:-0.90}
GAME=${2:-$(cd ../.. && pwd)}
SUB=; [ "$LINE" = 0.89 ] && { SUB=0.89/; [ -z "$2" ] && GAME=$(cd "${VTMP_GAME_089:-../../mp_poc_work/_game089_full_20261226}" && pwd); }
M="$GAME/VoxelTycoon_Data/Managed"
Q="-c Release --nologo -v q -p:GameLine=$LINE -p:MpSkipDeploy=true"
dotnet build Patcher/Patcher.csproj -c Release --nologo -v q
PATCH=Patcher/bin/Release/net8.0/SimPatcher.dll
dotnet $PATCH open "$M" "bin/${SUB}open"
dotnet build Engine/Engine.csproj $Q
dotnet $PATCH link "bin/${SUB}open" "Engine/bin/${SUB}Release/net48/SimEngine.dll" "$M" "bin/${SUB}engine"
dotnet build Host/SimGame.csproj $Q
# мод для прогонов: сборка с LiveTest, как у стенда
if [ -z "$SIMGAME_KEEP_MOD" ]; then
  LIVE=LiveTest; [ "$LINE" = 0.89 ] && LIVE=LiveTest89
  (cd ../src && dotnet build VoxelTycoonMP.csproj -c Release -p:MpLiveTest=true -p:MpSkipDeploy=true -p:GameLine=$LINE "-p:IntermediateOutputPath=obj\\${LIVE,,}\\" "-p:OutDir=bin\\$LIVE\\" --nologo -v q)
  MOD="bin/${SUB}mods/multiplayer_poc"; mkdir -p "$MOD/localization"
  cp ../src/mod.json "$MOD/"
  dotnet $PATCH mod ../src/bin/$LIVE/VoxelTycoonMP.dll "Engine/bin/${SUB}Release/net48/SimEngine.dll" "$M" "$MOD/VoxelTycoonMP.dll"
  # генератор переводов пишет в <папка>/Content/multiplayer_poc; свою папку ему собираем рядом, игру не трогаем
  FAKE="bin/${SUB}locales"; mkdir -p "$FAKE/Content/base"
  cp -r "$GAME/Content/base/localization" "$FAKE/Content/base/"
  PYTHONUTF8=1 python ../tools/gen_locales.py --game-dir "$FAKE" > /dev/null
  cp "$FAKE"/Content/multiplayer_poc/localization/* "$MOD/localization/"
fi
dotnet build Runner/Runner.csproj -c Release --nologo -v q
echo "готово: Host/bin/${SUB}Release/net48/SimGame.exe"
