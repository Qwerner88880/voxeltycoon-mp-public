# T-7 live fault-injection Test A: 2026-12-21

Итоговый зелёный прогон: `_livetest/20261221-105841-x8-lag40-pair`, сценарий
`tools/livetest/scenarios/fault_vehicle_purchase.txt`, v202 test build
(`MpLiveTest=true`), мир `imkizygiv45.cloud.sav`.

Финальный вердикт: **ПРОЙДЕН** (`ИТОГ: ПРОЙДЕН`, `ВЕРДИКТ: ПРОЙДЕН`); оба
`buy_vehicle` guest-шага приняты оракулом: `ok id=3`, `ok id=4` —
«гость отправил реальный intent; хост-свидетельств: 1`.

Сценарий: host `build_depot` (t=60) → host `arm_vehicle_throw_once` (t=90) →
guest `buy_vehicle` (t=110) → guest `buy_vehicle` (t=150).
`AfterVehicleCreated` после `CreateVehicle/NoteBuiltVehicle` один раз бросил
`InvalidOperationException: livetest: injected after CreateVehicle`.

Лог хоста:

```text
09:59:10.799  TAINTED: world started, active=False locked=False
10:02:08.174  ERROR TryPurchaseVehicleForClient failed: livetest: injected after CreateVehicle
10:02:08.175  OPSTREAM op seq=17 (VehiclePurchaseIntent) PARTIAL apply (state published, seq kept): purchase_partial
10:02:08.176  MUTATION-JOURNAL rollback OK: 1 inverse(s) applied
10:02:08.176  OPSTREAM op seq=17 rolled back — honest failure, nothing published
10:02:48.157  OP op=18 VehiclePurchaseIntent APPLIED
```

Это подтверждает Test A: handler вернул Failed после первой журнальной записи,
`KindRemoveCreatedVehicle` успешно откатил созданную машину, taint не взведён,
следующий `VehiclePurchaseIntent` применён.

Оракул LIVETEST теперь принимает guest `buy_vehicle` по host-свидетельствам
`VehiclePurchaseIntent APPLIED/rolled back`; ожидаемая инъекция не пишет
stacktrace в Player.log. Test B (неполный rollback) проверяется семантически в
`patchtest --rollback-taint`: `MpTaint.Active`/`CommandsBlocked`,
`ShouldRunDeferredRetry` false, после `Reset` снова разрешён.
