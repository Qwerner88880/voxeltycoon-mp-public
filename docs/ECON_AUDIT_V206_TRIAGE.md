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
