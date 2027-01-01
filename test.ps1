# Все проверки: тесты обработки, затем настоящее окно. Подробности - в tests\window.ps1
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'venv\Scripts\python.exe') -W ignore -m pytest (Join-Path $PSScriptRoot 'tests') -q -p no:cacheprovider
if ($LASTEXITCODE) { throw 'Тесты обработки не прошли' }
& (Join-Path $PSScriptRoot 'tests\window.ps1')
