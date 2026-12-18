<#
  Шаг 5 плана docs/RELEASE_PROTECTION_PLAN.md: вписывает дату окончания действия прямо в байты уже
  обфусцированной DLL (без пересборки). Слот — VoxelTycoonMP.Net.ReleaseExpiry._blob: 8 байт магии
  "VTMPEXP1" + int32 big-endian дата как yyyyMMdd (последний разрешённый день — включительно) + 4 байта
  резерва. После этой даты (по UTC) мод отказывается начинать хостинг/вход (BeginHosting, JoinPeerViaSteam,
  JoinPeer, SendRejoinHello).

  Использование:
    powershell -File stamp_expiry.ps1 -Dll out\VoxelTycoonMP.dll -ExpiresOn 2026-12-31 -Out release\for_salamandra\VoxelTycoonMP.dll
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll,
  [Parameter(Mandatory = $true)][string]$ExpiresOn,
  [Parameter(Mandatory = $true)][string]$Out
)
$ErrorActionPreference = 'Stop'

$date = [DateTime]::ParseExact($ExpiresOn, 'yyyy-MM-dd', $null)
$packed = $date.Year * 10000 + $date.Month * 100 + $date.Day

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
if ($hits.Count -eq 0) { throw "Магия VTMPEXP1 не найдена в $Dll — слот срока действия отсутствует (не та сборка?)" }
if ($hits.Count -gt 1) { throw "Магия VTMPEXP1 встречается $($hits.Count) раз — ожидался ровно один слот, патчить небезопасно" }

$offset = $hits[0] + $magic.Length
$bytes[$offset + 0] = [byte](($packed -shr 24) -band 0xFF)
$bytes[$offset + 1] = [byte](($packed -shr 16) -band 0xFF)
$bytes[$offset + 2] = [byte](($packed -shr 8) -band 0xFF)
$bytes[$offset + 3] = [byte]($packed -band 0xFF)
$bytes[$offset + 4] = 0
$bytes[$offset + 5] = 0
$bytes[$offset + 6] = 0
$bytes[$offset + 7] = 0

New-Item -ItemType Directory -Path (Split-Path $Out -Parent) -Force | Out-Null
[IO.File]::WriteAllBytes($Out, $bytes)
Write-Host "Срок действия до $($date.ToString('yyyy-MM-dd')) (UTC, включительно) вписан: $Out"
