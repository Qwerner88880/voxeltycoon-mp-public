<#
  Проба без игры для tools/release/test_all.ps1: загружает сборку мода в .NET, обнуляет слоты
  anti-tamper и срока действия ПАМЯТИ (атака без правки файла) и печатает решение мода:
    Accepts=True|False  — допускает ли хост клиентов, когда его слот anti-tamper пуст
    Expired=True|False  — считает ли копия себя просроченной, когда слот срока пуст
  В рабочей сборке оба слота пусты по умолчанию: True / False.
  В релизной сборке (символ VTMP_RELEASE) пустой слот — изменённый файл: False / True.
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
$expiry = $asm.GetType('VoxelTycoonMP.Net.ReleaseExpiry', $true)
$eblob = $expiry.GetField('_blob', $flags).GetValue($null)
for ($i = 8; $i -lt 16; $i++) { $eblob[$i] = 0 }
$accepts = [bool]$tamper.GetMethod('AcceptClientHash', $flags).Invoke($null, @(''))
$expired = [bool]$expiry.GetProperty('IsExpired', $flags).GetValue($null)
Write-Output ("Accepts=" + $accepts)
Write-Output ("Expired=" + $expired)
exit 0
