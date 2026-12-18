<#
  Генератор конфига Obfuscar для релизной сборки мода (шаг 2 плана docs/RELEASE_PROTECTION_PLAN.md).

  Список исключений НЕ ведётся руками: он вычисляется по собранной DLL, поэтому новый DTO / enum / патч
  попадает в исключения сам при следующем релизе.

  Что нельзя переименовывать:
    1. Методы патчей Harmony: Prefix / Postfix / Finalizer / Transpiler — Harmony находит их по имени,
       а параметры (__instance, __result, value, tracksToBuild ...) подставляет по имени.
    2. Поля и свойства типов, которые сериализует Newtonsoft (JSON-сообщения, настройки, мета мира, журналы):
       «плоские» типы — только поля/свойства, без методов, плюс перечисленные вручную ниже.
    3. Члены перечислений (имена могут попасть в файлы/журналы).
    4. Магические методы Unity (Update, Awake, OnDestroy ...): Unity вызывает их по имени.
  Всё остальное переименовывается. Переопределения методов игры Obfuscar не трогает сам
  (ему нужен AssemblySearchPath = папка Managed игры).

  Использование:
    powershell -File gen_obfuscar_config.ps1 -Dll <путь к VoxelTycoonMP.dll> -Out obfuscar.generated.xml
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll,
  [Parameter(Mandatory = $true)][string]$Out,
  [string]$Managed,
  [string]$InDir = 'in',
  [string]$OutDir = 'out'
)

$ErrorActionPreference = 'Stop'
# путь к игре — относительно этого скрипта (mp_poc_work\tools\release -> корень игры), а не жёстко E:\...
if (-not $Managed) { $Managed = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..', '..', 'VoxelTycoon_Data', 'Managed')) }
# Обработчик не должен вызывать командлеты (Test-Path/Join-Path тянут сборки PowerShell -> рекурсия): только .NET
$script:ManagedDir = $Managed
[AppDomain]::CurrentDomain.add_AssemblyResolve([ResolveEventHandler]{ param($s, $e)
  $short = $e.Name
  $comma = $short.IndexOf(',')
  if ($comma -gt 0) { $short = $short.Substring(0, $comma) }
  $p = [IO.Path]::Combine($script:ManagedDir, $short + '.dll')
  if ([IO.File]::Exists($p)) { return [Reflection.Assembly]::UnsafeLoadFrom($p) }
  return $null })

# UnsafeLoadFrom: LoadFrom проверяет зону Windows и отказывает файлу из рабочей
# папки, если она помечена как «Интернет» (0x80131515 / loadFromRemoteSources) —
# для локальной сборки инструмента зона не имеет значения
$asm = [Reflection.Assembly]::UnsafeLoadFrom([IO.Path]::GetFullPath($Dll))
try { $types = $asm.GetTypes() } catch [Reflection.ReflectionTypeLoadException] { $types = $_.Exception.Types | Where-Object { $_ } }

$flags = [Reflection.BindingFlags]'Instance,Static,Public,NonPublic,DeclaredOnly'
$skipFull = New-Object 'System.Collections.Generic.SortedSet[string]'

function ObfName([Type]$t) {
  # Obfuscar: вложенный тип — Outer/Inner
  return $t.FullName.Replace('+', '/')
}

foreach ($t in $types) {
  if ($t.Name -like '<*' -or $t.Name -like '*DisplayClass*' -or $t.Name -like '<>*') { continue }
  if ($t.Namespace -like 'System.*' -or $t.Namespace -like 'Microsoft.*') { continue }

  # (3) перечисления
  if ($t.IsEnum) { [void]$skipFull.Add((ObfName $t)); continue }

  # (2) плоские типы данных: поля есть, методов нет
  $methods = $t.GetMethods($flags) | Where-Object {
    -not $_.IsSpecialName -and $_.Name -notlike '<*' -and $_.Name -notin 'ToString', 'Equals', 'GetHashCode' }
  $fields = $t.GetFields($flags) | Where-Object { $_.Name -notlike '<*' -and -not $_.IsStatic }
  if (-not $t.IsInterface -and -not $t.IsAbstract -and $methods.Count -eq 0 -and $fields.Count -gt 0) {
    [void]$skipFull.Add((ObfName $t)); continue
  }
  # атрибуты сериализации на самом типе или на его членах
  $hasJson = [bool]($t.CustomAttributes | Where-Object { $_.AttributeType.Name -match 'Json|DataContract' })
  if (-not $hasJson) {
    $hasJson = [bool]($t.GetMembers($flags) | Where-Object {
      $_.CustomAttributes | Where-Object { $_.AttributeType.Name -match 'Json|DataMember' } })
  }
  if ($hasJson) { [void]$skipFull.Add((ObfName $t)) }
}

# типы, которые сериализуются, но содержат методы (проверено по MpJson.Deserialize/JsonConvert в исходниках)
$manual = @(
  'VoxelTycoonMP.Net.NetMessage',
  'VoxelTycoonMP.Net.TrackSegmentDto'
)
foreach ($m in $manual) { [void]$skipFull.Add($m) }

# типы, чьи ИМЕНА (и перечисленные члены) сравниваются строкой в коде: GetType().Name == "..." / nameof(...) /
# GetProperty(nameof(...)). Причина — копии сборки, загруженные игрой несколько раз, различаются по
# идентичности типа; поэтому сравнение идёт по имени. Переименование сломало бы такие проверки молча.
$keepTypeNames = @(
  'VoxelTycoonMP.Net.SnsSendLimitException',
  'VoxelTycoonMP.Net.SteamPeerConnection'
)

# (1) патчи Harmony: методы по соглашению об именах
$names = 'Prefix', 'Postfix', 'Finalizer', 'Transpiler', 'TargetMethod', 'TargetMethods', 'Prepare', 'Cleanup'
# (4) магические методы Unity и обратные вызовы по имени
$unity = 'Awake', 'Start', 'Update', 'LateUpdate', 'FixedUpdate', 'OnEnable', 'OnDisable', 'OnDestroy',
  'OnGUI', 'OnApplicationQuit', 'OnApplicationFocus', 'OnApplicationPause', 'OnValidate', 'Reset',
  'OnPointerClick', 'OnPointerEnter', 'OnPointerExit', 'OnPointerDown', 'OnPointerUp', 'OnBeginDrag',
  'OnDrag', 'OnEndDrag', 'OnScroll', 'OnRectTransformDimensionsChange', 'OnTransformParentChanged',
  'OnCanvasHierarchyChanged', 'OnRenderObject', 'OnBecameVisible', 'OnBecameInvisible'
# (5) метод, который другая копия сборки ищет по имени: GetMethod(nameof(SteamPeerConnection.TryGetRttMs)).
# У самого типа SteamPeerConnection сохраняются только имя и свойство Handle, его методы переименовываются
# (сохранить все нельзя: реализации интерфейса IPeerConnection тогда расходятся с самим интерфейсом)
$crossCopy = 'TryGetRttMs'

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<?xml version="1.0"?>')
[void]$sb.AppendLine('<!-- СГЕНЕРИРОВАНО tools/release/gen_obfuscar_config.ps1 — руками не править -->')
[void]$sb.AppendLine('<Obfuscator>')
[void]$sb.AppendLine("  <Var name=`"InPath`" value=`"$InDir`" />")
[void]$sb.AppendLine("  <Var name=`"OutPath`" value=`"$OutDir`" />")
foreach ($v in @(
  @('KeepPublicApi', 'false'), @('HidePrivateApi', 'true'), @('RenameProperties', 'true'),
  @('RenameEvents', 'true'), @('RenameFields', 'true'), @('HideStrings', 'true'),
  @('OptimizeMethods', 'true'), @('SuppressIldasm', 'true'), @('UseUnicodeNames', 'false'),
  @('ReuseNames', 'true'), @('RegenerateDebugInfo', 'false'))) {
  [void]$sb.AppendLine("  <Var name=`"$($v[0])`" value=`"$($v[1])`" />")
}
[void]$sb.AppendLine("  <AssemblySearchPath path=`"$($Managed.Replace('\', '/'))`" />")
[void]$sb.AppendLine('  <Module file="$(InPath)/VoxelTycoonMP.dll">')
# имена самих типов остаются переименованными (JSON их не использует: TypeNameHandling не включён);
# сохраняем только имена полей/свойств/значений перечислений
foreach ($n in $skipFull) {
  [void]$sb.AppendLine("    <SkipField type=`"$n`" name=`"*`" />")
  [void]$sb.AppendLine("    <SkipProperty type=`"$n`" name=`"*`" />")
}
foreach ($n in $keepTypeNames) {
  [void]$sb.AppendLine("    <SkipType name=`"$n`" skipProperties=`"true`" skipFields=`"true`" />")
}
foreach ($n in ($names + $unity + $crossCopy)) {
  [void]$sb.AppendLine("    <SkipMethod type=`"*`" name=`"$n`" />")
}
[void]$sb.AppendLine('  </Module>')
[void]$sb.AppendLine('</Obfuscator>')
Set-Content -Path $Out -Value $sb.ToString() -Encoding UTF8
Write-Host "types skipped (fields/props): $($skipFull.Count); method names kept: $($names.Count + $unity.Count) -> $Out"
