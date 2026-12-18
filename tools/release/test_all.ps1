<#
  Полный автоматический прогон всего, что можно проверить без игры:
    A. tools\verify_all.cmd (сборка, patchtest, protocoltest, гейт аудита);
    B. dry-run релиза (release.ps1 -SkipTests) во временную папку — не трогает release\ в репозитории;
    C. содержимое архива (папка multiplayer_poc, DLL, mod.json, localization);
    D. метка получателя, срок действия, anti-tamper на выпущенной DLL;
    E. негативные сценарии: испорченный байт, просроченный срок, слишком длинная метка, dev-сборка.

  Ручная проверка в игре вдвоём — docs/TEST_PLAN.md (этот скрипт её не заменяет).

  Пример:
    powershell -File tools\release\test_all.ps1
    powershell -File tools\release\test_all.ps1 -SkipVerifyAll     # быстрее: без полного verify_all
#>
param(
  [switch]$SkipVerifyAll,
  [string]$Recipient = 'TestRecipient'
)
$ErrorActionPreference = 'Stop'

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$rel = Join-Path $PSScriptRoot ''
$tmp = Join-Path $PSScriptRoot ('_work\test_all_' + (Get-Date -Format 'yyyyMMdd_HHmmss'))
New-Item -ItemType Directory -Path $tmp -Force | Out-Null
$results = New-Object System.Collections.Generic.List[object]

function Run-Script([string]$script, [string[]]$scriptArgs) {
  # stderr дочернего процесса не должен превращаться в исключение: код выхода — единственный критерий
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try {
    $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $rel $script) @scriptArgs 2>&1
    return [pscustomobject]@{ Code = $LASTEXITCODE; Text = ($out | Out-String) }
  } finally {
    $ErrorActionPreference = $prev
  }
}

function Check([string]$name, [scriptblock]$body) {
  try {
    $msg = & $body
    $results.Add([pscustomobject]@{ Check = $name; Result = 'PASS'; Note = $msg })
    Write-Host ("PASS  " + $name) -ForegroundColor Green
  } catch {
    $results.Add([pscustomobject]@{ Check = $name; Result = 'FAIL'; Note = $_.Exception.Message })
    Write-Host ("FAIL  " + $name + ": " + $_.Exception.Message) -ForegroundColor Red
  }
}

function Expect-Code0([string]$name, $r) {
  if ($r.Code -ne 0) { throw "код $($r.Code): $($r.Text.Trim())" }
  return ''
}

# Решение мода при пустых слотах anti-tamper и срока (обнуленных в памяти): отдельный процесс —
# две сборки с одним именем нельзя надёжно загрузить в один процесс
function Probe-EmptySlots([string]$dll) {
  $r = Run-Script 'probe_empty_slots.ps1' @('-Dll', $dll)
  if ($r.Code -ne 0) { throw "probe_empty_slots: $($r.Text.Trim())" }
  $accepts = if ($r.Text -match 'Accepts=True') { $true } elseif ($r.Text -match 'Accepts=False') { $false } else { throw "нет ответа Accepts: $($r.Text.Trim())" }
  $expired = if ($r.Text -match 'Expired=True') { $true } elseif ($r.Text -match 'Expired=False') { $false } else { throw "нет ответа Expired: $($r.Text.Trim())" }
  return [pscustomobject]@{ Accepts = $accepts; Expired = $expired }
}

function Flip-Byte([string]$src, [string]$dst) {
  $b = [IO.File]::ReadAllBytes($src)
  $b[[int]($b.Length / 3)] = $b[[int]($b.Length / 3)] -bxor 0xFF
  [IO.File]::WriteAllBytes($dst, $b)
}

# ---------- A. сборка и тесты ----------
if (-not $SkipVerifyAll) {
  Check 'A1 verify_all.cmd (сборка, patchtest, protocoltest, аудит)' {
    # stderr verify_all.cmd содержит старый шум (строки «не является командой») — решает только код выхода
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
      $null = & cmd /c "`"$repoRoot\tools\verify_all.cmd`"" 2>&1 | Out-String
      $code = $LASTEXITCODE
    } finally {
      $ErrorActionPreference = $prev
    }
    if ($code -ne 0) { throw "код $code" }
    'OK'
  }
}

# ---------- B. dry-run релиза ----------
$outDir = Join-Path $tmp 'release_out'
Check 'B1 release.ps1 -SkipTests (dry-run во временную папку)' {
  $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $rel 'release.ps1') `
    -Recipients $Recipient -SkipTests -OutDir $outDir 2>&1 | Out-String
  if ($LASTEXITCODE -ne 0) { throw "код $LASTEXITCODE`n$out" }
  'OK'
}

$zip = Get-ChildItem $outDir -Filter 'VoxelTycoonMP_mp_*.zip' -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $zip) {
  Write-Host 'Архив не создан — дальнейшие проверки пропущены' -ForegroundColor Red
} else {
  $unpack = Join-Path $tmp 'unpacked'
  Expand-Archive -Path $zip.FullName -DestinationPath $unpack -Force
  $pkg = Join-Path $unpack 'multiplayer_poc'
  $dll = Join-Path $pkg 'VoxelTycoonMP.dll'

  Check 'C1 архив: папка multiplayer_poc с DLL, mod.json, localization, preview.png' {
    foreach ($need in @('VoxelTycoonMP.dll', 'mod.json', 'localization', 'preview.png')) {
      if (-not (Test-Path (Join-Path $pkg $need))) { throw "нет $need" }
    }
    $langs = @(Get-ChildItem (Join-Path $pkg 'localization') -Filter 'mp-*.strings').Count
    if ($langs -lt 5) { throw "мало файлов локализации: $langs" }
    "локализаций: $langs"
  }

  Check 'D1 метка получателя в выпущенной DLL' {
    $r = Run-Script 'read_watermark.ps1' @('-Dll', $dll)
    if ($r.Text -notmatch [regex]::Escape($Recipient)) { throw "метка не найдена: $($r.Text.Trim())" }
    $r.Text.Trim()
  }

  Check 'D2 срок действия задан и действует' {
    $r = Run-Script 'read_expiry.ps1' @('-Dll', $dll)
    if ($r.Text -notmatch 'действует') { throw $r.Text.Trim() }
    $r.Text.Trim()
  }

  Check 'D3 anti-tamper: хэш совпадает с файлом' {
    Expect-Code0 'verify_antitamper' (Run-Script 'verify_antitamper.ps1' @('-Dll', $dll))
  }

  Check 'D4 verify_obfuscation на выпущенной DLL' {
    $dev = Join-Path $repoRoot 'src\bin\Release\VoxelTycoonMP.dll'
    $map = Join-Path $outDir 'Mapping.txt'
    Expect-Code0 'verify_obfuscation' (Run-Script 'verify_obfuscation.ps1' @('-Original', $dev, '-Obfuscated', $dll, '-Mapping', $map))
  }

  Check 'D5 выпущенная копия — релизная сборка: пустой слот anti-tamper не допускает клиентов, пустой срок считается истёкшим' {
    $relBuild = Join-Path $repoRoot 'src\dist\release_build\VoxelTycoonMP.dll'
    if (-not (Test-Path $relBuild)) { throw 'нет отдельной релизной сборки: release.ps1 не собрал DLL с символом VTMP_RELEASE' }
    $probe = Probe-EmptySlots $relBuild
    if ($probe.Accepts -or -not $probe.Expired) { throw "релизная сборка ведёт себя как рабочая: Accepts=$($probe.Accepts) Expired=$($probe.Expired)" }
    'обнулённые в памяти слоты: клиенты не допускаются, копия считается просроченной'
  }

  # ---------- E. негативные сценарии ----------
  $bad = Join-Path $tmp 'flipped.dll'
  Flip-Byte $dll $bad
  Check 'E1 испорченный байт -> anti-tamper ОБЯЗАН отказать (код 1)' {
    $r = Run-Script 'verify_antitamper.ps1' @('-Dll', $bad)
    if ($r.Code -eq 0) { throw 'проверка пропустила испорченный файл' }
    "код $($r.Code), как и ожидалось"
  }

  $expiredDll = Join-Path $tmp 'expired.dll'
  Check 'E2 просроченный срок -> read_expiry ОБЯЗАН сказать ИСТЁК' {
    $r = Run-Script 'stamp_expiry.ps1' @('-Dll', $dll, '-ExpiresOn', '2020-01-01', '-Out', $expiredDll)
    if ($r.Code -ne 0) { throw "stamp_expiry: $($r.Text.Trim())" }
    $r2 = Run-Script 'read_expiry.ps1' @('-Dll', $expiredDll)
    if ($r2.Text -notmatch 'ИСТЁК') { throw $r2.Text.Trim() }
    $r2.Text.Trim()
  }

  Check 'E3 метка длиннее 32 байт -> stamp_watermark ОБЯЗАН отказать' {
    $long = 'X' * 40
    $r = Run-Script 'stamp_watermark.ps1' @('-Dll', $dll, '-Recipient', $long, '-Out', (Join-Path $tmp 'long.dll'))
    if ($r.Code -eq 0) { throw 'метка 40 байт принята' }
    "код $($r.Code), как и ожидалось"
  }
}

Check 'E4 dev-сборка (src\bin\Release): anti-tamper не задан, проверка не блокирует' {
  $dev = Join-Path $repoRoot 'src\bin\Release\VoxelTycoonMP.dll'
  $r = Run-Script 'verify_antitamper.ps1' @('-Dll', $dev)
  if ($r.Code -ne 0) { throw "код $($r.Code)" }
  if ($r.Text -notmatch 'не задан') { throw $r.Text.Trim() }
  'dev без хэша — как и ожидалось'
}

Check 'E5 рабочая сборка (src\bin\Release): пустые слоты в памяти не блокируют — это не релиз' {
  $dev = Join-Path $repoRoot 'src\bin\Release\VoxelTycoonMP.dll'
  $probe = Probe-EmptySlots $dev
  if (-not $probe.Accepts -or $probe.Expired) { throw "рабочая сборка ведёт себя как релизная: Accepts=$($probe.Accepts) Expired=$($probe.Expired)" }
  'рабочая сборка — как и прежде'
}

# ---------- итог ----------
Write-Host ''
Write-Host '=== ИТОГ ===' -ForegroundColor Cyan
$results | Format-Table -AutoSize Check, Result, Note | Out-String -Width 220 | Write-Host
$failed = @($results | Where-Object { $_.Result -eq 'FAIL' }).Count
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
if ($failed -gt 0) {
  Write-Host "ПРОВАЛЕНО проверок: $failed" -ForegroundColor Red
  exit 1
}
Write-Host "Все проверки пройдены: $($results.Count)" -ForegroundColor Green
exit 0
