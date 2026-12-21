# Независимый security-проход v199: triage и retest v202

Проход выполнен независимым агентом только по замороженному снимку кода
тега `v199` (`74d0d45…`, протокол 37) и разрешённым документам
(`ARCHITECTURE.md`, `THREAT_MODEL.md`, `PROTOCOL.md`,
`docs/HOST_REQUEST_INVENTORY.md`, SHA артефактов). Наши гипотезы и ожидаемые
находки до первого отчёта проверяющему не передавались. Все отчёты и retest
статическими: живых PoC/OOM-измерений и независимой перепроверки SHA внутри
снимка не было; «проверено» ниже означает подтверждённый код-путь.

## Итерации и финальный срез

- **v199 (`74d0d45…`)** — исходный срез независимого прохода; найденные S-01…S-07
  подтверждены, v199 не исправлялся и остаётся помеченным как уязвимый.
- **v200 (`737b17d…`)** — исправлены основные S-01…S-07, LAN/T-4-T-5;
  `late5 -Gate` и reconnect/recovery (убийство гостя, возврат через 62 с,
  новый nonce/поток) — ПРОЙДЕНЫ (`docs/livetest/20261221-v200-gate.md`).
  Retest признал S-01 и S-07 закрытыми лишь частично.
- **v201 (`5663cee…`)** — дисковый лимит/streaming load `.opsjournal` и единый
  fresh GUID; `late5 -Gate` — ПРОЙДЕН (`docs/livetest/20261221-v201-gate.md`).
  Retest сохранил остатки: legacy-файл в crash-replay и TCP-ticket owner GUID.
- **v202 (`7e74ba312d3a43f9eb9d0cc362014032f101a82f`, тег `v202`)** —
  `RejectOversizedJournalForLoad` в обоих загрузчиках и `OperationStreams.RebindOwner`
  после Steam `Bind`. Финальный статический retest v202: **S-01…S-07 закрыты**,
  регрессий S-02…S-06 нет. Живой v202: `late5 -Gate` — ПРОЙДЕН (5/5, 0 скачков),
  reconnect/recovery — ПРОЙДЕН (возврат через 60 с, новый nonce/поток,
  STATE-CHECK ok) — `docs/livetest/20261221-v202-gate.md`. Артефакты v199–v201
  не изменялись.

Финальный артефакт v202: `VoxelTycoonMP-v202-workshop.zip`, **875 136 байт**;
SHA-256 zip `018a700653ab857344a7e1722b2d8ba9f9dee8c761702eff8aebc4093c738bdc`;
SHA-256 DLL `f624d967153278c4a258384f4c7cae316fdb45ffc5dfa54c2d1b111588d1c32f`;
срок действия до 2027-12-21 UTC включительно.

## Triage находок

| ID | Кратко | Статус | Решение и регрессия |
|---|---|---|---|
| S-01 | Журнал применённых операций хранит исходный JSON без байтового предела (неиспользуемые поля до 8 МиБ × 4096 записей) | **подтверждено; исправлено и проверено в v202** | v200: `_retainedChars`/`MaxRetainedChars` (32 млн символов ≈64 МиБ памяти), эвикция/загрузка; v201: дисковый лимит `.opsjournal` 64 МиБ, `InvalidateOversizedJournal`, потоковый хвост; v202: `RejectOversizedJournalForLoad` в `LoadTailFromDiskLocked` и `LoadDiskEntriesAfter` отбрасывает legacy >64 МиБ до чтения. `--security-fixes` + retest v202 |
| S-02 | Replay-очередь входа ограничена числом 10000, но не байтами; эхо команды с большим неиспользуемым полем размножается по loading-пирам | **подтверждено; исправлено и проверено в v202** | v200: `HostPeerState.ReplayBytes`, `MaxReplayBytesPerPeer = 16 МиБ` (оценка памяти), очистка очереди/`ReplayOverflow`, обновление в `FlushReplay/DropReplay`; retest v200/v201/v202 подтвердил без регрессий; `--security-fixes` |
| S-03 | В coop `ReplacementSettingsIntent` с произвольным `CompanyGuid` создаёт per-company политики, раздувает мету/сейв и рассылает их клиентам | **подтверждено; исправлено и проверено в v202** | v200: в coop непустой `CompanyGuid` → `MpOpContext.Reject("apply_error: per-company replacement policy unavailable in coop")` до политики/рассылки; `ReplacementSettingsSync` игнорирует; `ReplacementPolicy` 128/512; retest подтвердил; `--security-fixes` |
| S-04 | `JoinNonce` виден в broadcast-подтверждениях; хост разрешает по нему возобновить поток другой личности после recovery | **подтверждено; исправлено и проверено в v202** | v200: `OperationStreams.RegisterPeer` привязывает поток к подтверждённой личности (`SteamId`, иначе GUID), чужой resume → `operation_stream_denied`; retest подтвердил без регрессий; `--security-fixes` |
| S-05 | Гипотеза: дублирующийся `PlayerId` после S-04 обходит `PersonalAuthorshipOnly` | **гипотеза снята; подтверждено retest v202** | Путь через чужой `JoinNonce` закрыт S-04; дубликата `PlayerId` нет. Динамический PoC не проводился; уникальность `PlayerId` остаётся инвариантом для будущей live-проверки |
| S-06 | Старые потоки не удаляются при recovery/rejoin; `JoinNonce` без ограничения длины копит память | **подтверждено; исправлено и проверено в v202** | v200: `MaxJoinNonceLength=128`, очистка dead-потоков той же личности, `ForgetPeer` при dedup/recovery-expiry; retest подтвердил без регрессий; `--security-fixes` |
| S-07 | `Hello.PlayerName`/`PlayerIdentityGuid` произвольной длины попадают в реестры/сейв/мету | **подтверждено; исправлено и проверено в v202** | v200/v201: имя ≤64, `PlayerIdentityGuid` только канонический GUID N или один fresh GUID, nonce/attempt ≤128; v202: после Steam `Bind` `OperationStreams.RebindOwner` переводит поток на подтверждённый SteamId/закреплённый GUID. Retest v202: закрыто; `--security-fixes` |

## Принятые риски / non-goals

- **A-1 (вредоносный хост), A-2 (локальный владелец), N-1
  (anti-tamper/обфускация), N-2 (Steam/ОС/движок):** согласованы как
  границы модели, не уязвимости по этому scope.
- **T-4/T-5 LAN/TCP:** приняты как **A-3 только для доверенной сети**;
  независимый проверяющий согласился, что это честно зафиксированная
  слабость, а не «закрытая» защита. UI-предупреждения/подтверждения и
  постоянные напоминания добавлены в PR #56 (`patchtest --lan-warning`).
  Аутентифицированный транспорт (TLS/MAC) остаётся отдельным большим
  проектом; недоверенные сети не поддерживаются.
- **N-3 «нет полной защиты от DoS»:** не использовалось как основание
  принять S-01/S-02/S-03/S-06; детерминированные байтовые/семантические
  лимиты добавлены. Остаются общие stress/live-проверки.
- **T-12/логи:** независимый отчёт отметил, что описанная в модели
  инъекция через `LogFrom` уже смягчена `CleanSource`; приватность
  локальных путей/SteamId при `ShareLogs=true` остаётся принятым
  остаточным риском.

## Что осталось проверить динамически

- Живой/динамический PoC по S-01…S-07 не запускался: лимиты/поведение
  проверены статическим retest, `verify_all`, `--security-fixes` и живыми
  v200/v201/v202 сценариями (late5 + reconnect/recovery). Нужны отдельные
  стресс/legacy-прогоны: legacy `.opsjournal` >64 МиБ и отключённый автосейв;
  переполнение replay; TCP-тикет с уже закреплённым SteamId; чужие nonce;
  дубликаты `PlayerId`/`PersonalAuthorshipOnly`; рост `StreamRec` после TTL.
- `JoinNonce` всё ещё присутствует в broadcast для корреляции; после
  привязки к личности повторно использовать его для чужого потока нельзя.
  Для non-Steam остаётся слабость заявленного GUID в рамках A-3.
- Старые сейвы/мета с ранее записанными большими строками не мигрируются;
  исправление закрывает новые входящие Hello/команды и oversized-журнал.
- Отдельные пути вне отчёта: симлинки/TOCTOU, глубокий парсер сейвов игры,
  полный fuzz сетевых очередей и live-нагрузка.

## Область после v202

Независимый проход и retest относились к v199–v202. В v203 вошли изменения
T-13 (изоляция сессий), T-14 (pump handoff) и T-7 (rollback/taint), в v204 —
T-11 (save path), T-8/T-9 (OpJournal/SaveSync тесты) и T-12/T-19
(ShareLogs opt-in, redaction, UI-подтверждение) после retest v202;
отдельным независимым проходом или retest они не проверялись.
См. `ROLLBACK_COVERAGE.md`, `SESSION_STATE_ISOLATION.md` и `THREAT_MODEL.md`.
