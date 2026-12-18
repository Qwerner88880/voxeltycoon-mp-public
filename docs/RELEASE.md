# Сборка релиза

Release-сборка - это не только компиляция. Цели `MpLocaleFiles` и `MpDeploy` в
`src/VoxelTycoonMP.csproj`:

1. генерируют локализацию (`tools/gen_locales.py`) и проверяют её инварианты;
2. собирают копию с символом `VTMP_RELEASE`;
3. запускают `tools/release/workshop.ps1`: обфускация Obfuscar, запись срока действия и
   anti-tamper хэша, проверки результата;
4. кладут готовую DLL в `Content\multiplayer_poc` установленной игры.

## Что нужно один раз

- Windows, установленная Voxel Tycoon, .NET SDK и Python 3.
- Репозиторий лежит внутри папки игры (см. README) либо сборка запускается с `-p:GameDir=...`.
- Obfuscar: `dotnet tool install --tool-path tools\release\.tool Obfuscar.GlobalTool --version 2.2.50`.

## Команды

```bat
dotnet build src\VoxelTycoonMP.csproj -c Release
tools\verify_all.cmd
```

Обе команды собирают и обновляют мод в `Content\multiplayer_poc` игры.
Быстрая сборка без обфускации, деплоя и проверок локализации:

```bat
dotnet build src\VoxelTycoonMP.csproj -c Debug -p:MpSkipDeploy=true
tools\fast.cmd
```

Скрипты релизного конвейера лежат в `tools/release/`: `workshop.ps1` - сборка для Workshop,
`release.ps1` - персональные копии, `obfuscate.ps1` - обфускация и проверки. В рабочем
дереве сгенерированные релизные файлы и `.tool` не версионируются.
