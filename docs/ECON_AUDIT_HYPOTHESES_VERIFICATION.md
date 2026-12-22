# Экономический аудит v206: проверка гипотез §4

Срез: `audit-econ-2026-12-21/REPORT.md`, §4. Ниже — что доказано/опровергнуто
после исправлений `fix/econ-audit-v206` и `fix/econ-hypotheses` (ветка/PR #86,
#87; релиз не создавался). Изменения кода — в `main` `2601afc`.

| ID | Вердикт | Доказательство / состояние |
|---|---|---|
| H-1 / R-5 | **подтверждена и исправлена** | `--econ-hypotheses`: `SetProgressDays`/`GetProgressDays` в `__coop_main__`; coop-геттеры клиента читают fallback; `CompleteDay` Postfix шлёт `CompanyResearchSync`. Live-прогон не выполнялся. |
| H-2 | **риск «один визит разобьётся» опровергнут** | Фактические ассеты игры: во всех 111 файлах с `UnloadingTime` поле `null`; `StorageCollectionAssetHandler.GetTime` даёт `max(null??0.5,0)*max(multiplier??1,0)`; встречаются множители 0.33/0.5/0.85/1.15, максимум 1.15 ⇒ максимальная разгрузка **0.575 с**; `VisitGapDays=0.2` при `GameDaysPerSecond=1/30` = **6 с**. 6 с > 10× максимума разгрузки: один визит не разбивается. Обратный эффект (несколько визитов в пределах 6 с сливаются в историю `VisitDays`) — свойство окна; для satisfaction каждый визит учитывается по `visit.Key`, а быстрым поставкам даётся бонус +0.2 (`ApplyDeliveryGain`). Не является багом. |
| H-3 | **подтверждена и исправлена** | `ContractRegistry.End`: `payer == null` → получатель не получает штраф; перенос помечен `NoteUncovered`. `--econ-hypotheses` source/поведенческие проверки. |
| H-4 | **подтверждена как code-level риск и исправлена** | `HandleHqUpgradeIntent`: `NoteUncovered` до `Upgrade`/`SetLevel`, catch → `Fail` при `mutated`. `--econ-hypotheses`. Достижимый throw в игре не найден (как и в отчёте), защита fail-closed. |
| H-5 | **подтверждена как code-level риск и исправлена** | `CityFundIntentSteps`: `NoteUncovered` до `Fund()`, handler catch → `Fail` при `fundingStarted`; деньги по-прежнему возвращаются. `--econ-hypotheses`. Достижимый throw в игре не найден. |
| H-6 | **покрыта E-03 и подтверждена** | Цены фиксируются в journal header `p` (`NoteFundingPrice`, `RegionPriceForOperation`/`ApplyExtraLicense`, `ResolvePenalty`), replay читает `JournalOpPriceOrNull`; `--econ-replay` 53 проверки + source guards. Живой inflation-boundary прогон не выполнялся. |
| H-7 | **подтверждена как Low UX, не функциональный баг** | `RegionDetails_Unlock_Patch.ActiveClient` исключает хоста; `LicenseOffered` только у активного клиента; в separate хост не может купить вторую лицензию через UI. `AreaLicensed`/`HasLicense` не гейтят host-local стройку/пути/рельеф (проверено вызовами в `BuildApply`, `TrackSync`, `TerrainSync`). Практического влияния на игру нет; оставлено как Low UX. |
| H-9 | **подтверждена: история не ограничена** | В `ContractRegistry.cs` `_all` только `Add`, `Clear`/`ResetCoreState`, `Sanitize` при `LoadFromJson`; удаления завершённых записей нет. `Snapshot`/`Fingerprint` обходят весь `_all`; в долгой партии растут память и стоимость снимка/отпечатка. Фактический объём не измерялся; изменение поведения (прунинг истории) не делалось без решения о сохранении истории контрактов. |
| H-10 | **подтверждена и исправлена** | `ContractRegistry.Fingerprint` теперь включает `ExpiresAt`; `--econ-hypotheses` проверяет изменение отпечатка при renew-only мутации. Satisfaction намеренно не включена (частые изменения). |
| H-11 | **подтверждена как косметическая** | `ContractSync.FlushIfDirty` ограничивает частоту 2 с (`_nextFlushAt += 2f`), а `NotifyChanges` сравнивает текущий снимок с прошлым `_seenActive`; подписание+завершение внутри одного окна дают только конечное состояние — тосты подписан/завершён могут не показаться. Состояние/деньги/контракты не затронуты; не исправлялось. |
| H-12 | **не доказана** | `CityIdMap.ToHost` возвращает identity для ещё не выученного локального id; `CitySync.Update` рассылает города при изменении `cities.Count` (сразу, не раз в 5 с). Гонка возможна теоретически, если клиент успеет нажать Fund до прихода CitySync после RegionUnlockIntent; без живого/детерминированного тайминга не воспроизведена. Рекомендуемая проверка — отдельный live-сценарий открытия региона и немедленного Fund. |
| H-13 | **не доказана** | `MoneySync.ApplyAuthoritativeMoney` выходит, если `CompanyResolver.Resolve(msg.CompanyId)==null`; `CompanyAssignment`/`CompanyRegistry.LoadFrom` не содержат денег, а полного MoneySync при `OnClientReady` нет. Теоретический путь для только что provisioned компании существует; на практике `HookAllCompanyMoney`/`MoneyChanged` и периодический `FlushMoneySync` могут закрыть окно. Живой/детерминированный тест provisioned-компании не выполнялся. |

## Итог

Подтверждены и закрыты кодом: H-1/H-3/H-4/H-5/H-6/H-8/H-10 (H-4/H-5 —
защита от недостижимого в игре throw; H-6 — в рамках E-03). H-2
опровергнута по данным ассетов. H-7/H-9/H-11 подтверждены как
Low UX/перф/косметика и оставлены открытыми без изменения поведения. H-12/H-13
не доказаны и требуют живого сценария.

`tools\verify_all.cmd` после исправлений: **44 набора + ядро**, protocoltest OK,
audit gate OK; версия/тег/release не менялись.

## Обновление после независимого retest

Независимый проверяющий (`econ-retest-reviewer`) подтвердил H-1/H-3/H-4/H-5/
H-10 поведенчески/по коду; H-8 изначально был `частично` из-за R-01
(null-значения `FirstRights`/`Deliverers`/`BanUntil`/`CityClaims`), R-01
исправлен в `6a57aa3` и подтверждён независимой пробой **90 PASS / 0 FAIL** —
H-8 теперь `исправлено`. H-2 подтверждена как опровергнутая по ассетам.
H-7/H-9/H-11 зафиксированы как принятые/отложенные (backlog/Low UX,
отдельная задача на политику истории, косметика); H-12/H-13 — «не доказано»,
нужны живые/тайминговые PoC. Остатки O-1…O-6 перечислены в
`docs/ECON_AUDIT_V206_TRIAGE.md` и `docs/RELEASE_NOTES_v207_DRAFT.md` как
узкие/принятые, не блокирующие релиз.
