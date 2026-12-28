<#
  Проба без игры для tools/release/test_all.ps1: загружает сборку мода в .NET, обнуляет слот хэша
  файла в ПАМЯТИ и печатает решение мода:
    Accepts=True|False  — допускает ли хост клиентов, когда его слот хэша пуст
  В рабочей сборке слот пуст по умолчанию: True.
  В релизной сборке (символ VTMP_RELEASE) пустой слот — изменённый файл: False.
  Запуск: powershell -File probe_empty_slots.ps1 -Dll <путь к VoxelTycoonMP.dll>
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll
)
$ErrorActionPreference = 'Stop'
$asm = [Reflection.Assembly]::UnsafeLoadFrom($Dll)
$flags = [Reflection.BindingFlags]'Static,NonPublic,Public'
$tamper = $asm.GetType('VoxelTycoonMP.AntiTamper', $true)
$blob = $tamper.GetField('_blob', $flags).GetValue($null)
for ($i = 8; $i -lt 40; $i++) { $blob[$i] = 0 }
$accepts = [bool]$tamper.GetMethod('AcceptClientHash', $flags).Invoke($null, @(''))
Write-Output ("Accepts=" + $accepts)
exit 0
