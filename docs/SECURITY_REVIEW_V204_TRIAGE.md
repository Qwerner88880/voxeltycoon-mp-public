# Независимый security-проход v204: triage

Независимый статический проход выполнен по замороженному снимку v204
(`E:\steam\steamapps\common\VoxelTycoon\mp_poc_work\security-audit-v204`,
тег `v204`, `80b3ed6`, протокол 37). Сборка, тесты, сеть и живые PoC не
запускались; SHA из AUDIT_ARTIFACTS не перепроверялись. Проход покрывал дельту
v202→v204; предыдущий независимый retest покрывал только v199–v202.

## Находки (пока НЕ исправлены)

| ID | Серьёзность | Кратко | Доказательство / последствие | Направление фикса |
|---|---|---|---|---|
| W-01 | **высокая** | `EndHosting` в том же мире вызывает `ResetStaticSessionState → OperationStreams.OnWorldStarted` (сброс `PlayerId=1`, `WorldSeq=0`), но `EconomyRouter.RecentIds` не очищается | После stop-sharing → снова hosting первый гость снова PlayerId 1; повторный `OpSeq` даёт уже занятый ledger event-id; `ChargeHost`/`ChargeHostForRemoteBuild` после мутации получают `EconomyRouter.Post == false` и не списывают деньги. `TrackSync.cs:1360–1369`, `ModEntry.BuildApply.cs:1329–1337`; `ModEntry.ClientSession.cs:194–258`, `ModEntry.Hosting.cs:296–312`, `OperationStreams.cs:75–86` | Не сбрасывать OperationStreams при EndHosting в том же мире, либо сбрасывать/пересинхронизировать всю связанную тройку EconomyRouter + PlayerId + WorldSeq/OpJournal/BaseWorldSeq. Нужен регресс host stop/start sharing в том же мире с повтором OpSeq |
| W-02 | средняя/низкая | redaction не маскирует IPv4/IPv6 и endpoint-ы | `NetSession.Peers.cs:886–890` пишет `Accepted incoming connection from {RemoteEndPoint}` как Info; `MpLog.RedactSharedText` (`MpLog.cs:300–318`) не трогает IP; при ShareLogs строка попадает в очередь и BroadcastLow всем (`ModEntry.Update.cs:478–507`). Гость узнаёт TCP-адрес другого гостя | Redact IPv4/IPv6/[::1]:port до очереди или понизить endpoint-логи до неотправляемого уровня; тест redaction IP |
| W-03 | низкая–средняя | после выключения ShareLogs / выхода `ShareEnabled` и очередь остаются активны; старые строки уходят при следующем include | `ShareEnabled` пишется только в TickLogShare (`ModEntry.Update.cs:478–485`), при выходе OnUpdate до него не доходит; выключение в MpSettingsWindow меняет только MpSettings.Data; `MpLog.WriteFile` кладёт строки в `ShareQueue` по одному ShareEnabled. TakeShareLines дренирует старую очередь после повторного включения | Выключение/leave → сразу ShareEnabled=false и очистить ShareQueue; не копить строки без consent. Регресс enable→leave→disable→logs→enable |
| W-04 | низкая | входящий `LogShare.LogFrom` не нормализуется | `ModEntry.Handlers.Social.cs:68–93` передаёт msg.LogFrom в AppendShared; CleanSource только чистит управляющие символы/длину; гость может подписаться `host (me)` и подделать источник в общем файле | На хосте/клиенте канонизировать метку по роли/транспорту (`host`/`guest`/`peer:<key>`), не принимать произвольный LogFrom; allowlist в AppendShared |

## Принятые остатки

- T-7: `NoteRemovedBuilding` — частичная инверсия; непокрытые post-mutation ветки ведут в fail-closed taint, живой Test B и все такие ветки не проверялись. `NoteBuiltVehicle`/`KindRemoveCreatedVehicle` согласованы с журналом; нового обхода не найдено.
- T-8: MAC/HMAC у `.opsjournal`/`.mpmeta.json` отсутствует — принятый риск A-2.
- T-9: fuzz не исчерпывает парсер сейвов/заголовков/чанков.
- T-11: traversal/reparse-защита для простого имени `SaveRequest` выглядит корректной; TOCTOU, права Windows, пути с пробелами/иными формами и полный аудит Send/Receive остаются.
- T-12/T-19: пути с пробелами маскируются частично, имена/DisplayName не маскируются; W-02–W-04 — отдельные, не входившие в прежние остатки находки.
- T-13/T-14: базовый pump-handoff согласован; T-13 не закрыт из-за W-01.

## Статус исправлений W-01…W-04 (v205-кандидат, до независимого retest)

- **W-01 — исправлено в рабочей копии.** `ResetStaticSessionState(bool preserveWorldIdentity=false)`:
  `EndHosting(worldSwitch:false)` передаёт `preserveWorldIdentity: true`, новый
  `OperationStreams.ClearSessionPeersPreservingIdentity()` очищает потоки/пиров, но
  сохраняет монотонные `_nextPlayerId`/`_worldSeq`; полный путь (`worldSwitch:true`,
  Leave/disconnect/новый мир) по-прежнему вызывает `OnWorldStarted()` и сбрасывает
  identity. `--session-reset` проверяет: same-world stop очищает потоки, сохраняет
  WorldSeq и следующий PlayerId; полный reset обнуляет их и начинает PlayerId с 1;
  source-level проверяет `EndHosting` → `preserveWorldIdentity: !worldSwitch`.
  **Ограничение:** полный end-to-end stop-sharing → rehost с реальным списанием денег
  и дедупом нового event-id в живом мире не запускался; нужен независимый retest.
- **W-02 — исправлено в рабочей копии.** `Accepted incoming connection from ...` и
  `too many pending TCP connections from ...` переведены с Info на `MpLog.Dbg`;
  `RedactSharedText` дополнительно маскирует IPv4/IPv6-endpoint (`IPv4:port`,
  `[IPv6]:port`, IPv4-mapped). Тест redaction проходит.
- **W-03 — исправлено в рабочей копии.** Добавлен `MpLog.DisableShareAndClear()`:
  `ShareEnabled=false` + дренаж `ShareQueue`. Вызывается при выключении ShareLogs
  в настройках и в `ResetStaticSessionState` (leave/EndHosting/disconnect), так что
  старые строки не уходят после повторного согласия. Тесты очереди проходят.
- **W-04 — исправлено в рабочей копии.** Входящий `LogShare` больше не использует
  `msg.LogFrom` как источник: `senderPeerKey == 0 ? "host" : "guest-" + senderPeerKey`;
  `HistoryLabel` принимается только при `LiveTest.Active && msg.LogFrom == HistoryLabel`;
  в `AppendShared` идёт канонический источник. Source-level тест проходит.

`--session-reset`, `--input-fuzz` и `verify_all` (28 наборов + ядро, protocoltest,
audit gate) зелёные.

### Независимый статический retest (снимок `security-retest-v204-fixes`, `e6c281c`)

**W-01, W-02, W-03, W-04 — `исправлено`** по статическому retest; блокирующих
замечаний для влития и подготовки v205 нет. Проверены: разделение
`preserveWorldIdentity`/полного сброса, `ClearSessionPeersPreservingIdentity`,
Dbg endpoint + IP redaction, `DisableShareAndClear`, канонический `LogFrom`.

Остались только динамические проверки: живой stop-sharing → rehost в том же мире
с тем же гостем/повторным `OpSeq` и списанием; endpoint-логи не уходят в shareQueue;
enable→leave/disable→enable не отправляет старые строки; подделка `LogFrom` даёт
`guest-<peerKey>`. Неблокирующие остатки: несжатые compressed IPv6 вне скобок
покрыты не полностью (исходный endpoint теперь Dbg); поток, уже проверивший
`ShareEnabled=true` до выключения, теоретически может успеть поставить строку после
дренажа.
