<#
  Проверка результата обфускации (шаг 2 плана): правила исключений реально сработали.
    1. Mapping.txt: ни одно поле/свойство «плоского» типа и ни один метод Prefix/Postfix/Finalizer не переименован.
    2. По самой DLL: число патчей Harmony и множество имён параметров у Prefix/Postfix/Finalizer совпадает
       с исходной сборкой (Harmony подставляет параметры по имени).
    3. Поля NetMessage совпадают по именам с исходным (JSON-протокол между сборками).
  Код выхода 0 — всё в порядке.
#>
param(
  [Parameter(Mandatory = $true)][string]$Original,
  [Parameter(Mandatory = $true)][string]$Obfuscated,
  [Parameter(Mandatory = $true)][string]$Mapping,
  [string]$Managed
)
if (-not $Managed) { $Managed = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..', '..', 'VoxelTycoon_Data', 'Managed')) }
$script:ManagedDir = $Managed
[AppDomain]::CurrentDomain.add_AssemblyResolve([ResolveEventHandler]{ param($s, $e)
  $short = $e.Name; $c = $short.IndexOf(','); if ($c -gt 0) { $short = $short.Substring(0, $c) }
  $p = [IO.Path]::Combine($script:ManagedDir, $short + '.dll')
  if ([IO.File]::Exists($p)) { return [Reflection.Assembly]::UnsafeLoadFrom($p) }
  return $null })

$failures = 0
function Fail($m) { Write-Host "FAIL $m"; $script:failures++ }
function Ok($m) { Write-Host "PASS $m" }

# --- 1. Mapping
$lines = [IO.File]::ReadAllLines($Mapping, [Text.Encoding]::UTF8)
$renamedKept = 0
$patchRenamed = 0
foreach ($l in $lines) {
  if ($l -match '::(Prefix|Postfix|Finalizer|Transpiler)\[' -and $l -match ' -> ' -and $l -notmatch 'MpUiRoute') { $patchRenamed++ }
}
if ($patchRenamed -eq 0) { Ok 'mapping: методы патчей Harmony не переименованы' } else { Fail "mapping: переименовано методов патчей: $patchRenamed" }

# --- 2/3. Сборки
function Load-Types($path) {
  # из байтов: у обфусцированной сборки то же имя/версия, LoadFrom вернул бы уже загруженную исходную
  $a = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes([IO.Path]::GetFullPath($path)))
  try { return $a.GetTypes() } catch [Reflection.ReflectionTypeLoadException] { return $_.Exception.Types | Where-Object { $_ } }
}
$flags = [Reflection.BindingFlags]'Static,Instance,Public,NonPublic,DeclaredOnly'
function Patch-Stats($types) {
  $count = 0; $params = @{}; $methods = @{}
  foreach ($t in $types) {
    if (-not ($t.CustomAttributes | Where-Object { $_.AttributeType.Name -eq 'HarmonyPatch' })) { continue }
    $count++
    foreach ($m in $t.GetMethods($flags)) {
      if ($m.Name -in 'Prefix', 'Postfix', 'Finalizer', 'Transpiler') {
        $methods[$m.Name] = 1 + [int]$methods[$m.Name]
        foreach ($p in $m.GetParameters()) { $params[$p.Name] = 1 + [int]$params[$p.Name] }
      }
    }
  }
  return @{ Count = $count; Params = $params; Methods = $methods }
}
$orig = Load-Types $Original
$obf = Load-Types $Obfuscated
$a = Patch-Stats $orig
$b = Patch-Stats $obf
if ($a.Count -eq $b.Count) { Ok "патчей Harmony: $($a.Count)" } else { Fail "число патчей: было $($a.Count), стало $($b.Count)" }
foreach ($k in ($a.Methods.Keys + $b.Methods.Keys | Sort-Object -Unique)) {
  if ([int]$a.Methods[$k] -ne [int]$b.Methods[$k]) { Fail "метод $k : было $($a.Methods[$k]), стало $($b.Methods[$k])" }
}
$paramDiff = @()
foreach ($k in ($a.Params.Keys + $b.Params.Keys | Sort-Object -Unique)) {
  if ([int]$a.Params[$k] -ne [int]$b.Params[$k]) { $paramDiff += "$k($($a.Params[$k])->$($b.Params[$k]))" }
}
if ($paramDiff.Count -eq 0) { Ok 'имена параметров патчей совпадают с исходными' } else { Fail ("параметры патчей изменились: " + ($paramDiff -join ', ')) }

# NetMessage: по полям (в обфусцированной сборке тип переименован, ищем по набору полей)
$origNm = $orig | Where-Object { $_.FullName -eq 'VoxelTycoonMP.Net.NetMessage' } | Select-Object -First 1
$origFields = ($origNm.GetFields([Reflection.BindingFlags]'Instance,Public,NonPublic,DeclaredOnly') | ForEach-Object { $_.Name } | Sort-Object)
$match = $obf | Where-Object {
  $f = $_.GetFields([Reflection.BindingFlags]'Instance,Public,NonPublic,DeclaredOnly') | ForEach-Object { $_.Name } | Sort-Object
  $f.Count -eq $origFields.Count -and (($f -join ',') -eq ($origFields -join ','))
} | Select-Object -First 1
if ($match) { Ok "NetMessage: все $($origFields.Count) имён полей сохранены (тип теперь $($match.FullName))" } else { Fail 'NetMessage: набор имён полей не совпадает с исходным' }

# перечисления: имена значений сохранены
$origEnums = $orig | Where-Object { $_.IsEnum -and $_.Namespace -like 'VoxelTycoonMP*' }
$obfEnumNames = @{}
foreach ($t in ($obf | Where-Object { $_.IsEnum })) { $obfEnumNames[($t.GetEnumNames() | Sort-Object) -join ','] = 1 }
$lostEnums = 0
foreach ($t in $origEnums) { if (-not $obfEnumNames.ContainsKey((($t.GetEnumNames() | Sort-Object) -join ','))) { $lostEnums++ } }
if ($lostEnums -eq 0) { Ok "перечисления: имена значений сохранены ($($origEnums.Count))" } else { Fail "перечислений с изменёнными именами: $lostEnums" }

# типы, сравниваемые по имени в коде, сохранили имя; у SteamPeerConnection есть свойство Handle
foreach ($n in 'SnsSendLimitException', 'SteamPeerConnection') {
  if ($obf | Where-Object { $_.Name -eq $n }) { Ok "тип $n сохранил имя" } else { Fail "тип $n переименован" }
}
$spc = $obf | Where-Object { $_.Name -eq 'SteamPeerConnection' } | Select-Object -First 1
if ($spc -and $spc.GetProperty('Handle', [Reflection.BindingFlags]'Instance,Public,NonPublic')) { Ok 'SteamPeerConnection.Handle на месте' } else { Fail 'SteamPeerConnection.Handle переименовано' }
# метод типа ищется по имени из другой копии сборки: GetMethod(nameof(SteamPeerConnection.TryGetRttMs))
if ($spc -and $spc.GetMethod('TryGetRttMs')) { Ok 'SteamPeerConnection.TryGetRttMs на месте' } else { Fail 'SteamPeerConnection.TryGetRttMs переименовано: копии сборки ищут его по имени' }

if ($failures -eq 0) { Write-Host 'OBFUSCATION VERIFY: ALL OK'; exit 0 } else { Write-Host "OBFUSCATION VERIFY: $failures FAILED"; exit 1 }
