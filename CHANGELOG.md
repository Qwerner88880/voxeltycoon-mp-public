# Changelog

## 2026-12-21 — v206

**v205 затронут находками VT205-01…VT205-28 и заменяется v206.**
Единый security-релиз по независимому аудиту v205; протокол 37 без изменений.
Все High/Medium (VT205-01…18) и большинство Low исправлены; для Low 21/26/28
остатки явно зафиксированы в `docs/SECURITY_REVIEW_V205_TRIAGE.md`.

- **VT205-01/02 (High, identity):** передаваемые гостю снимки мира больше не
  содержат сырых `PlayerIdentityGuid` (`TransferPrivacy` + фильтр собственной
  привязки); все send-пути fail-closed без санитизированной копии. Hello больше
  не регистрирует поток/ростер и не снимает Recovering-слот до завершения
  Steam-аутентификации/whitelist/capacity; регистрация только в
  `AdmitHostPeer`; Hello throttle по peer/IP/SteamId.
- **VT205-03/04 (High, tracks/removal):** mismatch-standing сегменты проходят
  ownership/parent/journal preflight; вложенный `TrackBuildConfirmed` в
  RemovalAnalysis/Confirm проверяет `Permissions.Tracks`, payload caps,
  `TrackFloodGuard.TryConsumeNested`, `ModeMigration` до применения.
- **VT205-05/14 (High/Medium, replay):** `OpJournal` пишет host-аутентифицированный
  actor header (player/company/nonce/host-local); crash replay не доверяет
  клиентским `CompanyId`/`ActorPlayerId`/`ContractActorGuid`, fail-closed без
  trusted-актора; replay-research проверяет компанию актора, не MainRecord.
- **VT205-06 (High, nonce):** `JoinNonce` привязан к каноническому потоку пира;
  пустой/чужой/неизвестный nonce → fail-closed; `OutcomeQuery`/`OperationSummary`/
  Removal outcomes ключуются по peer+nonce; поздние ACK и client confirmations
  проверяют nonce/ActorPlayerId/kind.
- **VT205-07/08 (High, outbox/relay):** per-peer outbox cap 8 MiB/8192 с
  low-eviction и overload-disconnect; liveness только по принятым валидным
  кадрам admitted-пира; social relay allow-list/8 KiB cap; SNS size-invalid frame
  дропается без разрыва соединения.
- **VT205-09/10/16/18 (Medium, rollback/route/wire):** route edits помечают
  Journal до мутаций, используют tolerant Clean, убраны Rejected после Create,
  отклонённые route операции запрашивают resync; post-mutation catch в
  device/storage/mine/filter/TNT/signal/rail/rename → Failed/partial fail-closed;
  WireSync preflight всех пар, foreign→Rejected без мутаций, unresolved→Defer.
- **VT205-11/12/22 (Medium, journal/copies):** repair сохраняет полный валидный
  префикс и усекает только torn tail; retained-cap вытесняет flushed head без
  остановки журнала; oversized `Reason>1024` отклоняется; TransferCopies
  использует CreateNew и не перезаписывает/не удаляет чужой `_nettx` файл.
- **VT205-13/15/17/24/25:** новый мир сбрасывает весь world-scoped MpMeta;
  Extra refs (депо/станции/конвейеры) валидируются по ownership/type/recipe/caps;
  клиентский WorldSeq обнуляется/перештамповывается хостом; planned object keys
  bump для Applied/deferred; имена Route/Vehicle/LocationName ограничиваются и
  санитизируются (`NetText`).
- **Low 19/20/23/27 частично/полностью:** LogShare не шумит обратной петлёй;
  `DisableShareAndClear` при ResetToSolo/reset; SaveRequest throttle 30с;
  AutoDiscovery caps. Остатки 21 (имена ростера/DisplayName не редактируются),
  26 (Steam-карты/закрытие socket) и 28 (логи до permission/rate-limit) явно
  приняты и перечислены в triage.

Независимый статический retest `1543a47`: все VT205-01…18 `исправлено`,
новых R-находок нет. Live-прогоны v206 и `verify_all` — см.
`docs/livetest/20261221-v206-gate.md`.

## 2026-12-21 — v205

**v204 затронут W-01 и заменяется v205.** Протокол 37 без изменений.
Security-релиз по независимому проходу v204 (см. `docs/SECURITY_REVIEW_V204_TRIAGE.md`):

- W-01 (высокая, T-13): `EndHosting(worldSwitch:false)` в том же мире больше не
  сбрасывает монотонные `OperationStreams` (`PlayerId`/`WorldSeq`): добавлен
  `preserveWorldIdentity`, очищаются только потоки/пиры. Полный `worldSwitch:true`
  и новый мир по-прежнему вызывают `OnWorldStarted` и полный согласованный сброс.
  Устранён повтор `(PlayerId<<40)|OpSeq`, позволявший бесплатно строить после
  stop-sharing → rehost. Добавлены регрессии `--session-reset`.
- W-02: endpoint-логи TCP переведены на `MpLog.Dbg` (не шарятся); `RedactSharedText`
  дополнительно маскирует IPv4/IPv6-endpoint-ы и IPv4-mapped.
- W-03: `MpLog.DisableShareAndClear()` гасит `ShareEnabled` и очищает `ShareQueue`
  при выключении `ShareLogs` и в `ResetStaticSessionState` (leave/EndHosting);
  старые строки не уходят после повторного согласия.
- W-04: входящий `LogShare` канонизирует источник по фактическому peer
  (`host` / `guest-<peerKey>`), а не по `msg.LogFrom`; `HistoryLabel` принимается
  только при `LiveTest.Active`. `CleanSource` остаётся только защитой от инъекции.

## 2026-12-21 — v204

Безопасность путей сейвов (T-11), тесты T-8/T-9 и приватность общих логов
(T-12/T-19). Протокол 37 без изменений.

- T-11: host-side `SaveRequest` разрешает filename только каноническим путём внутри
  `SavesDirectory`; каждый существующий компонент проверяется на reparse point
  (symlink/junction), недоступный компонент — fail-closed. Новый `--save-path`.
  Остатки: TOCTOU и права Windows.
- T-9: `--input-fuzz` расширен реальными SaveSync-путями — GZip decompression-bomb
  упирается в лимит распаковки, случайные бинарные/JSON-кадры не роняют pump;
  внутренние исключения больше не маскируются как ожидаемый отказ.
- T-8: `OpJournal.LoadDiskEntriesAfter` проверяется на монотонный seq, дубликаты,
  битый payload и resume строго после savedSeq. MAC/HMAC нет — принятый риск A-2.
- T-12/T-19: `ShareLogs` теперь opt-in (по умолчанию false), схема настроек 5
  сбрасывает старое сохранённое `true`; включение — только через подтверждение
  в UI. Пути, UNC/home и 17+‑значные ID редактируются до записи/отправки, метка
  отправителя — стабильная `host`/`guest`; при `ShareLogs=false` общий файл
  не пишется и лог не отправляется. LiveTest.Active — тестовый bypass.
  Остатки: пути с пробелами маскируются частично; имена из ростера/DisplayName
  не маскируются.

## 2026-12-21 — v203

Изоляция сессий, pump-handoff и rollback/taint после v202. Протокол 37 без изменений.

- T-13: инвентаризация всех 830 имён `static_state_baseline.txt`
  (`docs/SESSION_STATE_ISOLATION.md`); `PlayerRegistry.Clear`, `HostPeerRegistry.Clear`
  и `OperationStreams.OnWorldStarted` теперь входят в общий `ResetStaticSessionState`,
  а `--session-reset` проверяет реестры, потоки и SharedState-слоты после фактического сброса.
- T-14: новый `--pump-handoff` — порядок `Inbox → ParkedHead → main`, граница 10000
  сообщений, независимость JSON/бинарной очередей, replay overflow. Добавлены счётчики
  `ParkOverflowCount`/`ParkBudgetDropCount`/`ParkHandoffCount` в диагностику; `verdict.py`
  валит прогон по `PARK-OVERFLOW`/`PARK-BUDGET`/`REPLAY-OVERFLOW`.
- T-7: `MutationJournal.NoteBuiltVehicle` откатывает созданную машину, а
  `TryPurchaseVehicleForClient`/`TryEditVehicleForClient` больше не возвращают `Rejected`
  после мутации; добавлен тестовый seam `AfterVehicleCreated`, живой Test A через
  `VehiclePurchaseIntent` подтвердил успешный rollback без taint. T-7 закрыт с остатками
  (частичная инверсия `NoteRemovedBuilding`, fail-closed taint, Test B только семантически);
  см. `docs/ROLLBACK_COVERAGE.md` и `THREAT_MODEL.md`.

## 2026-12-21 — v202

Финальные остатки retest v201 (v200/v201 tags не меняются):

- S-01: унаследованный/раздутый `.opsjournal` >64 МиБ отбрасывается до открытия
  (`RejectOversizedJournalForLoad` в `LoadTailFromDiskLocked` и `LoadDiskEntriesAfter`);
  crash-replay не читает legacy-файл произвольного размера, новый файл ограничен диском 64 МиБ.
- S-07: после Steam-ticket `Bind` поток перепривязывается к подтверждённому SteamId
  и закреплённому GUID (`OperationStreams.RebindOwner`), устраняя расхождение
  pre-auth owner GUID у TCP-тикета с уже существующей привязкой SteamId.

## 2026-12-21 — v201

Дополнение к v200 по точечному retest независимого security-прохода (v200 не менялся):

- S-01 (остаток диска/загрузки): `.opsjournal` ограничен 64 МиБ между сбросами/усечениями;
  при превышении файл признаётся недостоверным и сбрасывается. Загрузка хвоста идёт
  потоково с удержанием только ограниченного хвоста, а не всего старого файла в памяти.
- S-07 (наблюдение retest): пустой/невалидный `PlayerIdentityGuid` заменяется одним
  каноническим GUID ещё в `SanitizeHelloFields`; ростер/поток и `AssignCompanyOnJoin`
  больше не получают два разных случайных GUID.
- S-02…S-06 в v200 подтверждены retest; S-05 остаётся гипотезой, снятой привязкой
  владельца потока (S-04), и требует live-проверки при будущих изменениях.

## 2026-12-21 — v200

**v199 содержит известные проблемы безопасности — используйте v200.** Протокол 37 без изменений.

- S-01: журнал применённых операций ограничен по объёму (`_retainedChars`),
  учитывает эвикцию/загрузку с диска и сбрасывается при превышении.
- S-02: replay-очередь входа получила байтовый лимит (`ReplayBytes`), overflow
  очищает backlog и отключает пира для свежего baseline.
- S-03: в coop `ReplacementSettingsIntent` с непустым `CompanyGuid` отклоняется;
  per-company политики не создаются из произвольного GUID, ключи/число политик ограничены.
- S-04: поток операций привязан к подтверждённой личности (SteamId/канонический GUID);
  чужой `JoinNonce` не возобновляет чужой поток и не дублирует `PlayerId`.
- S-05: гипотеза обхода `PersonalAuthorshipOnly` через дубликат `PlayerId` снята
  исправлением S-04; отдельный live-PoC/retest остаётся в triage.
- S-06: `JoinNonce` ограничен по длине, осиротевшие потоки очищаются при rejoin,
  dedup и recovery-expiry.
- S-07: `Hello.PlayerName` санитизируется до 64 символов, `PlayerIdentityGuid`
  принимается только как канонический GUID, nonce/attempt ограничены.
- T-4/T-5: явное предупреждение и подтверждение при LAN-хостинге/входе; LAN/TCP —
  принятый риск только для доверенной сети (A-3).
- Живой прогон v200: обычный `late5-gate` и reconnect/recovery с повторным входом
  и новым nonce — см. `docs/livetest/20261221-v200-gate.md`.

## 2026-12-21 — v199

- Защита хоста от перегрузки: входящие JSON/rate-limits, throttle для тяжёлых запросов
  (`RemovalAnalysis` 10с / `RemovalConfirm` 5с, адресная статистика с token-bucket burst8,
  `OutcomeQuery`, `Ping`/`PingProbeEcho`, `BuildGhost`, `TerrainTrimFailed`,
  `PlayerLeaving` и др.), array/string caps для terrain, electrification, путей и вложенных
  DTO-массивов; добавлен детерминированный `input-fuzz`.
- Снос: анализ и подтверждение ограничены по частоте с отдельной причиной
  `removal_rate_limited`; Stats-запросы окон не теряются при открытии нескольких окон.
- Deferred-команды: квота 16 на пира и общие ворота payload/`WorldInstanceId`/permission
  на deferred-повторе.
- Сессии: полнее сброс статического состояния и `SharedState`; входящий rate-limit
  переживает реконнект.
- UI: новое окно Contracts (города, предприятия, занятость), быстрая миникарта при
  постройке, светлые карточки подписей чужих превью.
- Separate mode и migration: исправления checkpoint/Continue и мира без слота.
- Проверки: hosted static, `THREAT_MODEL.md`, `PERMISSION_MATRIX.md`, инвентаризация
  клиентских запросов; живой прогон v199 (`late5`) — ПРОЙДЕН. Протокол 37 без изменений.

## 2026-12-18 — v198

- HUD: верхняя строка теперь одна светлая капсула с иконками у `Multiplayer` и `Chat`;
  `Host` остаётся статусом с зелёной точкой и шевроном. Ряд не перекрывает мини-карту.
- HUD: добавлена быстрая кнопка `Multiplayer` - открывает список игроков одним кликом.
- Исправлено: `Settings` и `Copy code` в раскрытой карточке HUD снова нажимаются по всей
  ширине - раньше клики перехватывала мини-карта. Пока карточка раскрыта или открыты
  настройки, мини-карта скрывается.
- Исправлено: кнопка «Открыть папку логов» теперь запускает Проводник на Windows.
- Исправлено: переключатель `Multiplayer (Local)` в главном меню снова применяет патч
  загрузчика модов.
- Проверка обновлений: плашка «Доступна новая версия» теперь показывается и в окне
  `Multiplayer` - со ссылкой на Steam Workshop.
- Мини-карта: тёплое светлое кольцо, мягкая тень, тонкий контур и подписи городов на
  светлых плашках.

## 2026-12-18 — v197 (release)

- Release-сборка v197 (протокол 37): обфускация, срок действия и anti-tamper по релизному
  конвейеру.
- Исправлено: мод `Multiplayer (Local)` теперь выключается по одному в списке модов.
- Проверка обновлений: фоновая сверка с `version.json` на GitHub, уведомление о новой версии
  и ручная проверка в «Диагностике».
- Чат: в HUD возвращён счётчик непрочитанных сообщений; кнопка открывает чат.
- Месторождение: «на складе» показывает суммарный остаток ресурса на складах компании.
- Подтверждение сноса: показываются имена и сводка удаляемых объектов.
- Светлый стиль мировых оверлеев: курсор, метка «посмотри сюда» и индикаторы действий.
- Публичная Release-сборка: возвращены релизные скрипты и инструкция в `docs/RELEASE.md`,
  закреплена версия Obfuscar 2.2.50.

## 2026-12-18 — v196 (публичная бета)

- Переработан интерфейс: главное меню мультиплеера, настройки, окно комнаты, HUD с раскрываемой
  карточкой команды, чат, окно месторождения, подтверждения и уведомления.
- HUD: светлая карточка команды, Steam-аватары, цветные статусы, кнопки копирования кода и настроек.
- «Сохранение»: плавная полоса автосохранения, компактные переключатели, подтверждение смены
  режима, список допуска (Access) теперь хранится отдельно для каждого мира.
- «Права»: новая вёрстка с секциями и компактными переключателями.
- Месторождения: кнопка показа зоны запрета рисует её на несколько секунд и отводит окно в сторону.
- Чат: строки выровнены, окно перенесено в правый нижний угол.
- Летопись: локальные постройки хоста теперь записываются и рассылаются гостям.
- Футер владения: выровнены размеры текста и иконок у компании и автора.
- Добавлен полный набор автоматических проверок и живой стенд для разработки.

## Ранее

- Сетевая синхронизация мира, SaveSync, Steam P2P и LAN-вход.
- Раздельные предприятия: свои деньги, исследования, лицензии регионов, месторождения и контракты.
- Права гостей, Access-лист, моды, чат, курсоры, карта, летопись.
- Протокол 37, версия сборки v196.
