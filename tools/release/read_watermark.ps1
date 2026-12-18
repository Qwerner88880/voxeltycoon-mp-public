<#
  Читает метку получателя из DLL (своей или присланной кем-то) без запуска игры и без подключения
  к сети — см. шаг 4 docs/RELEASE_PROTECTION_PLAN.md. Если файл кто-то передал дальше, по этой метке
  видно, с чьей копии он снят.

  Использование:
    powershell -File read_watermark.ps1 -Dll путь\к\VoxelTycoonMP.dll
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll
)
$ErrorActionPreference = 'Stop'

$magic = [byte[]](0x56, 0x54, 0x4D, 0x50, 0x57, 0x4D, 0x30, 0x31) # "VTMPWM01"
$slotLen = 32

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
if ($hits.Count -eq 0) { throw "Магия VTMPWM01 не найдена в $Dll — не наша сборка либо слот вырезан" }
if ($hits.Count -gt 1) { Write-Warning "Магия встречается $($hits.Count) раз — беру первое вхождение" }

$offset = $hits[0] + $magic.Length
$slot = $bytes[$offset..($offset + $slotLen - 1)]
$zero = [Array]::IndexOf($slot, [byte]0)
$len = if ($zero -lt 0) { $slotLen } else { $zero }
$label = if ($len -le 0) { '' } else { [Text.Encoding]::UTF8.GetString($slot, 0, $len) }

if ([string]::IsNullOrEmpty($label)) {
  Write-Host "Метка пуста — это рабочая/небуленная сборка (без stamp_watermark.ps1)."
} else {
  Write-Host "Метка получателя: $label"
}
