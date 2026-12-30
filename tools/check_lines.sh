#!/bin/bash
# Проверка одного дерева исходников на обеих играх: сборка, patchtest и protocoltest для 0.90 и для 0.89.
#   tools/check_lines.sh [0.90|0.89] [quick]     quick — без protocoltest; без номера линии — обе подряд
# Где лежит игра 0.89 — переменная VTMP_GAME_089 (умолчание в GameLine.props). В игру ничего не кладётся.
# VTMP_BUILD_LOCKS=<папка> включает очередь: не больше двух тяжёлых запусков на компьютер сразу.
cd "$(dirname "$0")/.." || exit 1
lines="0.90 0.89"; quick=
for a in "$@"; do case "$a" in quick) quick=1;; 0.90|0.89) lines="$a";; *) echo "неизвестный аргумент: $a"; exit 2;; esac; done
logs=_ilcheck; mkdir -p $logs; bad=0; got=
name=$(basename "$PWD"); port=$((25900 + $(echo "$name" | cksum | cut -d' ' -f1) % 90))

take_turn(){ S=$VTMP_BUILD_LOCKS; [ -n "$S" ] || return 0
 for i in $(seq 1 600); do for k in 1 2; do if mkdir "$S/lock$k" 2>/dev/null; then got="$S/lock$k"; echo "$name" > "$got/who"; return 0; fi
  [ -n "$(find "$S/lock$k" -maxdepth 0 -mmin +8 2>/dev/null)" ] && rm -rf "$S/lock$k"; done; sleep 2; done
 echo "нет свободного места для сборки"; exit 1; }
leave_turn(){ [ -n "$got" ] && rm -rf "$got"; got=; }
trap leave_turn EXIT

build(){ nice dotnet build "$1" -c Release -p:GameLine=$line -p:MpSkipDeploy=true --nologo -v q > "$logs/build_$line.log" 2>&1 && return 0
 echo "$line: не собрался $1"; grep -aE "error" "$logs/build_$line.log" | sort -u | cut -c1-260 | head -40; return 1; }

check(){ line=$1; dir=; [ "$line" = 0.89 ] && dir=0.89/
 build src/VoxelTycoonMP.csproj && build patchtest/PatchTest.csproj || return 1
 rc=0; log=$PWD/$logs/patchtest_$line.log
 (cd patchtest && nice dotnet bin/${dir}Release/net8.0/PatchTest.dll --all) > "$log" 2>&1 || rc=1
 echo "$line: patchtest rc=$rc pass=$(grep -ac PASS "$log")"; grep -aE '^ *FAIL|EXCEPTION|=== (ALL|FAILED)' "$log" | cut -c1-300 | head -60
 [ -n "$quick" ] && return $rc
 build protocoltest/ProtocolTest.csproj || return 1
 exe=protocoltest/bin/${dir}Release/net8.0/ProtocolTest.exe
 $exe host $port > "$logs/protocol_host_$line.log" 2>&1 & h=$!; sleep 2
 $exe client $port > "$logs/protocol_client_$line.log" 2>&1; c=$?; wait $h; h=$?
 echo "$line: protocoltest host=$h client=$c"; [ $h = 0 ] && [ $c = 0 ] || rc=1
 return $rc; }

for l in $lines; do take_turn; check $l || { bad=1; echo "$l: ПРОВАЛ"; }; leave_turn; done
[ $bad = 0 ] && echo "ОБЕ ЛИНИИ: OK ($lines)" || echo "ПРОВЕРКА НЕ ПРОЙДЕНА"
exit $bad
