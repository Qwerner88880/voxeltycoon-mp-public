# Архитектура VoxelTycoonMP

Статус: **as-is**. Это описание того, как код устроен на срезе `afed7a7`
(ветка `fix/contracts-empty-layout`), а не целевая архитектура. Если код и этот
документ разошлись, прав код. Ссылки `файл:строка` даны на этот срез.

Проект — мод Voxel Tycoon для совместной игры. Отдельного сервера нет: один из
игроков исполняет роль хоста и его процесс является авторитетным для мира.

## 1. Что собирается и как загружается

`src/VoxelTycoonMP.csproj` — один проект `net48`, C# 11. Он компилирует четыре
каталога исходников (`VoxelTycoonMP`, `VoxelTycoonMP.Net`,
`VoxelTycoonMP.Patches`, `VoxelTycoonMP.Ui`) в **одну** сборку
`VoxelTycoonMP.dll`. Каталог `VoxelTycoonMP.Net` — пространство имён и набор
файлов, а не отдельная сборка.

Игра загружает DLL мода через `Assembly.Load(bytes)` заново при каждой
постройке главного меню. В процессе одновременно существуют несколько копий
сборки: как минимум копия меню и копия мира. У каждой копии свои:

- `static`-поля и обычные статические контейнеры;
- идентичность типов (`is T` для типа из другой копии не срабатывает);
- подписки на события и зарегистрированные обработчики.

Это не аварийная ситуация, а штатное поведение загрузчика игры
(`src/VoxelTycoonMP/Core/Session/MainMenuEntry.cs:44-58`). Поэтому:

- экземпляр `ModEntry`/`NetSession` сам по себе не является общим для копий;
- общие для копий данные лежат в `SharedState` — слотах
  `AppDomain.CurrentDomain` с ключами `VTMP.*` (`src/VoxelTycoonMP.Net/Session/SharedState.cs:5-60`);
- в слоты кладут BCL-значения и контейнеры BCL-типов (`object[]`,
  `ConcurrentQueue<>`), а также хендлы типов общих сборок движка/игры
  (`UnityEngine.Transform`, Steamworks-структуры); объекты типов мода
  запрещены. В комментарии
  `SessionController` прямо описано, почему пара enum-ов в слоте читалась
  второй копией как `(Off, Solo)` (`src/VoxelTycoonMP.Net/Session/SessionController.cs:22-40`);
- `SharedState.GetOrCreate<T>` тоже проверяет `is T` (`SharedState.cs:37-52`).
  Это работает для BCL-типов и типов общих сборок; слоты должны хранить
  только их. D-5 исправлен: `FlattenUndoStore` хранит BCL-словарь, окно
  `RemovalConfirmDialog` перенесено в обычные static-поля своей копии.

`MainMenuEntry` (`src/VoxelTycoonMP/Core/Session/MainMenuEntry.cs`) поднимает
меню, слушателей Steam, `NetSession`/`SaveSync`, а `ModEntry` — жизненный цикл
мира и игровой цикл. Маршрутизация окон намеренно устанавливается только первой
копией сборки (`MpUiRoute.InstallFromFirstCopy`, `MainMenuEntry.cs:56-58`).

## 2. Границы доверия и корень доверия

**Хост — корень доверия.** Он владеет загруженным миром, его симуляцией,
реестрами мода, правилами и сохранением. Гость присылает намерения, а не
готовые изменения мира. Входящие сообщения принимаются только той стороной,
которая указана в таблице направлений
(`src/VoxelTycoonMP/ModEntry/ModEntry.Dispatch.cs:24-67`).

**Гость доверяет хосту** мир, сохранение и собственную сессию. Он принимает
хост-снимки состояния, деньги, время, компании, права и мир из сейва хоста.
Полностью защититься от вредоносного хоста нельзя: он является источником
истины по определению. Клиент может только не отдавать хосту лишние локальные
секреты и проверять формат/инварианты получаемых данных. Подробности и
таблица угроз — в [THREAT_MODEL.md](THREAT_MODEL.md).

Модель не обещает защиты от:

- **вредоносного хоста** — он может переписать мир, деньги, время, права,
  подсунуть сохранение и т.д.;
- **изменённого клиента** — сверка хэша файла (`AntiTamper`) защищает от
  случайных повреждений/чужих сборок, но не является security-контролем;
- **локального администратора/владельца процесса** — он может менять файлы,
  память и журнал восстановления.

Внутри границы доверия хост относится к подключённым гостям как к
полу-доверенным: он проверяет направление, права, владение, баланс, версии,
размеры массивов и дубликаты операций. Один доверенный аккаунт с правами по
умолчанию получает широкие возможности кооперативной игры; отдельных ролей на
игрока нет — набор прав один на сессию (`src/VoxelTycoonMP/Ownership/Permissions.cs:11-48`).

## 3. Модель владения состоянием

Слово «владелец» ниже означает, чей процесс хранит текущее значение и кто
вправе его менять. Копия того же значения у другой стороны — реплика, даже если
она лежит в таком же поле/реестре.

### 3.1. Авторитетное состояние хоста

| Состояние | Где лежит | Кто пишет | Кто читает / время жизни |
|---|---|---|---|
| Мир Voxel Tycoon: здания, пути, рельеф, города, техника, грузы, производство, экономика | объекты загруженного мира в процессе хоста | игровая симуляция хоста и обработчики мода | хост — источник истины; гость получает подтверждения/снимки и строит локальную реплику |
| Реестры мода внутри сейва: `WorldInstanceId`, `CheckpointId`, `BaseWorldSeq`, режим, компании и привязки игроков, владение маршрутами, исследования, регионы, месторождения, контракты | сериализованное расширение игры (`WorldExtension`, схема 6) | хост при сохранении; применяются на старте мира | хост пишет; клиенты получают снимки и хранят локальные реестры для отображения/проверок. Состав: `src/VoxelTycoonMP/World/WorldExtension.cs:64-103` |
| Правила партии: права по умолчанию, автосейв, `AcceptSaveRequests`, режим; whitelist, авторство, привязки SteamId→GUID, хвост хроники, политики замены | sidecar-файл `<сейв>.mpmeta.json` рядом с сейвом | только хост (через UI/хуки сохранения) | не является сетевым снимком целиком: часть уходит игрокам отдельными сообщениями (`Rules`, `PermissionSync`, авторство/хроника), whitelist и identities намеренно не рассылаются. `src/VoxelTycoonMP.Net/Session/MpMeta.cs:98-122,153` |
| Права гостей и режим владения (`Permissions.*`) | статические поля копии мира + `MpMeta.Rules` | хост меняет и рассылает `PermissionSync`; гость применяет | это **один набор на сессию**, не матрица прав на игрока. Действует в обработчиках хоста; у гостя — локальный кэш для UI. `src/VoxelTycoonMP/Ownership/Permissions.cs:11-48,52-120` |
| Текущая операция хоста: `MpOpContext`, `MutationJournal`, `ObjectVersions`, `OperationStreams`, `MpTaint` | статические поля копии мира, в основном без внутренних блокировок | только главный поток при `Handle`/`CompleteHostOperation` | живёт в памяти; очищается `ResetStaticSessionState`/`OnWorldStarted`; см. D-4, D-15 |
| Применённые операции для восстановления после краха | `<слот>.opsjournal`, пишет поток `VTMP-OpJournal` | `OpJournal.Append` после применённой операции | читается при старте мира до хостинга; журнал не имеет MAC/подписи. См. §5.5, §8.2 (D-7, D-14) и THREAT_MODEL |

Состояние мира «как объекта» не передаётся между процессами целиком на каждом
шаге: по сети идут JSON-команды, подтверждения, снимки и бинарные потоки
позиций/груза. Игровые объекты, `Transform` и ссылки на них никогда не
пересекают процессную границу; в сообщениях используются ID, refs и
сериализованные DTO.

### 3.2. Локальная реплика и оптимистичное состояние гостя

У гостя есть полная локальная копия мира и модовых реестров. Она не является
авторитетной:

- клиентское сохранение мира заблокировано; клиентский автосейв подавляется
  (`SaveManager_Save_Patch`, `ModEntry.Lifecycle.cs:338-349`); готовый
  мир при реконнекте не переиспользуется — каждый вход собирает свежую копию
  хоста, а куски прошлой (`last_world.bin`) только сокращают передачу;
- часть действий на клиенте оптимистична: постройка путей и снос в coop
  меняют локальный мир до ответа хоста; отвергнутый исход откатывается, а
  неизвестный исход требует ресинка (`src/VoxelTycoonMP/Core/Pipeline/PendingCommands.cs:319-326`,
  `src/VoxelTycoonMP/World/DemolitionSync.cs:53-67`,`src/VoxelTycoonMP/Core/Pipeline/TrackFloodGuard.cs:10-13`);
- позиции машин — это выборки хоста, а не результат независимой симуляции
  гостя; клиент интерполирует/экстраполирует и перестраивает путь
  (`src/VoxelTycoonMP/Vehicles/VehiclePositionStream/VehiclePositionStream.Client.cs:9-15,390-427`);
- реестры гостя (`CompanyRegistry`, `ContractRegistry`, `CompanyResearch`,
  `DepositClaims` и т.п.) загружаются из снимков/подтверждений хоста, но
  физически остаются обычными статическими реестрами локальной копии.

`PendingCommands` гостя хранит отправленные операции до ответа/подтверждения:
5 с нижняя граница таймаута, до 30 с по RTT, после — `Unknown` и запрос
исхода через `OutcomeQuery` (`src/VoxelTycoonMP/Core/Pipeline/PendingCommands.cs:48-59`,
`src/VoxelTycoonMP/ModEntry/ModEntry.DependencyRecovery.cs:196-216`). Подтверждения мира и ack
идут разными сообщениями; `OnConfirmed` может сработать раньше `OnAck`.

### 3.3. Сетевое и сессионное состояние

Это состояние живёт в памяти процесса, часто в `SharedState`, и не является
частью мира:

| Данные | Владелец / где | Примечание |
|---|---|---|
| Роль и состояние сессии, generation, host intent, load attempt | `SessionController` в AppDomain-слоте | пара «роль+состояние» упакована в один `int`, пишется атомарно под `SharedState.Gate("VTMP.Session.Gate")` (`SessionController.cs:22-58,111-139`) |
| Inbox, ParkedHead, StreamInbox, PositionInbox/PositionBinInbox/CargoBinInbox, CursorBinInbox | `ConcurrentQueue<>` в AppDomain-слотах | могут наполняться фоновыми потоками; `Inbox` — неограниченная очередь JSON-строк (`NetSession.cs:28-37,147-151,224,248`, `NetSession.Positions.cs:47-51`) |
| Пиры, их SteamId, отправляющие колбэки, outbox-ящики, счётчики outbox | `PeerObjects`, `PeerSenders`, `PeerSteamIds`, `PeerOutboxes`, `OutboxRunning/Epoch` в AppDomain-слотах | один outbox-воркер на процесс; бокс пира — массив `object[]`, потому что это BCL-тип (`NetSession.Outbox.cs:30-58,594-636`) |
| Порядок/граница мира | `WLSeq`, `WorldSeq`, `SkipWorldSeqUpTo`, `ParkedHead` | часть полей (`_orderGapCount`, `_lastWorldSeqSeen`) — обычные статики конкретной копии, поэтому метрики порядка локальны; граница сейва и парковка — в слотах (`NetSession.cs:39-122`) |
| `MultiplayerState` | статические свойства/поля, часть — AppDomain-слоты | session id, client world seq, reconnect, cached save metadata (`src/VoxelTycoonMP.Net/Session/MultiplayerState.cs`) |
| SaveSync-передача | смесь AppDomain-слотов, полей экземпляра и файлов в `SavesDirectory` | pump-воркер, очереди чанков, офферы, временные `_nettxN.sav`; часть per-copy. См. §4 (старт/вход и сохранение) и §6 (pump-поток) |
| `PendingCommands`, `DeferredCommands/Confirmations`, join-gate buffer, `MpTaint`, `Resync` | статические поля/списки копии мира | должны переживать сообщения и ограниченный таймаут, но не сессию; сброс — ручной, см. §8.1 |
| `MpSettings`, локальные настройки UI, лог, карта | локальные файлы/память | не источник истины о мире; настройка `ShareLogs` по умолчанию включена (`MpSettings.cs:66-67`) |

### 3.4. UI и производные представления

Окна и оверлеи (`PlayersWindow`, UGUI-окно Contracts, `MapOverlayController`,
курсоры, HUD) читают реестры/игровые объекты и владеют только локальным
представлением. Они не должны рассматриваться как хранилище истины:

- UGUI-окно Contracts собирает `ContractsModel` из `CompanyRegistry`,
  `ContractRegistry` и `CityDemand`; его `Expanded`/поиск/позиция — локальное
  состояние окна (`src/VoxelTycoonMP.Ui/Windows/PlayersWindow/ContractsView/ContractsWindow.cs`,
  `src/VoxelTycoonMP.Ui/Windows/PlayersWindow/PlayersWindow.Contracts.Overlay.cs`);
- миникарта — локальная текстура и uv-состояние; её обновление не влияет на
  сеть/мир;
- статические поля UI всё равно принадлежат конкретной копии сборки; окна
  маршрутизируются через первую копию (`src/VoxelTycoonMP.Ui/Common/MpUiRoute.cs`).

### 3.5. UI-состояние: что именно локально и когда умирает

UI-состоянием считается всё, что нужно для показа/ввода и не является
авторитетным состоянием мира. Ниже — фактический перечень по коду.

| UI-состояние | Где живёт | Кто/что сбрасывает | При смене мира/выходе |
|---|---|---|---|
| Открытые модовые окна (`PlayersWindow`, `ChatWindow`, `MpSettingsWindow`) | объекты `UIManager`/Unity в копии, которая создала окна | `LeaveSession` явно закрывает их; `HandleHostDisconnected` — `PlayersWindow` и `ChatWindow`; смена сцены/`UIManager` уничтожает остальные фреймы | окна не переносятся в новый мир; открываются заново, если нужны |
| Выбранная вкладка `PlayersWindow.SelectedTab` | экземпляр `TabbedRichWindow` | явного сброса в `PlayersWindow.Initialize` нет; новое окно создаётся с дефолтом, старое закрывается/уничтожается | при закрытии окна/смене мира состояние пропадает; в живом экземпляре сохраняется между показами |
| `PlayersWindow`: поиск, раскрытый город, свёрнутость, скролл, позиция | UGUI-окно `ContractsWindow` и его `ContractsModel` (экземпляр) | `CloseContractsView` уничтожает Canvas/окно; `BuildContractsViewModel(null)` создаёт модель заново; поиск `query = ""`, первый город раскрыт по умолчанию | не сохраняется, при следующем открытии/мире значения по умолчанию |
| Позиция/размер перетаскиваемого Contracts | `RectTransform.anchoredPosition` корня UGUI-окна | `OnDrag` меняет только память; при уничтожении Canvas значение теряется; `PlayersWindow.Draggable = false` (у него фиксированная позиция) | при новом открытии снова центр; в сохранение не пишется |
| Непрочитанные сообщения чата | экземпляр `SessionHud._unreadCount` | обнуляется при показе чата/условии прочтения; `SessionHud.Remove()` уничтожает объект при leave/host lost | не переживает сессию; `ChatLog` дополнительно очищается `ChatLog.Clear()` при leave/host lost/старте хоста |
| Строки чата/история чата | статический `ChatLog` копии | `ChatLog.Clear()` в `LeaveSession`, `HandleHostDisconnected`, `EndHosting`; в остальном живёт до этого | новый мир не должен видеть прошлый чат; явный сброс есть |
| Уведомления/тосты | `NotificationManager` игры либо `MpCornerNotifications` | локальные UI-объекты; сцена/менеджер уведомлений их не сохраняет | не переносятся. Исключение — одно отложенное `MultiplayerState.PendingNotice` в AppDomain-слоте, забирается `TakePendingNotice()` в `TickOutsideSession` и показывается в меню |
| Кэш карты/миникарты: текстуры, `_renderedMini`, `_style/…`, счётчики | статические поля `MapOverlayController`/`MapRenderer` (часть — AppDomain-слоты) | `MapOverlayController.Shutdown()` вызывается в `LeaveSession` и `HandleHostDisconnected`; `ResetWorld` — при смене identity мира; полная карта отключена (`FullMapEnabled=false`) | текстура и кэш не переживают выход/мир; это локальный кэш, не состояние мира |
| Курсоры/указатели игроков и их текстуры | `CursorSync`, `RemoteCursorOverlay`, маркеры | `CursorSync.ForgetPositions()` и `RemoteCursorOverlay.ReleaseTextures()` в cleanup; маркеры/indicator-объекты уничтожаются с миром | не сохраняются |
| Закрытые/незавершённые локальные popup-состояния (например, диалог подтверждения сноса) | Unity-объекты окна/менеджера | закрываются вместе с окном/сценой; не входят в сеть/сейв | не должны пережить смену мира; отдельного глобального clear-all нет |
| `MpSettings` (ShowChat, ShareLogs, UiScale и др.) | локальный файл настроек | это **не** UI-состояние сессии: меняется пользователем и намеренно переживает миры | сохраняется между мирами; не является истиной о мире |

Отдельного `ResetAllUiState()` нет: очистка опирается на закрытие окон,
уничтожение объектов сцены и перечисленные `Shutdown/Remove/Clear`-вызовы.
Поэтому UI-тест «после смены мира не осталось вкладки/поиска/непрочитанных/
старой текстуры карты» должен проверять именно эти пути, а не только
`ResetStaticSessionState`.

## 4. Жизненный цикл

1. **Загрузка мира.** Игра сериализует/десериализует мир и вызывает хук
   `WorldExtension.Read/Write` (`ModEntry.Lifecycle.cs:278-318`).
   `WorldExtension.Read` кладёт данные в `Pending`, затем
   `ApplyOnGameStarted` загружает компании, маршруты, науку, регионы,
   месторождения и контракты (`WorldExtension.cs:114-327`).
2. **Старт/вход.** Хост создаёт сеть и `SaveSync`, регистрирует пиров.
   Гость до загрузки мира получает через pump предложение сейва и поток
   чанков; после загрузки мира копия мира подхватывает сессию. В это время
   `SaveSync.PumpOwnsInbox` может быть `true`, и главный `PumpInbox` не читает
   Inbox. Шаги входа:
   - `JoinDoor` держит гостя до ответа хоста или в очереди; `SaveSync.TickDoor`
     впускает, когда выполнено само условие допуска. Пока гость ждёт или мир
     готовится, хост шлёт `JoinStatus`, и гость не считает его зависшим.
     За попыткой у гостя следит `JoinWatch` (меню) или `ReconnectDriver` (мир).
   - `SaveOffer` несёт манифест (`ModCompatibility`: версия, моды и отпечатки
     файлов игры из `GameFiles`), список кусков мира (`WorldIndex`) и образцы
     мира (`WorldCheck`). Манифест сверяется до скачивания.
   - Гость отвечает, какие куски у него уже есть (`HeldBlocks`) — из прерванной
     передачи или из `last_world.bin`; хост шлёт недостающие (`WorldBlocks`).
     Собранный файл проверяется тем же MD5, что и целый.
   - После загрузки, до `ClientReady`, гость сверяет мир с образцами
     (`WorldCheck`, `ModEntry.SameWorldAsHost`): отличия — одно скачивание
     заново целиком, затем выход в меню.
   - Версии сторон (`SideVersions`: игра и сборка мода) хост сверяет в `HandleHello`, до
     билета Steam и списка допуска. Версию игры, на которой начинали мир, хранит
     `WorldVersion`: хвост данных `WorldExtension` без смены схемы, чтобы сейв читал и мод
     постарше.
3. **Работа.** `ModEntry.OnUpdate` на главном потоке крутит синки, обрабатывает
   ограниченную порцию Inbox, применяет команды/подтверждения и отправляет
   исходящие буферы. Подробности — ниже.
4. **Сохранение.** хостовый сейв — обычный сейв игры с расширением
   `WorldExtension`; после сейва хвост `OpJournal` подрезается/сдвигается.
   sidecar-мета пишется рядом с сейвом.
5. **Выход/потеря хоста.** `ResetStaticSessionState` очищает пер-сессионные
   статические реестры/очереди (не все — см. §8); `SaveSync`/UI/оверлеи
   закрываются; клиент переходит в меню/переподключение. Это не host
   migration: новый хост для того же мира не поднимается автоматически.
6. **Краш-восстановление хоста.** До хостинга/листенера
   `ReplayJournalAfterCrash` читает `<слот>.opsjournal` и применяет записи
   после `LastSavedWorldSeq` через `MpOpContext.BeginApply` + `Handle` с
   `ReplayingJournal=true` (`src/VoxelTycoonMP/ModEntry/ModEntry.ClientSession.cs:583-726`).
   Replay не запускает `OperationStreams`/`MutationJournal` и намеренно
   обходит проверки прав/баланса; это восстановление, а не авторизованный
   источник команд. Если запись не применилась/отложилась/частична, мир
   остаётся с потерями (в лог пишется `OPJOURNAL REPLAY ...`).

## 5. Путь команды от кадра до ack

Ниже — фактический порядок. Важно: таблица прав проверяется **не до**
`BeginHostOperation`, а внутри `Handle` — уже после открытия операции. До
неё стоят ворота допуска/сессии/размера.

### 5.1. Приём кадра и декодирование

1. Транспорт доставляет кадр в `NetSession.OnFrameReceived` (Steam SNS:
   колбэки опрашиваются на главном потоке из `SteamSnsTransport.Tick`; TCP:
   из отдельного `ReadLoop` потока). `DeliverFrame` разворачивает deflate
   (kind 8) и для JSON-кадра кладёт в `Inbox` строку
   `generation|peerKey|json` (`NetSession.Receive.cs:48-95`). Бинарные виды
   (3=savе-чанк, 4/5/6=позиции/груз, 7=курсор, 2=stream) идут в отдельные
   очереди и принимаются только с той стороны, которая имеет право их слать;
   например, kind 3/4/5/6 на хосте отбрасываются (`NetSession.Receive.cs:96-167`).
2. `ModEntry.PumpInbox` (главный поток) обрабатывает не больше 100 сообщений
   за кадр. Сначала читает `NetSession.ParkedHead`, затем `Inbox`; если
   `SaveSync.PumpOwnsInbox` — не читает вовсе (`ModEntry.Update.cs:656-677`).
3. `TryDecodeInboxMessage` (`ModEntry.Update.cs:765-816`): разбирает тег
   `generation|peerKey`, отбрасывает чужое поколение, десериализует
   `NetMessage` через `MpJson`, проверяет `Enum.IsDefined(MsgType)`. На
   клиенте дополнительно работают `StaleGuard` по `CaptureSeq`, монотонность
   `WLSeq` и отбрасывание World-кадров с `WorldSeq <= SkipWorldSeqUpTo`
   (кроме служебных типов).

### 5.2. Допуск

`ProcessInboxMessage` (`ModEntry.Update.cs:682-760`):

- `isHostCommand = Net.IsHost && OperationStreams.IsCommand(message.Type)`.
- Для хостовой команды — `HostCommandAdmitted` (`:844-901`):
  - `peerKey == 0` (не удалось разобрать тег) → отказ без ack;
  - `MpTaint.CommandsBlocked` → `OperationResult.Rejected` и стоп;
  - общий `CheckHostCommandGate`: массивы сверх лимитов
    (`BuildIntentPayloadOverCap`, `ReferencePayloadOverCap`,
    `CommandPayloadOverCap`: terrain Flatten ≤3072 int, rail RailRefs ≤4096,
    track четыре массива ≤8192 + Flatten ≤8192) и чужой
    `WorldInstanceId` → `Rejected` до записи/фазы пира;
  - если `SessionController.CanSubmitCommands` и `HostPeerPhase.Ready` —
    пропуск; `WaitingReady` — команда кладётся в join-gate буфер (не более 32
    на пира) и позже возвращается в Inbox; иначе — `Rejected`.
- Для не-команд, приходящих хосту, — `HostDropsUnadmitted`: пропускает
  только pump-flow, уже допущенных к состоянию сессии пиров и особый
  `PlayerLeaving` во время восстановления; остальное — отбрасывается
  (`:818-840`).
- После `Handle` у хоста `CompleteHostOperation` всегда закрывает операцию и
  отправляет терминальный ack (кроме веток, где `Handle` синхронно завершил
  сессию и `Net` уже `null`).

### 5.3. `BeginHostOperation`: поток, дубликаты, версии

`BeginHostOperation` (`ModEntry.Update.cs:906-965`):

1. Проверяет `WorldInstanceId` (чужая мировая запись — отказ), диапазон
   `OpSeq` (номер обязан помещаться в 40 бит — из него строится id денежной
   записи).
2. `OperationStreams.Begin(peerKey, JoinNonce, OpSeq, HashOf(json), out worldSeq)`
   (`src/VoxelTycoonMP/Core/Pipeline/OperationStreams.cs:165-218`). Это in-memory журнал
   исходов по потоку `(peer, nonce, seq)` с SHA-256 содержимого. Возможные
   вердикты: `Proceed`, `DuplicatePending` (молча ждём), `DuplicateApplied`
   (повторный ack с тем же WorldSeq), `DuplicateRejected`/`NoStream`/
   `ContentMismatch` и другие — ack с соответствующим кодом; `ForgetOp`
   возможен для последующего `NeedsRefresh`.
3. Если у запланированных объектов не совпали версии, хост делает
   `OperationStreams.ForgetOp`, отправляет `VersionSync` затронутых ключей и
   `NeedsRefresh` ack; команда не исполняется (`ModEntry.Update.cs:948-959`).
4. Для новой операции открываются `MpOpContext.BeginOp`, `SetPlannedTouched`,
   `NetSession.BeginOpBuffer()` и `MutationJournal.Open()` (там же).

`NetSession.BeginOpBuffer` собирает исходящие кадры, порождённые этой
операцией. Они не уходят пирам, пока операция не применена; при отказе/
отложении буфер выбрасывается. Буфер реализован через
`[ThreadStatic] _opBufferActive` и потому относится только к главному потоку
(`NetSession.Outbox.cs:20-26,1047-1054`).

### 5.4. `Handle`: направление, права, обработчик

`Dispatch.Handle` (`ModEntry.Dispatch.cs:10-51`):

1. `DirectionAccepts(msg.Type)` — хост/`HostApplySide` или клиент в
   соответствии с `MessageClassification.DirectionOf`.
2. Если `HostApplySide && !ReplayingJournal`:
   `PermissionDeniedReasonOf(msg.Type)` берёт `MessageClassification.PermissionOf(type)`
   и сверяет флаг `Permissions.*`. Отказ → `MpOpContext.Reject(reasonId)` и
   выход. `HostApplySide` — это живой хост или crash-replay
   (`ModEntry.cs:398-415`); во время replay проверка намеренно пропущена.
   `Permissions.Check` — это **клиентская** подсказка, на хосте она всегда
   true и не является воротами (`src/VoxelTycoonMP/Ownership/Permissions.cs:122-136`).
3. По `_msgHandlers[Type]` вызывается обработчик. Единственный источник
   направления/флагов/требуемого права — таблица
   `MessageClassification` (`src/VoxelTycoonMP.Net/Protocol/MessageClassification.cs`);
   `ModEntry.EnsureMsgHandlers` строит обработчики, а статический конструктор
   таблицы проверяет полноту и соответствие.
4. Обработчики валидируют конкретику: существование объекта, владение
   компанией/авторством через `OwnershipPolicy`, баланс, лимиты. Многие
   дополнительно читают `Permissions.*` напрямую (например,
   `ModEntry.Intents.cs:78,192,354`, `MiscIntents.cs:186,406`). Поэтому
   защита — это не только таблица: она состоит из таблицы **и** проверок
   конкретного обработчика.
5. Обработчик мутирует мир/реестры и сообщает исход через `MpOpContext`
   (`Reject`, `Fail`, `DeferApply`, `Partial`). Исключение в `Handle`
   ловится в `ProcessInboxMessage` (`handleSucceeded=false`) и ведёт к
   ветке `Failed`.

Гостевые «команды» и хостовые подтверждения — это разные классы сообщений.
Для подтверждений мира на клиенте `ProcessInboxMessage` открывает
`MpOpContext.BeginApply()` и после `Handle` вызывает
`FinishClientConfirmation` (`ModEntry.Update.cs:705-758,1121-1144`):
успешное применение снимает `PendingCommands`, обновляет
`MultiplayerState.ClientWorldSeq`, отложенное кладёт в deferred-confirmation
очередь; исключение/`Failed` уводит в `WorldRecovery.BreakClientApply`.

### 5.5. `CompleteHostOperation`: публикация, откат, ack

`CompleteHostOperation` (`ModEntry.Update.cs:973-1116`) получает
`MpOpContext.ResolveResult(handleSucceeded)`:

| Исход | Что делает хост |
|---|---|
| `Applied` | `ObjectVersions.BumpAll(ActualTouched)`; `EndOp`; `OperationStreams.Complete(applied:true)`; `OpJournal.Append(worldSeq, json)`; `FlushDeferredRebuildJournals`; `NetSession.EndOpBuffer(flush:true, worldSeq)`; `SendAck(Ok, worldSeq, reason)` |
| `Deferred` | `EndOpBuffer(false)` (выбросить исходящие); `EndOp`; `OperationStreams.Defer`; `EnqueueDeferredCommand` (64 всего, 16 на PeerKey, 8/4 МиБ, TTL 300 с), при переполнении — `Rejected` ack; отложенные rebuild-журналы отбрасываются; ack пока не отправляется |
| `Rejected` | `EndOpBuffer(false)`; `OperationStreams.Complete(false)`; rebuild-журналы отбрасываются; ack `Rejected(reason)`; **Rollback не выполняется** |
| `Failed` | то же + `MutationJournal.Rollback()`; успех → info «rolled back — honest failure»; неуспех → `MpTaint.Begin(...)` (дальше команды блокируются); ack `Rejected` |

Терминальный ack отправляется `CommandPipeline.SendAck` (`OperationResult` с
`OpSeq`, `JoinNonce`, кодом, `WorldSeq`, `RejectReason`, `ActorPlayerId`).
`OperationResult` относится к World-полосе и идёт в high-priority очередь
пира; исходящие подтверждения мира из `EndOpBuffer(flush:true)` ставятся в
очередь раньше ack. На клиенте `OnAck` обновляет `PendingCommands` и может
сдвинуть `ClientWorldSeq`; подтверждения мира разбираются отдельно.

В `catch` пост-обработки хост повторяет уборку (`EndOpBuffer(false)`,
`MpOpContext.EndOp`), при `!outcomeSettled` пытается откатить либо ставит
taint и шлёт терминальный `Rejected` ack; `MutationJournal.Close()` — в
`finally` (`ModEntry.Update.cs:1064-1115`). Это защищает от оставления
  журнала открытым, но не превращает откат в полный: см. §8.2.

### 5.6. Отложенные команды и повтор

`EnqueueDeferredCommand` кладёт команду в `_deferredCommands`; не более 64
всего, 16 на `PeerKey`, 8/4 МиБ и TTL 300 с. Проверка квоты пира идёт до
добавления записи; `false` закрывает операцию как `Rejected` в
`CompleteHostOperation`; `patchtest --deferred-quota` проверяет A/B и
освобождение слота после удаления записи. `RetryDeferredCommands` на главном
потоке раз в 10 с делает
`ExecuteGatedRetry`: `BeginOp`, проверка версий, `BeginOpBuffer`,
`MutationJournal.Open`, `Handle`, та же лестница Applied/Failed. Повтор
вызывает `Handle` напрямую (не через `HostCommandAdmitted`), но перед
`RetryDeferred` действует контекстная политика: `SessionController.CanSubmitCommands`
и `HostPeerRegistry.Find(peerKey)?.Phase == HostPeerPhase.Ready`; если пир
больше не Ready или хост не Hosting, запись снимается, операция закрывается
как `Rejected`, шлётся один терминальный ack. В окне `KeepForRecovery` фаза
остаётся Ready, а поток/ключ пира сохраняются намеренно, поэтому pending
deferred может ретраиться в пределах TTL; после `Remove`/ухода из Ready —
отменяется. Перед `Handle` в `ExecuteGatedRetry` вызывается тот же
`CheckHostCommandGate` (payload-капы + `WorldInstanceId`), и при отказе
запись также снимается/закрывается с одним `Rejected` ack; таблица прав в
`Handle` продолжает действовать, при смене прав есть
`RevalidateDeferredAgainstPermissions`. Просроченная команда получает
`DeferredExpired` (`patchtest --deferred-gate` проверяет payload-кап, чужой
мир и не-Ready без вызова Handle/одним ack;
`ModEntry.Dependencies.cs:68-210`, `ModEntry.DeferredConfirmations.cs:528-575`).

### 5.7. Исходящая очередь и транспорт

Отправка из обработчика/`EndOpBuffer` попадает в пер-пировые ящики
`PeerOutboxes` с high/low очередями. Их разбирает один фоновый поток
`VTMP-Outbox` (не более 8 элементов на пира за проход; low-очередь получает
квоту, если не пуста; при простое `Thread.Sleep(1)`). Для TCP есть отдельные
write-потоки на соединение, для Steam — вызовы SNS; «отправлено» означает
«передано транспорту», а не «доставлено/сохранено». При ограничениях SNS
кадр паркуется до 120 с; TCP при переполнении отправки/таймауте закрывает
соединение (`NetSession.Outbox.cs:204-229,594-689`, `TcpPeerConnection.cs`).

## 6. Многопоточность и очереди

| Исполнитель | Что делает | Что трогает |
|---|---|---|
| **Unity main thread** (`ModEntry.OnUpdate`) | все сабсистемы, `PumpInbox`, декодирование, `BeginHostOperation`/`Handle`/`CompleteHostOperation`, `MpOpContext`, `MutationJournal`, `OperationStreams`, `OpJournal.Append`, outbox enqueue, deferred retry, краш-реплей; опрос Steam SNS (`SteamSnsTransport.Tick`) | всё авторитетное состояние, все `Handle`, все Unity-объекты |
| **TCP `ReadLoop`** (на соединение) | читает длину+кадр (максимум 32 МиБ), вызывает `OnFrameReceived` → кладёт JSON в `Inbox`/бинарные очереди | только очереди; не исполняет команды |
| **TCP Accept/`WriteLoop`** | принимает соединения, отправляет байты из backlog | соединение/очередь |
| **`VTMP-Outbox`** (один на процесс) | разбирает `PeerOutboxes`, передаёт кадры транспорту, ведёт parked/deadline | общие ящики/счётчики, транспортные send-колбэки |
| **`VTMP-OpJournal`** | пишет/флашит журнал на диск, обрабатывает отложенное усечение | только файл журнала + свои структуры |
| **`VTMP-SaveSync` pump** | до загрузки мира клиента владеет Inbox: `Hello`/оффер/сейв-чанки; игровые сообщения парковит; при передаче раскладывает `ParkedHead` | `Inbox`, `ParkedHead`, `SaveSync`-состояние |
| **SaveSync send/receive/export и др.** | чтение/передача/приём сейва, временные файлы, precompress, экспортные офферы | файлы сейвов/очереди; не `Handle` команд |
| **AutoDiscovery** | UDP broadcast/listen в LAN, поиск хостов | сеть/локальные списки; входящие пакеты недоверенные |
| **Прочие фоновые** | `ReconnectDriver`, зоны/флот-ресурсы, `LiveTest`-лагDelayer и т.п. — только со своими очередями/файлами | не изменяют мир из фона |

Правила, которые из этого следуют и на которые опирается код:

- **Unity-объекты и `Handle` — только главный поток.** Фоновые потоки
  сериализуют/шлют кадры или пишут файлы, а не вызывают игровые API.
- **Inbox/ParkedHead — `ConcurrentQueue`**; порядок важен: главный поток
  читает `ParkedHead` раньше `Inbox`. `SaveSync.PumpOwnsInbox` —
  `volatile bool`; его смена возвращает владение Inbox главному потоку.
- **`[ThreadStatic] _opBufferActive`** означает: исходящие, отправленные из
  фонового потока во время операции, в `EndOpBuffer` не попадут. Поэтому
  отправка во время операции должна идти с главного потока.
- **Нет одного общего lock на всё.** `OperationStreams` и `PendingCommands`
  имеют собственные `_gate`; `SharedState.GetOrCreate` синхронизируется на
  `AppDomain.CurrentDomain`; `OutboxWorkerGate` защищает запуск/остановку
  воркера. При этом `MpOpContext`, `MutationJournal`, `Permissions`,
  `OpJournal` — обычные статические структуры без общей блокировки: их
  корректность держится на том, что команды идут только из главного потока.

Межпоточный обмен намеренно ограничен BCL-контейнерами. При этом
`Inbox` — неограниченная очередь JSON-строк, а главный поток разбирает
максимум 100 сообщений за кадр (`ModEntry.Update.cs:665`): при шторме кадров
очередь растёт, память и задержка ответа не ограничены сверху.

## 7. Инварианты

Это проверяемые утверждения, а не пересказ устройства. «Держится» значит: в
коде на этом срезе не найдено противоречия и/или есть указанный тест; это не
формальное доказательство. «Не доказан» — механизм не гарантирует утверждение
или нет достаточной проверки. `D-N` — долг из §8.2; `T-N` — угроза из
[THREAT_MODEL.md](THREAT_MODEL.md).

| ID | Утверждение | Где обеспечивается | Чем проверяется | Статус |
|---|---|---|---|---|
| **I-1** | Живое сообщение исполняется только стороной из `MessageClassification`: `ToClient` не исполняется хостом, `ToHost` — клиентом. Исключение: `HostApplySide` (crash replay) для `ToHost`. | `Dispatch.DirectionAccepts`, `MessageClassification.DirectionOf` | `patchtest` core: `CheckMessageClassification`, проверки `MSGCLASS`/`MSGDIR`; `verify_all` | держится |
| **I-2** | Сетевые команды изменяют авторитетный мир только на Unity-главном потоке, внутри `BeginHostOperation` → `Handle` → `CompleteHostOperation`; фоновые потоки только кладут байты/строки в очереди, шлют или пишут файлы. | `ModEntry.OnUpdate`, `PumpInbox`, устройство потоков из §6 | автоматического thread-guard/теста нет; проверяется чтением кода и живыми прогонами | держится по коду; автопроверки нет |
| **I-3** | Таблица классификации покрывает каждый `MsgType`; `Command` не бывает `ToClient`; `Permission` задан только у команд; World-полоса не назначена `ToHost`; авторитетные хостовые типы не принимаются от гостя. | статический конструктор `MessageClassification`, `patchtest` core | `CheckMessageClassification` в `patchtest/Program.cs:381`; `verify_all` | держится |
| **I-4** | На живом хосте (не replay) команда с назначенным правом отклоняется до обработчика, если соответствующий флаг `Permissions.*` выключен. | `Dispatch.Handle` → `PermissionDeniedReasonOf` → `MpOpContext.Reject` | `patchtest --permissions`: все 36 команд, 35 с правом, каждый тип с правом отвергается при выключенном поле; `None` ровно один — `RemovalCancel`; source-level assert проверяет вызов `PermissionDeniedReasonOf(msg.Type)` внутри `if (HostApplySide && !ReplayingJournal)` в `Handle` | держится по коду и source-level assert: соответствие permission → reason-id доказано таблично, вызов из `Handle` подтверждён статически; runtime-диспетчер тестом не исполнялся. `None`-команда держится на `RemovalPlanStore.Get(planId, peerKey)` (чтение кода, D-9) |
| **I-5** | Каждая разрешённая команда дополнительно проверяет владение компанией/авторство, баланс и состояние объекта в своём обработчике. | обработчики `ModEntry.Handlers*`, `OwnershipPolicy.CanModify` | `docs/PERMISSION_MATRIX.md` перечисляет код-проверки для 36 команд; автоматических негативных тестов владения/баланса почти нет | не доказан (D-9, T-2) |
| **I-6** | В пределах потока/мира одна команда с ключом `(peerKey, JoinNonce, OpSeq)` и тем же hash применяется не более одного раза. Другой hash при том же ключе даёт `ContentMismatch`; повтор применённой возвращает прежний `WorldSeq`; конкурентный повтор молчит (`DuplicatePending`); новый мир сбрасывает потоки. | `OperationStreams` + `BeginHostOperation`/`CompleteHostOperation` | `patchtest/Program.cs:719` (`CheckOperationStreamsSemantics`): applied/pending/rejected/ContentMismatch/deferred/RetryDeferred/world reset | держится в памяти копии мира; не переживает `OnWorldStarted` (так задумано) |
| **I-7** | Хост до `Begin` отклоняет команду чужого мира (`WorldInstanceId`) и `OpSeq`, не помещающийся в 40 бит. | `BeginHostOperation` (`ModEntry.Update.cs:906-965`) | отдельных автотестов на эти две ветки не найдено | держится по коду; автопроверки нет |
| **I-8** | Только `ApplyResult.Applied` публикует буфер, увеличивает `WorldSeq`, обновляет `ObjectVersions` и добавляет запись в `OpJournal`. `Deferred`/`Rejected`/`Failed` не публикуют буфер и не двигают `WorldSeq`. | `CompleteHostOperation`, `MpOpContext.ResolveResult`, `OperationStreams.Complete`, `OpJournal.Append`, `NetSession.EndOpBuffer` | unit-проверки `OperationStreams` и `MpOpContext.Fail`/`PartialApply`; полного интеграционного теста `CompleteHostOperation` нет | держится по коду; end-to-end тест не найден |
| **I-9** | После `Failed` (исключение обработчика, `PartialApply` или `Fail`) хост пытается откатить мутации; если откат невозможен/неполон — `MpTaint` блокирует команды. `Rejected` сам по себе не откатывает уже сделанные мутации. | `CompleteHostOperation`, `MutationJournal.Rollback`, `MpTaint.Begin` | `CheckMutationJournalSemantics` (`patchtest/Program.cs:647`) покрывает семантику журнала; сквозного теста handler→rollback/taint нет | держится с оговорками D-8; полный набор инверсий не гарантирован |
| **I-10** | Исходящие кадры, порождённые операцией, не попадают в outbox до `EndOpBuffer(flush:true)`; буфер реализован через `[ThreadStatic] _opBufferActive` и потому действителен только для главного потока. | `NetSession.BeginOpBuffer/EndOpBuffer`, `NetSession.Outbox.cs` | автотеста на буфер не найдено | держится по коду; автопроверки нет |
| **I-11** | В слотах `SharedState` лежат BCL-значения/контейнеры либо хендлы типов общих сборок (например `UnityEngine.Transform`, Steamworks-структуры), одинаково понятные всем копиям; объекты типов мода запрещены. | комментарий-контракт `SharedState`; `NetSession`; `TrackBuildSync.FlattenUndoStore` хранит BCL `Dictionary<long,int[]>` под общим gate; `MpRemovalConfirmWindow` больше не в слоте | `patchtest --session-reset`: BCL-слот flatten undo, round-trip/capacity/Reset; `RunSharedStateTests` — `ConcurrentQueue`; source-level scanner проходит по всем `SharedState.Get/GetOrCreate<T>` и inline `Set(new ...)` и допускает только BCL/общие хендлы | держится по известным слотам: оба нарушения D-5 исправлены; новые прямые типы ловит сканер, непрямой `Set` через переменную требует ревью |
| **I-12** | `SharedState.GetOrCreate(key, ...)` в пределах процесса возвращает один и тот же объект для одного ключа; lock общий на `AppDomain`. | `SharedState.GetOrCreate` | `RunSharedStateTests`: два вызова с разными фабриками дают один объект; Gate тоже | держится для BCL-теста; кросс-копийный случай типов мода не проверен (D-5) |
| **I-13** | Новое изменяемое статическое поле мода не может появиться без строки в `tools/static_state_baseline.txt`: `patchtest --statics` падает. | `patchtest/Features/StaticStateTests.cs` + baseline (825 имён) | `verify_all` → `--statics` | держится как ratchet; не доказывает, что поле сбрасывается |
| **I-14** | `ResetStaticSessionState` очищает всё пер-сессионное статическое состояние перед/после смены мира и потери хоста. | ручной список `ModEntry.ClientSession.cs`; все шаги, включая ранние, идут через `RunResetStep`; добавлены `TrackBuildSync.ResetSessionState` (он вызывает `Reset` и `FlattenUndoStore.Reset`); `Permissions.Reset`; часть подсистем имеет свои Reset | `patchtest --session-reset`: падение одного шага не отменяет следующий; `TrackBuildSync.Reset` от Harmony-финализатора сохраняет незавершённый flatten undo; `ResetSessionState` и фактический `ResetStaticSessionState` чистят join-gate/`TrackBuildSync`/flatten undo/`Permissions`; baseline — только храповик | держится частично; **не доказан полностью (D-15)**: ручной список, `SharedState` без ClearAll, `MpMeta`/`MpWorldSave`/часть UI и счётчиков живут дольше сессии |
| **I-15** | Клиент в активной сессии не сохраняет авторитетный мир локально: ручной сейв блокируется, автосейв подавляется; авторитетный слот пишет хост. (Клиентский кэш отключён.) | `SaveManager_Save_Patch.Prefix`, `SaveManager_Autosave_Patch`, `MultiplayerState.ClientCacheEnabled=false`, `SaveSync` | автоматического теста сейв-гарда не найдено; проверяется кодом и живыми прогонами | держится по коду; автотеста нет |
| **I-16** | Crash replay применяет только непрерывный хвост `.opsjournal` после `LastSavedWorldSeq`; при разрыве последовательности хвост отклоняется, мир остаётся на сейве. Replay намеренно не проверяет permission/balance/ownership. | `ReplayJournalAfterCrash`, `OpJournal.ReplayCoversFrom`, `Handle` с `ReplayingJournal=true` | автотеста replay журнала не найдено | держится по коду в части непрерывности; полнота восстановления не гарантирована (D-7) |

## 8. Сброс состояния и известные отклонения (долги)

### 8.1. Как устроен сброс

`ModEntry.ResetStaticSessionState` (`src/VoxelTycoonMP/ModEntry/ModEntry.ClientSession.cs`)
вручную перечисляет десятки подсистем: реестры городов/науки/превью,
деferred-команды/подтверждения, dependency recovery, ghost relay, fleet/world
resync, time sync, `MpOpContext`, `ObjectVersions`, `NetSession.ResetOrderState`,
идентичность/счётчики операций, `MutationJournal`, chronicle, `CompanyClient`,
`TrackBuildSync.ResetSessionState` (включая `FlattenUndoStore`), `Permissions`,
track/demolition/signal/terraform/route/task/vehicle/removal/dependency/
production/stats/city growth. Каждый шаг, включая ранние, идёт через
`RunResetStep`; ошибка одного шага не отменяет остальные. `patchtest
--session-reset` проверяет изоляцию шага и фактический сброс представителей
(join-gate, `TrackBuildSync`, flatten undo, `Permissions`). `TrackBuildSync.Reset`
из Harmony-финализаторов инструмента отменяет только захват и НЕ стирает
ожидающие flatten undo. Вызывается из
`LeaveSession`, `HandleHostDisconnected`, `EndHosting`, переключения
клиентского мира.

**Что это не гарантирует:**

- Данные в `SessionData`, `WorldSessionData`, `PartyData` и `WorldData` забываются сами. Остальное
  `ResetStaticSessionState` не «сканирует»: это короткий ручной список (допуск, права, окна, `SharedState`);
  `tools/static_state_baseline.txt` — храповик на 825 имён, а не
  доказательство сброса/корректности.
- Ранние сбросы больше не являются особой зоной без `try`: все идут через
  `RunResetStep`. Это защищает от обрыва цепочки, но не превращает ручной
  список в доказательство полноты.
- `SharedState` — процессные слоты без `ClearAll`. Часть счётчиков
  (`_nextPlayerId`, peer-key/session-id) живёт намеренно дольше сессии;
  `ResetIdentity` чистит не всё. Оставшиеся слоты/счётчики — постоянный
  источник риска протечки между хостами/мирами.
- `MpMeta` (`_cache`, `Current`, whitelist/authorship/identities/chronicle)
  и `MpWorldSave._slot*` — обычные статики/файлы со своим временем жизни;
  `ResetStaticSessionState` их не очищает. `MpMeta` принадлежит текущему
  сейву/миру, но её `Current` и кэш переживают сессию в пределах копии.
- `OperationStreams`, `PendingCommands`, `MpOpContext`,
  `MutationJournal`, `OpJournal` — per-copy статики (не `SharedState`);
  сброс/переинициализация у них своя. Это нормально для копии мира, но
  значит, что копия меню и копия мира могут видеть разные значения.

### 8.2. Известные хрупкие места и отклонения

Это не список «как задумано», а фактически видимые ограничения. Пометка
`[код]` — подтверждено чтением, `[владелец]` — сообщено владельцем после
проверки на свежем клоне.

| # | Отклонение / долг | Последствие |
|---|---|---|
| D-1 | `[владелец; минимальный закрыт]` В репозитории есть hosted CI `.github/workflows/hosted-static.yml`: Ubuntu, .NET 9, сборка `tools/local_names`, `tools/modernize`, `tools/wrap_lines`, `git diff --check` (для push — весь диапазон `event.before...HEAD`), `py_compile` Python-скриптов и `gen_locales.py --check`. `contents: read`, actions закреплены по SHA, настроена concurrency. В ruleset `main` добавлен required status check `static` от GitHub Actions (`integration_id` 15368), поэтому красный hosted-гейт блокирует merge. | Hosted-гейт намеренно узкий: `protocoltest`, `patchtest`, статический аудит и `verify_all` в него не входят — им нужны игровые DLL (D-3); полный гейт остаётся локальным/self-hosted. |
| D-2 | `[код; исправлено]` `tools/gen_locales.py` считает корнем репозиторий (`parents[1]`) и читает `src/` из репозитория, а не `mp_poc_work/src`. Для обычной генерации принимает `--game-dir PATH`; target `MpLocaleFiles` передаёт туда `$(GameDir)`, поэтому работает и документированная сборка с `-p:GameDir="C:\...\VoxelTycoon"`. Без `--game-dir` обычный запуск использует папку игры рядом с репозиторием. `--check` проверяет только инварианты RU/EN, reason-id и ключей по `src/`: не требует игру, `Content/base/localization` или `mp_poc_work` и ничего не пишет. | Hosted `--check` проверен на изолированной копии без `Content` и `mp_poc_work`; генерация с внешним `--game-dir` проверена на временной папке игры с локалями. Заодно удалены девять реально неиспользуемых ключей `mp_ct_*` в RU/EN, которые старый запуск по устаревшему `mp_poc_work/src` не замечал. |
| D-3 | `[владелец]` `protocoltest` ссылается на `VoxelTycoonMP.dll` и тянет UnityEngine/Steam/Newtonsoft из ManagedDir. Статический аудит (`ModWorkspace`) загружает игровые DLL и ждёт NuGet reference assemblies. | `protocoltest`, `patchtest`, статический аудит и `verify_all` нельзя просто запустить в Ubuntu GitHub-hosted; hosted workflow намеренно их не вызывает, пока они не развязаны от игры. |
| D-4 | `[код]` `Design: one main-thread command pipeline` держится на дисциплине. `OperationStreams`, `MpOpContext`, `MutationJournal`, `Permissions` — обычные статики; общего lock нет. | Фоновый вызов `Handle`/изменение мира сломает инварианты. `[ThreadStatic] _opBufferActive` не покрывает отправку из фоновых потоков. |
| D-5 | `[код; исправлено]` `SharedState.GetOrCreate<T>` проверяет `is T`; `TrackBuildSync.FlattenUndoStore` хранит в слоте BCL `Dictionary<long,int[]>`, операции идут под общим AppDomain-gate, `ResetSessionState` очищает словарь (а `Reset` из Harmony-финализаторов его НЕ трогает). `RemovalConfirmDialog` перенёс `MpRemovalConfirmWindow` из `SharedState` в обычные static-поля своей копии. `patchtest --session-reset` содержит source-level сканер `SharedState.Get/GetOrCreate<T>` и inline `Set(new ...)`. | D-5 закрыт для обоих найденных нарушений; `UnityEngine.Transform` в `MpSettingsTab` разрешён как хендл общей сборки движка. Новые прямые generic-Set/Get-типы ловит сканер; непрямые значения через переменную всё ещё требуют ревью. |
| D-6 | `[код; смягчено]` Inbox и `ParkedHead` ограничены: 4096 сообщений/8 МиБ на пира и 65536/64 МиБ на процесс; бюджет освобождается при потреблении. Входящие кадры гостя ограничены общим token bucket (256 сообщений/8 МиБ burst, 128 сообщений/с и 2 МиБ/с) и 8-МиБ транспортным лимитом до аллокации; JSON ограничен 8 МиБ и глубиной 64; join-gate — 8 МиБ на пира; deferred-команды — 4/8 МиБ; непринятых TCP-соединений — не более 16 всего и 4 с одного IP. Bucket живёт по нормализованному IP до аутентификации и по SteamId после, с idle-TTL 600 с: реконнект не даёт свежий burst. Остаток: общий bucket не заменяет throttle конкретных обработчиков (T-6); лимиты начальные и не проверены враждебным fuzz; отдельного ограничения скорости accept нет; клиентские deferred-confirmations и прочие удерживающие буферы не покрыты. | Шторм от гостя ограничен по памяти, числу соединений и темпу; долгая загрузка может отбросить часть команд по бюджету (в живом прогоне с двумя гостями не наблюдалось). Отдельные тяжёлые обработчики всё ещё требуют аудита T-6. |
| D-7 | `[код]` `OpJournal.Append` лишь кладёт запись в ring и будит writer; `CompleteHostOperation` отправляет ack и публикует кадры до синхронной записи на диск. | Падение процесса между ack и flush теряет запись восстановления; частичный хвост журнала обрезается при загрузке. При >16384 неотфлашенных записей журнал делает `ResetWorld`, после чего `Append` может молча ничего не писать. |
| D-8 | `[код]` Откат `MutationJournal` поддерживает ограниченный набор инверсий; непокрытая мутация помечает журнал incomplete → `MpTaint.Begin`. `Rejected` после мутации не откатывается. Восстановленные снесённые здания — «оболочки» без буферов производства/хранилищ. | Частичный сбой может заблокировать команды до перезахода/восстановления; откат не равен транзакционной атомарности. |
| D-9 | `[код; частично доказано]` Проверка прав — это `MessageClassification.PermissionOf` + отдельные проверки обработчиков; есть команды с `MsgRequiredPermission.None` (RemovalCancel), а `Permissions.Check` на хосте — no-op. `patchtest --permissions` проверяет соответствие permission → reason-id для всех 36 команд, полноту enum и source-level assert вызова `PermissionDeniedReasonOf(msg.Type)` внутри `if (HostApplySide && !ReplayingJournal)` в `Handle`; `docs/PERMISSION_MATRIX.md` фиксирует владение/баланс как код-прочитано. Недействительный повтор отложенной команды идёт в `Handle` напрямую, минуя `HostCommandAdmitted`, но общий `CheckHostCommandGate` (payload-капы + `WorldInstanceId`) вызывается на повторном пути до `Handle`; контекстная политика отменяет deferred вне Hosting/Ready; решение `ShouldRunDeferredRetry` (блокировка при `MpTaint.CommandsBlocked`) покрыто тестом, вызов из `RetryDeferredCommands` — чтением кода; отзыв права закрывается `RevalidateDeferredAgainstPermissions` (покрыто тестом). | Соответствие permission → reason-id доказано таблично, вызов из `Handle` — source-level assert; runtime-диспетчер не исполнялся. Ownership/balance в основном не покрыты автотестами и зависят от каждого обработчика. Аудит должен идти по всем `MsgType`, а не только по «командам с правом»; общие payload/world-ворота теперь действуют и на повторе. |
| D-10 | `[код]` Права — один глобальный набор на сессию, а не per-player. По умолчанию все права true, whitelist включён с пустым списком; `AcceptSaveRequests` по умолчанию false. | Доверенный гость с разрешениями получает широкий доступ; granularity только на уровне гостей в целом. |
| D-11 | `[код]` TCP LAN: plaintext, без TLS/MAC/подписи; если Steam недоступен, `SteamAuth` пропускает без тикета. Steam SNS полагается на identity Steam; тикет в основном guest→host. | LAN-наблюдатель может читать/менять трафик; host impersonation для LAN не аутентифицируется модом (см. THREAT_MODEL). |
| D-12 | `[код]` SaveSync проверяет MD5 из собственного оффера хоста; это только обнаружение случайного повреждения. Клиентский `SaveOffer`/чанки принимает как данные хоста. | Целостность не защищена от вредоносного хоста/активного MITM; парсер сохранения — доверенная поверхность. |
| D-13 | `[код]` AntiTamper сверяет SHA-256 **своей** DLL и сравнивает `AssemblyHash` из `Hello` с хешем хоста. Код открыт, релиз не обфусцируется и срока действия не имеет; это не барьер против изменения. | Изменённый клиент может прислать ожидаемый хеш; это защита от случайной сборки/несовпадения, не security-контроль. |
| D-14 | `[код]` `OpJournal` — локальный plain-файл без MAC; replay запускается до хостинга и намеренно пропускает permissions/balance/ownership; проверяется только непрерывность последовательности/парсинг. | Подменённый локальный журнал может провести операции в обход проверок; защита только от потери/повреждения, не от локального владельца файла/администратора. |
| D-15 | `[код; частично исправлено]` Ранние сбросы теперь идут через `RunResetStep` и не прерывают остальные шаги; `TrackBuildSync.ResetSessionState` (`Reset` + `FlattenUndoStore.Reset`) и `Permissions.Reset` добавлены в reset. `TrackBuildSync.Reset` из финализаторов инструмента не стирает незавершённые flatten undo. Остаётся: ручной список не сканирует все статики, `SharedState` без ClearAll, `MpMeta`/`MpWorldSave`/часть UI и счётчиков живут дольше сессии. | Часть известных утечек закрыта; полного доказательства «каждое пер-сессионное поле сброшено» нет. |
| D-16 | `[код]` `MapOverlayController` держит свои статические кэши/счётчики и сбрасывается собственным `ResetWorld`/`Shutdown`; `FullMapEnabled=false`. | Карта не участвует в авторитетном состоянии; полная карта — отключённый код-путь. |
| D-17 | `[код]` UI маршрутизируется из первой загруженной копии (`MpUiRoute`), потому что engine не может `AddComponent` для типов поздней копии. | Оконные статики/события принадлежат первой копии; копия мира не должна рассчитывать на свои статические обработчики UI. |
| D-18 | `[README]` Известные игровые ограничения: возможны скачки техники на большой скорости, шаговые полосы производства, долгий вход в большой мир, большие сносы отклоняются, обновления игры ломают UI/мод. | Это известные ограничения продукта, не скрываются этим документом. |

## 9. Что проверяется и где смотреть

| Проверка | Что покрывает | Ограничение |
|---|---|---|
| `.github/workflows/hosted-static.yml` | Ubuntu + .NET 9: сборка `local_names`/`modernize`/`wrap_lines`, `git diff --check` против базы изменения, `py_compile` всех tracked `.py`, `gen_locales.py --check` без игры | не запускает `protocoltest`, `patchtest`, статический аудит и `verify_all` — им нужны игровые DLL (D-3) |
| `tools\verify_all.cmd` | Release-сборка, локализация, `patchtest`, `protocoltest`, аудит-гейт, деплой в Content | нужен Windows, игра и локальные зависимости; не hosted CI |
| `tools\fast.cmd` | быстрая сборка без деплоя и `patchtest` | не заменяет полный гейт |
| `patchtest` | контрактные/регрессионные проверки (протокол, guard-ы, permissions, состояния) | часть зависит от игровых DLL и ManagedDir |
| `protocoltest` | протокол/сериализация/очереди | зависит от `VoxelTycoonMP.dll` и игровых DLL |
| `tools\livetest\` | живой прогон с настоящей игрой и сценариями; host/guest, снимки, вердикт | нужен Steam/две копии игры; в production DLL не входит |
| `tools\release\verify_antitamper.ps1` | совпадение штампованного хеша релизной DLL | только против случайной порчи; не security |

При добавлении типа сообщения или изменении полей `NetMessage` сначала
обновляются `MessageClassification`, обработчик в `ModEntry.Handlers*`,
`PROTOCOL.md` и версия протокола; затем прогоняются проверки
(см. `CONTRIBUTING.md` и README). Этот документ не дублирует полный протокол — источник
по сообщениям: [PROTOCOL.md](PROTOCOL.md).

## 10. Карта исходников

| Путь | Назначение |
|---|---|
| `src/VoxelTycoonMP/ModEntry/` | `ModEntry`: главный цикл, `PumpInbox`/обработчики, сессии, сохранения, deferred/recovery, зависимости |
| `src/VoxelTycoonMP/Core/` | `MpOpContext`, `OperationStreams`, `PendingCommands`, `MpJson`, `MutationJournal`, `OpJournal`, утилиты |
| `src/VoxelTycoonMP/Ownership/` | `Permissions`, `OwnershipPolicy`, авторство |
| `src/VoxelTycoonMP/{World,Economy,Vehicles,Contracts,Mods,Steam}/` | синхронизация и модели соответствующих подсистем |
| `src/VoxelTycoonMP.Net/NetSession/` | Inbox/outbox, пиры, приём/отправка, порядок, буферизация операций |
| `src/VoxelTycoonMP.Net/Protocol/` | `NetMessage`, `MsgType`, `MessageClassification`, JSON, коды отказа |
| `src/VoxelTycoonMP.Net/Session/` | `SessionController`, `MultiplayerState`, `SharedState`, `MpMeta`, реестры пиров/игроков |
| `src/VoxelTycoonMP.Net/SaveSync/` | передача сейва, офферы, экспорт, приём, ожидание у двери (`SaveSync.Door.cs`), докачка (`SaveSync.Blocks.cs`, `WorldBlocks.cs`), TransferCopies |
| `src/VoxelTycoonMP.Net/Transport/` | Steam P2P/SNS, TCP, AutoDiscovery, соединения |
| `src/VoxelTycoonMP.Patches/` | Harmony-патчи игры; часть точек входа мы изменяем только через них |
| `src/VoxelTycoonMP.Ui/` | окна/HUD/карта/настройки; UGUI Contracts; не авторитетное состояние |
| `patchtest/`, `protocoltest/` | автоматические проверки (см. §9) |
| `tools/` | сборка, локализация, аудит, релиз, живой стенд |
| `PROTOCOL.md` | протокол и классификация сообщений |

## 11. Открытые вопросы для независимого прохода

Это вопросы, на которые as-is чтение не дало окончательного ответа; они
вынесены в [THREAT_MODEL.md](THREAT_MODEL.md) как гипотезы/задачи, а не как
подтверждённые уязвимости:

- может ли допущенный гость исчерпать память/CPU через неограниченный Inbox
  или дорогие запросы без подходящего throttle;
- все ли `MsgType` с `Command` и `MsgRequiredPermission.None` действительно
  проверяют владение/деньги в обработчиках;
- нет ли обхода таблицы прав через прямой повтор deferred-команды или
  не-командные ToHost-сообщения;
- насколько реален сценарий с `FlattenUndoStore.Shared` во второй копии сборки;
- степень влияния подменяемого локального `.opsjournal` на восстановленный
  мир;
- поведение парсера сохранений и декомпрессора при враждебном хосте/потоке
  (fuzzing/ограничения размеров);
- возможные утечки локальных путей/SteamID/ников через `ShareLogs`.
