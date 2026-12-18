<#
  Anti-tamper (docs/RELEASE_PROTECTION_PLAN.md): вписывает SHA-256 всего файла (с этим же слотом
  обнулённым на момент подсчёта) в уже готовую DLL. VoxelTycoonMP.AntiTamper сверяет этот хэш при
  старте сети — если после стемпинга кто-то поменяет хоть байт (например, вырежет вайтлист/срок
  действия/водяной знак прямым патчем IL), хэш не совпадёт и мультиплеер откажется стартовать.

  ВАЖНО: это должен быть ПОСЛЕДНИЙ побайтовый патч в конвейере — запускать после stamp_watermark.ps1
  и stamp_expiry.ps1, а не до них (иначе их патчи сделают этот хэш невалидным).

  Использование:
    powershell -File stamp_antitamper.ps1 -Dll out\VoxelTycoonMP.dll -Out release\VoxelTycoonMP.dll
    powershell -File stamp_antitamper.ps1 -Dll out\VoxelTycoonMP.dll    # патчит на месте (без -Out)
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll,
  [string]$Out
)
$ErrorActionPreference = 'Stop'
if (-not $Out) { $Out = $Dll }

$magic = [byte[]](0x56, 0x54, 0x4D, 0x50, 0x54, 0x41, 0x4D, 0x31) # "VTMPTAM1"
$hashLen = 32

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
if ($hits.Count -eq 0) { throw "Магия VTMPTAM1 не найдена в $Dll — слот anti-tamper отсутствует (не та сборка?)" }
if ($hits.Count -gt 1) { throw "Магия VTMPTAM1 встречается $($hits.Count) раз — ожидался ровно один слот, патчить небезопасно" }

$offset = $hits[0] + $magic.Length
for ($k = 0; $k -lt $hashLen; $k++) { $bytes[$offset + $k] = 0 }

$sha = [System.Security.Cryptography.SHA256]::Create()
try { $hash = $sha.ComputeHash($bytes) } finally { $sha.Dispose() }
for ($k = 0; $k -lt $hashLen; $k++) { $bytes[$offset + $k] = $hash[$k] }

New-Item -ItemType Directory -Path (Split-Path $Out -Parent) -Force -ErrorAction SilentlyContinue | Out-Null
[IO.File]::WriteAllBytes($Out, $bytes)
Write-Host "Anti-tamper хэш вписан: $Out"
