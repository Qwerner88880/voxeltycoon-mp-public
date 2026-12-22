# Аудит экономики и контрактов v206: triage и исправления

Срез аудита: `1764066` (v206). Отчёт:
`audit-econ-2026-12-21/REPORT.md`. Это **исправления без релиза**: версия
остаётся v206, новый тег/Release не создавались; изменения готовятся в ветке
`fix/econ-audit-v206`.

## Статус E-01…E-10

| ID | Severity | Итог | Где исправлено / проверка |
|---|---|---|---|
| E-01 | High | исправлено | `CompanyResearch`/`ResearchProgressTransfer`, getter-патчи `GetRemainingDays/GetCompletedDays/GetProgress`, `ModeMigration.MergeResearch`/`SyncVanillaProgress`; `--research-migration` (47) |
| E-02 | Medium | исправлено | `LoanRules` preflight в `HandleLoanIntent`; `HandleCase_MoneySync` принимает отрицательный `LoanCount` как авторитарный; `--loan` (36) |
| E-03 | Medium | исправлено | journal header `t`/`p`, `MpOpContext` op-метаданные, replay-ветки Contract/Loan/HQ/City/Region; `--econ-replay` (53) |
| E-04 | Medium | исправлено | `HostLocalJournal` + проводка host-local Contract/Loan/HQ/CityFund/Deposit/Lab/Region; `--hostjournal` (58) |
| E-05 | Low (UI) | исправлено | UI claim'ы читают `CityIdMap.ToHost(demand.City.Id)`, включая signature-хэш; `--econ-ui-lifecycle` |
| E-06 | Low (UI) | исправлено | `RemoveVanishedPairs` чистит `_cityClaims` исчезнувших компаний, живые сохраняет, ставит `_dirty`; `--econ-ui-lifecycle` |
| E-07 | Low | исправлено | после успешной `SaveMigrationResult` (стадия Done) `OpJournal.AfterSave(slot)` до снятия `_mutationsBlocked`; `--econ-ui-lifecycle` |
| E-08 | Low | исправлено | solo/offline separate: `TickSoloContracts()` (`TickHost` + `NotifyChanges`) и `ContractBadges.Tick()` в `TickOutsideSession`; `--econ-ui-lifecycle` |
| E-09 | High | исправлено | `ApplyRegionUnlock`: `State == Visible` до `ChargeRegionPrice`/`UnlockRegion`, иначе `Reject("no_region")`; `--econ-region-lab` |
| E-10 | Medium | исправлено | `LabResearchIntent{ResearchId=0}` отклоняется до мутации на live-хосте; replay/client безопасный no-op; `NoteUncovered` перед setter; `--econ-region-lab` |

## Интеграция E-03 + E-04

Host-local записи журнала теперь несут `t` (игровые дни) и `p` (цена/штраф,
если патч успел зафиксировать её до мутации): `HostLocalJournal.Append` снимает
время через `ContractRegistry.NowDays()` и цену из `MpOpContext.JournalOpPriceOrNull`,
после записи очищает метаданные. `ContractRegistry.ResolvePenalty` фиксирует
штраф и для host-local; `RegionManager.UnlockRegion`, City Fund patches
фиксируют цену до мутации. Это не даёт crash-реплею пересчитать сроки/стоимость
host-local действий по откатанному сейву. `--hostjournal` проверяет `t`/`p` и
очистку метаданных.

## Проверки

- `tools\verify_all.cmd`: зелёный; `ALL SUITES PASSED (43 наборов + ядро)`,
  protocoltest OK, audit gate OK (23 раздела, роста нет).
- Новые наборы: `--research-migration`, `--loan`, `--econ-replay`,
  `--hostjournal`, `--econ-ui-lifecycle`, `--econ-region-lab`.
- Audit gate: новое reflection-обращение `ResearchManager._states` компенсировано
  удалением двух существующих reflection-вызовов в
  `ConveyorConnector_GetConnectedNodes_Patch` (публичные свойства заменены
  типизированным доступом), baseline не повышался.
- Живая игра/сеть/изменённый клиент не запускались; проверка детерминированная
  headless + source-level, как и в исходном аудите.

## Остатки и ручные проверки

- E-01: live-проверка coop↔separate с завершённым/частичным исследованием;
  старые v206-сейвы после багованного merge лечатся getter'ами для completed,
  частичный прогресс только в `__coop_main__` подхватится при следующем split.
- E-02: двойной клик теперь даёт один возврат + отказ `loan_limit_reached`;
  дебаунс UI не добавлялся; старые сейвы с отрицательным `LoanCount`
  синхронизируются, автоматического клампа в 0 нет.
- E-03: `TickHost` во время реплея не моделируется; старые журналы без `t`/`p`
  используют fallback; City Fund ставит `LastFundTime` по времени реплея.
- E-04: journaling только активного хоста (не solo/offline); CityFund/Region
  replay-путь проверен source-level/детерминированно, не живым миром.
- E-05/E-07/E-08: UI/миграция/тик проверены headless/source; нужен ручной
  сценарий отображения claim'ов, реальной миграции со сменой слота и solo-тиков.
- E-09/E-10: живой мир/изменённый клиент не запускались; E-10 не «чистит»
  уже испорченный старый мир, только предотвращает новую порчу.

## Дополнительно закрытые hypothesis-пункты §4

После первого прохода отдельно закрыты конкретные code-level гипотезы отчёта
(ветка `fix/econ-hypotheses`, отдельный PR, без релиза):

- **H-1 / R-5 (coop-гость не видит прогресс дней исследования):** хост в coop
  дублирует `CompletedDays` в `CompanyResearch.Progress["__coop_main__"]` из
  `CompleteDay` Postfix и рассылает `CompanyResearchSync`; coop-геттеры
  `GetCompletedDays/GetProgress/GetRemainingDays` на активном клиенте используют
  этот прогресс как fallback. `--econ-hypotheses` проверяет запись/чтение и
  source-проводку.
- **H-3 (штраф контракта без плательщика):** `ContractRegistry.End` не начисляет
  получателю штраф, если `payer` не найден; перенос помечается `NoteUncovered`
  (невыводимый в журнал), чтобы исключение после него не выдавалось за честный
  откат.
- **H-4 (HQ catch→Reject после `Level++`):** перед `Upgrade`/`SetLevel` ставится
  `NoteUncovered`; catch при `mutated` вызывает `MpOpContext.Fail`, а не
  `Reject`.
- **H-5 (CityFund `Fund()` throw после частичной мутации):** перед `Fund()`
  ставится `NoteUncovered`; catch при `fundingStarted` вызывает `Fail`
  (деньги по-прежнему возвращаются, город не откатывается, но операция
  помечается partial/taint, а не «honest failure»).
- **H-8 (битый JSON контрактов):** `LoadFromJson` фильтрует null-записи,
  нормализует `VisitDays=null`, NaN/∞ сроков/удовлетворённости, перенумерует
  дубли/неположительные id, не допускает переполнения `_nextId`; `TrySign`
  отклоняет исчерпанный id. `ActiveFor`/`TickHost` не падают на мусорном сейве.
- **H-10 (renew-only пропуск в `ContractFingerprint`):** в `Fingerprint` добавлен
  `ExpiresAt` (Satisfaction намеренно не включена из-за частоты изменений), так
  что пропущенный renew лечится `STATE-CHECK`.

`--econ-hypotheses` — новый набор (8 проверок) в `verify_all`; итог:
**44 набора + ядро**, audit gate OK.

## Независимый retest дельты v206 → main и принятые остатки

Независимый проверяющий (`econ-retest-reviewer`) проверил дельту
`703f836..49bd0ce` по коду и тестам: E-01…E-10 — `исправлено`; H-1, H-3,
H-4, H-5, H-8, H-10 — `исправлено`; H-2 — `опровергнута`; H-6 — покрыта
E-03 с остатком O-2; H-7/H-9/H-11 — осознанно открыты; H-12/H-13 — не
доказаны. Найдена Low R-01 (неполная санитизация вложенных карт контрактов):
исправлена в PR #89 (`6a57aa3`), подтверждена независимой пробой
**90 PASS / 0 FAIL**, `verify_all` — 45 наборов + ядро (с независимым
набором), audit gate OK. Отчёт:
`mp_poc_work/security-retest-econ-v206-main/RETEST_REPORT.md`.

### Принятые/отложенные остатки (не блокируют релиз)

- **H-7 — Low UX, backlog:** в separate хост не может купить вторую лицензию
  через UI; `AreaLicensed`/`HasLicense` не гейтят host-local стройку/пути/
  рельеф, практического влияния на игру нет.
- **H-9 — отдельная задача на политику хранения истории контрактов**
  (не делать сейчас): `_all` только растёт; `Snapshot`/`Fingerprint` обходят
  всю историю. Нужно решение о retention/архивации, а не точечный фикс.
- **H-11 — косметика:** `FlushIfDirty` (2 с) может «съесть» тосты
  подписания/завершения при совпадении в одном окне; состояние, деньги и
  контракты не затронуты.
- **H-12/H-13 — «не доказано»:** нужны живые/тайминговые PoC (гонка
  `CityIdMap.ToHost` после открытия региона; `MoneySync` для только что
  provisioned компании). Код допускает окно, но воспроизведения нет.
- **O-1 (E-01):** старые v206-сейвы: completed лечится getter'ами
  (`remaining=0`, `days=Days`, `progress=1`), но потерянный частичный прогресс
  (Completed есть, Progress пуст) не восстанавливается — геттеры показывают
  прежний `Progress`, а не 3/7. Узкий остаток старых сейвов.
- **O-2 (E-03/H-6, отдельным пунктом):** CityFund store-спрос после сейва.
  (а) `City.Fund()` в реплее ставит `LastFundTime` по времени сейва, а не
  операции → кулдаун короче на `(t_op−t_save)`. (б) `CityFundIntent` для
  store-спроса (`DemandItemId != 0`) требует, чтобы `CityDemand` уже был в
  сейве: спрос, появившийся после сейва, даёт `city_demand_not_found`, запись
  replay = REJECTED → «С ПОТЕРЯМИ». Узко, Low; не блокер, отдельная задача.
- **O-3 (E-03):** журналы v206 без `t`/`p` реплеятся с `NowDays()` (время
  сейва) и пересчитанной инфляцией; структурные replay-ветки работают.
  Осознанный fallback для старых журналов.
- **O-4 (E-04):** host-local `Lab.SetResearch(null)` записал бы `ResearchId=0`,
  а replay по E-10 — no-op; UI никогда не ставит null, только code-level.
- **O-5 (E-03):** `TickHost`/поставки после сейва в replay не моделируются:
  `_deliverers`/`_firstRight`/`_banUntil` и satisfaction не пересчитываются
  (кроме `ExpireOverdueReplayContracts` для подписываемой пары).
- **O-6 (E-03):** `t` фактически пишут только контрактные пути; у guest-операций
  Loan/HQ/CityFund/Region/Deposit/Lab `t=-1`; replay этих путей `t` не читает
  (кроме `LastFundTime` — O-2), поэтому на корректность сейчас не влияет.

**Итог:** High/Medium-блокеров по дельте нет; R-01 закрыт. Решения по H-7,
H-9, H-11, H-12/H-13 и O-1…O-6 — приняты/отложены, релиз ими не блокируется.
Живые G-2-сценарии (E-01, E-05/E-06 UI, E-07, E-08, E-09/E-10 изменённым
клиентом) остаются ручными пунктами, а не выявленными дефектами.
