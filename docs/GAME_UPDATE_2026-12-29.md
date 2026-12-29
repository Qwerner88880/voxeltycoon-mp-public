# Обновление Voxel Tycoon 0.90.0.1 — совместимость

Срез: установленная `VoxelTycoon_Data/Managed/VoxelTycoon.dll` 0.90.0.1
(декомпиляция `mp_poc_work/_decomp/full_20261229`, сравнение с
`full_20261229_old0900`). Ветка порта: `fix/game-0.90.0.1` от
`fix/guest-removal-stall` (`35fe2ab`). Версия/протокол не поднимались
(остаются v212 / 39; новые поля `TNTIntent` переиспользуют существующие
`NetMessage.Money`/`Obstacles`/`ResearchId`).

## Что сломалось бы без адаптации

| Область | Изменение 0.90.0.1 | Порт |
|---|---|---|
| Сборка | `InGameMenuPopup` удалён, заменён `InGameMenuFrame` | старый патч удалён; новый `InGameMenuFrame_InitializeFrame_Patch`: `_menu/Items` + `MainMenuItem.Create`, пункт «Мультиплеер» перед Exit |
| Главное меню | `MainMenuFrame.AddMenuItem` удалены; `AddMenuItems(Transform)` + `MainMenuItem.Create` + `MainMenuItem.SecondaryText` | `MainMenuFrame_AddMenuItems_Patch` больше не ищет удалённые методы; создаёт пункты напрямую, `SecondaryText` для resume/reconnect |
| Настройки | `SettingsWindow.AddPage(string)` → `AddPage(string, Action<SettingsControl>)` | `SettingsWindow_InitializeFrame_Patch` передаёт callback, в котором `MpSettingsTab.Attach` получает `SettingsControl` |
| TNT | `ToolHelper.Execute` списывает цену до `TNTTool.Detonate`; `Detonate` сначала сносит `_additionalCrossingRoads`, затем `TNT.Explode` | `TNTTool_Detonate_Patch`: гость возвращает локальную цену и шлёт intent; хост пересчитывает план (`TntPlan.Compute` через `TNTTool.CollectRemovalTargetsAndGetPrice`), сверяет цену/дороги, проверяет владение, списывает и сносит дороги; host-local Detonate публикует/журналирует тот же план; replay списывает цену и сносит дороги |
| Переезды | `CrossingDeck/CrossingPlan/CrossingSection/LevelCrossing`, `TryPreparePreview`/`GetSurcharge`, `Crossing.Cuts` | используемые модом `CrossingSection.GetSurcharge`, `RemoveHelper.AddCrossingRefund`, `Train.WarnCrossings`, `RoadManager.Crossings` на месте; `.rail`-ассетов в `Content` нет |

## TNT-протокол без нового поля

`TNTIntent` уже имеет `BuildPrice` (радиус). Для инструмента:

- `ResearchId = 1` — маркер платного TNT-инструмента (прямые взрывы —
  `ResearchId = 0`, бесплатно, без доп. дорог);
- `Money` — цена, которую игра показала/списала гостю; хост сверяет с
  собственным расчётом (`TntPriceMatches`, допуск 0.005) и списывает
  авторитарно;
- `Obstacles` — `BuildingRefDto[]` дополнительных дорог переездов; хост
  сверяет набор с собственным планом (`TntRoadsMatch`) и проверяет
  `OwnershipPolicy.CanModify` для каждой дороги.

`PROTOCOL.md` обновлён генератором (TNTIntent: +Money, Obstacles, ResearchId),
`MpLog.Version` не менялся: новых полей `NetMessage` нет.

## Проверка

- `dotnet build -c Release`: успешно (0 ошибок).
- `tools\fast.cmd --all`: **51 набор + ядро** (включая новый
  `--update-compat-0901`).
- `tools\verify_all.cmd`: exit 0 — 51 набор + ядро, protocoltest OK,
  audit gate OK (22 раздела, роста нет); Content обновлён сборочным
  `verify_all`.
- **Живая игра не запускалась**: проверка порта — сборка/reflection/source
  guards (`UpdateCompat0901Tests`), а не UI/TNT-прогон. TNT-план и снос
  переездных дорог требуют живого теста (host/guest) на 0.90.0.1; G-2 не
  проводился.

## Остатки/границы

- Прямые взрывы `DangerousDecoration`/`Vehicle` (не TNT-инструмент) остаются
  бесплатными, как в игре; они не передают цену/доп. дороги.
- `ApplyTnt` хост-локального replay списывает `msg.Money` и сносит
  `msg.Obstacles`; старые журналы без маркера/цены (до 0.90.0.1) идут по
  прежнему бесплатному пути.
- `TntPlan.Compute` создаёт новый `TNTTool` и вызывает приватный сборщик
  плана игры; при смене API игра снова потребует адаптации (тест
  `--update-compat-0901` ловит пропажу метода/полей).
- Живые сценарии меню (пункт «Мультиплеер», resume/reconnect, вкладка
  настроек) и TNT (гость/хост, переездные дороги, отказ хоста) не
  запускались.
