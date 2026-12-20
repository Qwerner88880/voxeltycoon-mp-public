# Участие в разработке

Спасибо за интерес! Проект в бете; небольшие понятные изменения приветствуются.

## Сборка и проверки

Репозиторий должен лежать внутри папки установленной Voxel Tycoon (см. README). Быстрый цикл:

```bat
tools\fast.cmd --all
```

Перед PR обязателен полный гейт:

```bat
tools\verify_all.cmd
```

Гейт должен быть зелёным. Он пересобирает Release, генерирует локализацию, обновляет
`Content\multiplayer_poc` игры и запускает `patchtest`, `protocoltest` и аудит.

На каждом PR также запускается лёгкий hosted workflow `.github/workflows/hosted-static.yml`:
Ubuntu + .NET 9, сборка `tools/local_names`, `tools/modernize`, `tools/wrap_lines`,
`git diff --check`, `py_compile` Python-скриптов и `tools/gen_locales.py --check` без игры.
Проверка `static` включена обязательной в ruleset ветки `main`.
Он не заменяет полный `verify_all`: `protocoltest`, `patchtest` и аудит по-прежнему
требуют игровые DLL и запускаются локально/self-hosted.

## Правила

- Не добавляйте в репозиторий `game_full/`, `_decomp/`, ассеты игры, DLL, сохранения, логи,
  скриншоты с личными путями и тестовые SteamID реальных аккаунтов.
- Все строки интерфейса — ключами в `MpStrings` (RU и EN); `tools\gen_locales.py` проверяет
  паритет и полноту ключей.
- Хост — источник правды. Клиент отправляет интенты; изменения мира применяет хост.
- Новый тип сообщения: строка в `MessageClassification`, обработчик с комментарием `// MsgType.X`,
  разбор в `ModEntry.Handlers.cs`. При изменении полей `NetMessage` поднимается версия протокола
  и обновляется `PROTOCOL.md`.
- Состояние сессии — через `SharedState` и сброс в `ModEntry.ResetStaticSessionState`; не
  добавляйте новые `static`-поля без необходимости (это проверяет `patchtest --statics`).
- Не оставляйте пустых `catch`: используйте `MpLog.Swallowed`, `MpLog.Dbg` по делу или
  обрабатывайте ошибку явно.
- Не уменьшайте аудит-базу «подгонкой» `tools/audit_baseline.txt`; уменьшайте число нарушений
  в коде.
- Один PR — одна логическая правка. Приложите, что проверено и как воспроизвести баг.
- При выпуске новой версии обновите `MpLog.ModVersion` и `version.json` в корне: проверка
  обновлений и `patchtest --hygiene` требуют, чтобы они совпадали.

Язык обсуждения: русский или английский.
