# Все проверки: тесты обработки, затем настоящее окно. Запускать: .\tests\run.ps1
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '..\venv\Scripts\python.exe') -W ignore -m pytest $PSScriptRoot -q -p no:cacheprovider
if ($LASTEXITCODE) { throw 'Тесты обработки не прошли' }
& (Join-Path $PSScriptRoot 'window.ps1')
