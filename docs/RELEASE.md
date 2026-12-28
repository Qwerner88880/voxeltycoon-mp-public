# Сборка релиза

Release-сборка - это не только компиляция. Цели `MpLocaleFiles` и `MpDeploy` в
`src/VoxelTycoonMP.csproj`:

1. генерируют локализацию (`tools/gen_locales.py`) и проверяют её инварианты;
2. собирают копию с символом `VTMP_RELEASE`;
3. запускают `tools/release/workshop.ps1`: проверка метки релизной сборки, запись хэша файла и
   его сверка на готовой DLL (`src/dist/release/`);
4. кладут готовую DLL в `Content\multiplayer_poc` установленной игры.

## Что нужно один раз

- Windows, установленная Voxel Tycoon, .NET SDK и Python 3.
- Репозиторий лежит внутри папки игры (см. README) либо сборка запускается с `-p:GameDir=...`.

## Команды

```bat
dotnet build src\VoxelTycoonMP.csproj -c Release
tools\verify_all.cmd
```

Обе команды собирают и обновляют мод в `Content\multiplayer_poc` игры.
Быстрая сборка без деплоя и проверок локализации:

```bat
dotnet build src\VoxelTycoonMP.csproj -c Debug -p:MpSkipDeploy=true
tools\fast.cmd
```

Скрипты релизного конвейера лежат в `tools/release/`: `workshop.ps1` - сборка для Workshop,
`release.ps1` - персональные копии с меткой получателя, `test_all.ps1` - их проверка. Код открыт
под MIT, поэтому DLL не обфусцируется и срока действия не имеет: в отчётах об ошибках видны
настоящие имена, а копия работает бессрочно. Хэш файла остаётся: хост и гость сразу узнают о
повреждённой копии или разных сборках. В рабочем
дереве сгенерированные релизные файлы и `.tool` не версионируются.
