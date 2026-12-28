<#
  Общая проверка workshop.ps1 и release.ps1 (подключается точкой): DLL собрана с символом
  VTMP_RELEASE. Без него мод не сверяет хэш файла, поэтому такая сборка игрокам не выдаётся.
  Поиск побайтовый (Latin-1: байт = символ): строка лежит в куче строк как UTF-16 и может начинаться
  на нечётном смещении — декодирование всего файла как UTF-16 её размазывает.
#>
function Assert-ReleaseMarker([string]$Dll) {
  $latin = [Text.Encoding]::GetEncoding(28591)
  $raw = $latin.GetString([IO.File]::ReadAllBytes((Resolve-Path $Dll)))
  $needle = $latin.GetString([Text.Encoding]::Unicode.GetBytes('VTMP release build'))
  if (-not $raw.Contains($needle)) {
    throw 'В DLL нет метки релизной сборки: символ VTMP_RELEASE не попал в компиляцию — сборка не выдаётся'
  }
}
