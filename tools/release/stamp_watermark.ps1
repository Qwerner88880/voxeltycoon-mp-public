<#
  Шаг 4 плана docs/RELEASE_PROTECTION_PLAN.md: вписывает метку получателя прямо в байты уже
  обфусцированной DLL (без пересборки). Метка — VoxelTycoonMP.Net.ReleaseWatermark._blob:
  8 байт магии "VTMPWM01" + 32 байта под UTF8-строку получателя (остаток — нули).

  Использование:
    powershell -File stamp_watermark.ps1 -Dll out\VoxelTycoonMP.dll -Recipient "SalamandraYT" -Out release\for_salamandra\VoxelTycoonMP.dll
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll,
  [Parameter(Mandatory = $true)][string]$Recipient,
  [Parameter(Mandatory = $true)][string]$Out
)
$ErrorActionPreference = 'Stop'

$magic = [byte[]](0x56, 0x54, 0x4D, 0x50, 0x57, 0x4D, 0x30, 0x31) # "VTMPWM01"
$slotLen = 32

$label = [Text.Encoding]::UTF8.GetBytes($Recipient)
if ($label.Length -gt $slotLen) { throw "Recipient слишком длинный для слота ($slotLen байт в UTF8): '$Recipient'" }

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
if ($hits.Count -eq 0) { throw "Магия VTMPWM01 не найдена в $Dll — слот водяного знака отсутствует (не та сборка?)" }
if ($hits.Count -gt 1) { throw "Магия VTMPWM01 встречается $($hits.Count) раз — ожидался ровно один слот, патчить небезопасно" }

$offset = $hits[0] + $magic.Length
for ($k = 0; $k -lt $slotLen; $k++) {
  $bytes[$offset + $k] = if ($k -lt $label.Length) { $label[$k] } else { 0 }
}

New-Item -ItemType Directory -Path (Split-Path $Out -Parent) -Force | Out-Null
[IO.File]::WriteAllBytes($Out, $bytes)
Write-Host "Watermark '$Recipient' вписан: $Out"
