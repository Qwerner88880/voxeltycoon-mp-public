#!/bin/bash
# Запуск двухпроцессного протокольного теста мода.
cd "$(dirname "$0")" || exit 1
PORT="${1:-25599}"
./bin/Release/net8.0/ProtocolTest.exe host "$PORT" > /tmp/vtmp_host.log 2>&1 &
HOST_PID=$!
sleep 1
./bin/Release/net8.0/ProtocolTest.exe client "$PORT" > /tmp/vtmp_client.log 2>&1 &
CLIENT_PID=$!
wait "$HOST_PID"; HOST_RC=$?
wait "$CLIENT_PID"; CLIENT_RC=$?
echo "=== HOST SIDE ==="; cat /tmp/vtmp_host.log
echo "=== CLIENT SIDE ==="; cat /tmp/vtmp_client.log
if [ "$HOST_RC" -eq 0 ] && [ "$CLIENT_RC" -eq 0 ]; then
  echo "=== PROTOCOL TEST: ALL PASSED ==="
  exit 0
fi
echo "=== PROTOCOL TEST FAILED (host=$HOST_RC client=$CLIENT_RC) ==="
exit 1
