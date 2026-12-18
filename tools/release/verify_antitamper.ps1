<#
  Сверяет anti-tamper хэш, вписанный stamp_antitamper.ps1, с реальным содержимым файла — то же самое,
  что проверит сам мод (VoxelTycoonMP.AntiTamper) при старте сети, только без запуска игры.

  Использование:
    powershell -File verify_antitamper.ps1 -Dll путь\к\VoxelTycoonMP.dll
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll
)
$ErrorActionPreference = 'Stop'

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
if ($hits.Count -eq 0) { throw "Магия VTMPTAM1 не найдена в $Dll — не наша сборка либо слот вырезан" }
if ($hits.Count -gt 1) { Write-Warning "Магия встречается $($hits.Count) раз — беру первое вхождение" }

$offset = $hits[0] + $magic.Length
$stored = $bytes[$offset..($offset + $hashLen - 1)]

$allZero = $true
foreach ($b in $stored) { if ($b -ne 0) { $allZero = $false; break } }
if ($allZero) {
  Write-Host "Anti-tamper не задан (рабочая сборка без stamp_antitamper.ps1)."
  exit 0
}

$working = $bytes.Clone()
for ($k = 0; $k -lt $hashLen; $k++) { $working[$offset + $k] = 0 }
$sha = [System.Security.Cryptography.SHA256]::Create()
try { $computed = $sha.ComputeHash($working) } finally { $sha.Dispose() }

$match = $true
for ($k = 0; $k -lt $hashLen; $k++) { if ($stored[$k] -ne $computed[$k]) { $match = $false; break } }

if ($match) {
  Write-Host "Anti-tamper: OK (файл не изменён после стемпинга)."
  exit 0
} else {
  Write-Host "Anti-tamper: MISMATCH — файл изменён после стемпинга хэша!"
  exit 1
}
