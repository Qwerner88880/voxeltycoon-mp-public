# Независимый security/correctness-проход v205: triage

Срез: тег `v205` (`795b755…`, протокол 37), артефакт 878 517 байт, SHA `c0f23456…` (отчёт аудитора — `audit-v205-report.md`). Проверялся только статический снимок; runtime-PoC/`verify_all` аудитором не запускались.

Статус: находки приняты в работу параллельными группами; исправления собираются в один security-релиз `v206` (v205 затронут и заменяется; теги/ассеты v205 не менять).

| ID | Severity | Finding | Fix group | Status |
|---|---|---|---|---|
| VT205-01 | High | Передаваемый гостю сейв раскрывает реальные `PlayerIdentityGuid` всех игроков; захват компании/личности в non-Steam/LAN-мире | identity | исправлено (статически/тестами): TransferPrivacy sanitized snapshot, fail-closed sends, client own-only filter; live Steam join не запускался |
| VT205-02 | High | Регистрация потока/ростера и снятие `Recovering`-слота происходят до завершения Steam-аутентификации; pre-auth DoS и усиление VT205-01 | identity | исправлено (тесты): Pending/Failed Hello не регистрирует поток/ростер/dedup; admission только после auth+whitelist; Hello throttle; live не запускался |
| VT205-03 | High | `TrackBuildConfirmed` сносит несовпадающий чужой/встроенный путь через `RemoveMismatchedSegment` без ownership, `Parent`- и journal-проверки | tracks | исправлено (тесты/patchtest): mismatch-standing preflight ownership/parent/journal; live world mismatch не запускался |
| VT205-04 | High | `RemovalAnalysisRequest`/`RemovalConfirm` с правом `Demolish` применяют вложенный `TrackBuildConfirmed` без права `Tracks`, обходя caps, `TrackFloodGuard` и `ModeMigration.MutationsBlocked`; плюс управляемый DoS | tracks | исправлено (тесты --track-guards): nested payload permission/caps/flood/mode guard до apply; live не запускался |
| VT205-05 | High | Краш-реплей восстанавливает актора/плательщика из непроверенных клиентских `CompanyId`/`ContractActorGuid`/`Vehicle.CompanyId`/`JoinNonce`; cross-company списания, владение и неустойки после рестарта | replay-actor | исправлено (тесты --replay-actor): trusted actor header в OpJournal, replay fail-closed без MainRecord; старые журналы без header fail-closed; live crash/replay не запускался |
| VT205-06 | High | Публичный и непроверяемый `JoinNonce` позволяет подделать подтверждение чужой pending-команды (она становится `Applied` до реального ack) и читать чужой `OperationSummary` | nonce | исправлено (тесты --nonce-binding): canonical peer nonce, Resolve fail-closed, Outcome/OperationSummary/RemovalStore peer-bound, late ack/confirmation checks; live не запускался |
| VT205-07 | High | Неограниченные High/Low Outbox-очереди на медленного гостя → OOM/зависание хоста при поддержании liveness | outbox | исправлено (тесты --outbox-security): 8 MiB/8192 per-peer cap, low drop/overload disconnect, strict liveness; live slow-reader не запускался |
| VT205-08 | High | `LookHere`/`CameraPosition`/`PlayerLeaving` relay пересылает все поля исходного `NetMessage`; кадр >512 КБ вызывает `k_EResultInvalidParam` и `DisconnectPeer` всех Steam-клиентов | outbox | исправлено (тесты): social relay allow-list + 8KiB cap, SNS size-invalid frame drop без disconnect; live SNS не запускался |
| VT205-09 | High | `RouteEditSync` не ведёт `MutationJournal`; известное исключение `Schedule.Clean` приводит к частичному изменению расписания хоста, `Rollback()==true`, ack Rejected и отсутствию записи в `OpJournal`/`MpTaint` | rollback | исправлено (тесты --rollback-notes): NoteUncovered до route mutations, tolerant Clean, no Rejected после Create, resync; live fault injection нет |
| VT205-10 | Medium | Исключения после мутации в device/storage/mine/filter/swap/link/replacement и отсутствие `NoteUncovered` в TNT/Signal/RailElectrification/Rename превращаются в `Rejected`/ложный откат | rollback | исправлено (тесты --rollback-notes): NoteUncovered/Fail после mutation для device/storage/TNT/signal/rail/rename; taint fail-closed; live fault injection нет |
| VT205-11 | Medium | `RepairJournalFile` переписывает журнал усечённым LRU-кольцом; при >4096 записей и оборванном хвосте теряются все ранние операции после сейва, replay отклоняется | journal | исправлено (тесты --journal-repair): torn-tail truncation сохраняет полный префикс, ring/repair покрыт 5000+; запуск на реальном краше не проверялся |
| VT205-12 | Medium | Гость может переполнить `_retainedChars` OpJournal большими неиспользуемыми строками и навсегда отключить краш-журнал (`ResetWorld`) | journal | исправлено (тесты --journal-repair): flushed-head eviction по retained cap вместо ResetWorld; Reason>1024 rejected; unflushed burst fallback остаётся |
| VT205-13 | Medium | Новый мир без файла меты наследует `CurrentWhitelist` предыдущего/resume-мира (вплоть до `Enabled=false`) | misc | исправлено (тесты --misc-v205): сброс всего world-scoped MpMeta на новом мире; убран side-effect settings |
| VT205-14 | Medium | Краш-реплей `DeviceRecipeIntent` проверяет исследование по компании хоста (`MainRecord`), а не по компании актора | replay-actor | исправлено (тесты --replay-actor): research-компания из trusted actor header, fail-closed без неё; live Device/Research не запускался |
| VT205-15 | Medium | `BuildIntent.Extra`: `StationPlatforms.Stop1/Stop2/Tracks`, `DepotSpawn/DepotDespawn`, `ConveyorSpawnConnections` не проверяются на владение/вид/соответствие рецепту | misc | исправлено (тесты --misc-v205): Extra-ref ownership/type/recipe/cap validation до ApplyExtra; live build не запускался |
| VT205-16 | Medium | `WireSyncMsg` применяет пары по одной; при первой своей и второй чужой паре провод остаётся только у хоста, ack Rejected, rollback не запускается | rollback | исправлено (тесты): WireSync preflight всех пар, foreign→Rejected без мутаций, unresolved→Defer; live не запускался |
| VT205-17 | Medium | `TrackBuildConfirmed` рассылает клиентский `WorldSeq` всем: `long.MaxValue` отравляет `ClientWorldSeq` и `LastTouchedByWorldSeq` у всех клиентов | misc | исправлено (тесты): ClearClientWorldSeq/WrapCommand/Begin/Track apply; host restamp; client acceptance huge seq от buggy host не clamp |
| VT205-18 | Medium | Отклонённый `RouteEditIntent` не откатывает оптимистичную локальную правку расписания и не запрашивает ресинк | rollback | исправлено (тесты): rejected RouteEdit/Unlink очищает dirty и шлёт resync; best-effort, live UI не проверялся |
| VT205-19 | Medium | Петля `LogShare` при `ShareLogs=true` у обоих сторон: `RX LogShare` сам попадает в ShareQueue и отправляется обратно | outbox | исправлено (тесты --outbox-security): LogShare LogShare IsNoisy/Dbg, обратной петли нет |
| VT205-20 | Medium | Выход клиента через игровое меню / ReloadGame / `Tainted` не очищает `ShareEnabled` и `ShareQueue`; старые логи уходят в следующую сессию | outbox | исправлено (тесты): DisableShareAndClear в ResetToSolo покрывает Tainted/ReloadGame/меню; live не запускался |
| VT205-21 | Low | Redaction обходится для `who=s<SteamID>`/`who=i<IP>` и части путей/имён/GUID. | outbox | частично исправлено: redaction who=s/i, путей с пробелами, /Users, %USERPROFILE%, GUID; имена ростера всё ещё не маскируются |
| VT205-22 | Low | `TransferCopies.Create` перезаписывает существующий пользовательский `<slot>_nettx<N>.sav` и затем удаляет его. | journal | исправлено (тесты --journal-repair): CreateNew/retry имён, не перезаписывает и не удаляет чужой _nettx файл |
| VT205-23 | Low | `SaveRequest`/`SaveFile` не имеют `HostRequestThrottle`; повторный `SaveRequest`/`TransferAbort`/`Hello` заставляет хоста многократно читать, хешировать и сжимать сейв. | outbox | исправлено (тесты --outbox-security): HostRequestThrottle.SaveRequest 30s; live load не проверялся |
| VT205-24 | Low | `ObjectVersions` для `TrackBuildConfirmed`/`DemolishConfirmed`/`TNTIntent`/`VehiclePurchaseIntent` не бампит запланированные ключи (`NeedsRefresh` мёртв). | misc | исправлено (тесты --misc-v205): planned keys bumped as actual для Applied/deferred; live NeesRefresh не проверялся |
| VT205-25 | Low | Имена в `BuildIntent.Extra.LocationName`, `RouteEditIntent.Route.Name`, `VehiclePurchaseIntent.Vehicle.Name` не ограничены (до ~МБ) и не sanitize. | misc | исправлено (тесты --misc-v205): NetText cap/sanitize имён Build/Route/Vehicle + snapshots; live UI не проверялся |
| VT205-26 | Low | Отзыв из whitelist не мгновенный (~1.65 с) + `_admittedPeers`/Steam-состояние не сбрасываются на EndHosting. | outbox | частично исправлено: ClearAdmitted на reset и ForgetPeer до async disconnect; SteamAuth/SteamIdentityRegistry maps и фактическое закрытие socket остаются |
| VT205-27 | Low | `AutoDiscovery` не ограничивает `_peers`/`SessionId` из UDP; LAN-flood → память/UI-кнопки. | outbox | исправлено (source-level/тесты): AutoDiscovery caps datagram/SessionId/peers; UDP runtime не запускался |
| VT205-28 | Low | `NetTrace`/`MpLog` пишут неограниченные сетевые строки до sanitize/капов; terminal/log injection и log-flood. | outbox | частично исправлено: NetTrace 512-char sanitize и MpLog 4096 cap; лог до direction/permission и rate-limit protocol errors остаются |

## Приоритеты

**P0:** VT205-01, 02 (identity/GUID/pre-auth), 03 (RemoveMismatchedSegment ownership), 04 (nested TrackBuildConfirmed bypass), 05 (replay actor/company), 06 (nonce forgery).

**P1:** VT205-07/08 (outbox/relay), 09/10/16/18 (rollback/taint/route), 11/12 (journal), 13/14/15/17 (whitelist/research/Extra/WorldSeq).

**P2:** VT205-19…28 — medium/low; после P0/P1 отдельно решить, что фикс, а что функциональный баг/принятый остаток.

## Процесс

Не выпускать v206 после отдельных фиксов: v205 содержит все находки; один релиз после закрытия как минимум всех подтверждённых High, затем независимый retest дельты и только после этого тег/артефакт v206.

## Итог интегрированного фикса

Все 28 находок получили исправление либо явно зафиксированный остаток (см. таблицу). Интегрированная ветка `fix/vt205-security-bundle` собрала 8 параллельных групп; `tools\verify_all.cmd` зелёный: 37 наборов + ядро, protocoltest, audit gate. V205 по-прежнему затронут и заменяется одним релизом v206; до релиза нужен независимый retest дельты v205→v206 и, где возможно, live-проверки (особенно identity/Hello, replay, Nested removal, outbox/SNS, route rollback, journal crash).

## Независимый static retest v205 → v206-кандидат

Проверен замороженный снимок `security-retest-v205-fixes` (ветка
`fix/vt205-security-bundle`, коммит `1543a47`, база v205 `795b755`).
Сборка/тесты/live ревьюером не запускались.

- **VT205-01…18 (все High/Medium) — `исправлено`** по коду; новых
  подтверждённых обходов/регрессий R-xx не найдено.
- **VT205-19, 20, 22, 23, 24, 25, 27 — исправлено.**
- **VT205-21, 26, 28 — частично**, ровно как принятые Low-остатки:
  имена ростера/DisplayName не маскируются; SteamAuth/SteamIdentityRegistry
  карты и фактическое закрытие socket не очищаются; протокольные логи до
  direction/permission-cap без отдельного rate-limit.
- Блокирующих замечаний для влития/подготовки v206 по этой дельте нет.
  Остаются только уже перечисленные live-проверки (identity/Hello, replay,
  nested removal, outbox/SNS slow-reader, route rollback, journal torn-tail,
  ResetToSolo/DisableShare) и принятые Low-остатки.
