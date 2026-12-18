<#
  Читает срок действия из DLL (своей или присланной кем-то) без запуска игры — см. шаг 5
  docs/RELEASE_PROTECTION_PLAN.md.

  Использование:
    powershell -File read_expiry.ps1 -Dll путь\к\VoxelTycoonMP.dll
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll
)
$ErrorActionPreference = 'Stop'

$magic = [byte[]](0x56, 0x54, 0x4D, 0x50, 0x45, 0x58, 0x50, 0x31) # "VTMPEXP1"

$bytes = [IO.File]::ReadAllBytes((Resolve-Path $Dll))

function Find-Bytes([byte[]]$haystack, [byte[]]$needle) {
  $hits = New-Object System.Collections.Generic.List[int]
  for ($i = 0; $i -le $haystack.Length - $needle.Length; $i++) {
    $match = $true
    for ($j = 0; $j -lt $needle.Length; $j++) {
      if ($haystack[$i + $j] -ne $needle[$j]) { $match = $false; break }
    }
    if ($match) { $hits.Add($i) }
  }
  return $hits
}

$hits = Find-Bytes $bytes $magic
if ($hits.Count -eq 0) { throw "Магия VTMPEXP1 не найдена в $Dll — не наша сборка либо слот вырезан" }
if ($hits.Count -gt 1) { Write-Warning "Магия встречается $($hits.Count) раз — беру первое вхождение" }

$offset = $hits[0] + $magic.Length
# [byte] -shl в Windows PowerShell 5.1 сдвигает в 8-битном типе (теряет биты) — приводим к [int] сперва
$packed = ([int]$bytes[$offset] -shl 24) -bor ([int]$bytes[$offset + 1] -shl 16) -bor ([int]$bytes[$offset + 2] -shl 8) -bor [int]$bytes[$offset + 3]

if ($packed -le 0) {
  Write-Host "Срок действия не задан (рабочая сборка без stamp_expiry.ps1)."
} else {
  $year = [int]($packed / 10000)
  $month = [int](($packed / 100) % 100)
  $day = [int]($packed % 100)
  $date = Get-Date -Year $year -Month $month -Day $day
  $expired = (Get-Date).ToUniversalTime().Date -gt $date.Date
  $state = if ($expired) { 'ИСТЁК' } else { 'действует' }
  Write-Host "Срок действия до $($date.ToString('yyyy-MM-dd')) UTC (включительно) — $state"
}
