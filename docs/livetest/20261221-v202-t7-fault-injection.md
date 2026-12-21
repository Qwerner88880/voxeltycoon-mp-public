# T-7 live fault-injection Test A: 2026-12-21

Стенд: `_livetest/20261221-103841-x8-lag40-pair`, сценарий
`tools/livetest/scenarios/fault_vehicle_purchase.txt`, v202 test build
(`MpLiveTest=true`), мир `imkizygiv45.cloud.sav`.

Сценарий: host `build_depot` (t=60) → host `arm_vehicle_throw_once` (t=90) →
guest `buy_vehicle` (t=110) → guest `buy_vehicle` (t=150).
`AfterVehicleCreated` после `CreateVehicle/NoteBuiltVehicle` один раз бросил
`InvalidOperationException: livetest: injected after CreateVehicle`.

Лог хоста:

```text
09:40:56.540  LIVETEST-FAULT: armed after-vehicle hook taint=False
09:42:09.954  ERROR TryPurchaseVehicleForClient failed: System.InvalidOperationException: livetest: injected after CreateVehicle
09:42:09.954  OPSTREAM op seq=17 (VehiclePurchaseIntent) PARTIAL apply (state published, seq kept): purchase_partial
09:42:09.955  MUTATION-JOURNAL inverse 7 #0
09:42:09.957  MUTATION-JOURNAL rollback OK: 1 inverse(s) applied
09:42:09.957  OPSTREAM op seq=17 rolled back — honest failure, nothing published
09:42:49.935  OP op=18 VehiclePurchaseIntent APPLIED
```

Это подтверждает Test A: handler вернул Failed после первой журнальной записи,
`KindRemoveCreatedVehicle` успешно откатил созданную машину, taint не взведён,
следующий `VehiclePurchaseIntent` применён.

Примечание: общий оракул вердикта этого специального сценария дал
`ВЕРДИКТ: ПРОВАЛ (3)` из-за ожиданий протокола LIVETEST для kind `buy_vehicle`
у гостя (`в строке сценария нет name= — без ожидаемого имени суд о
переименовании невозможен`), а не из-за rollback/taint. Для Test A значимы
строки хоста выше; Test B (неполный rollback) проверяется семантически в
`patchtest --rollback-taint`: `MpTaint.Active`/`CommandsBlocked`,
`ShouldRunDeferredRetry` false, после `Reset` снова разрешён.
