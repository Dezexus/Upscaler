# Собирает установщик dist\UpscalerSetup.exe: окно, код Python, модели, сам Python и uv.
# Библиотеки из requirements.txt в него не входят: их при установке скачивает uv.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$pythonVersion = '3.11.9'

$uv = (Get-Command uv.exe -ErrorAction SilentlyContinue).Source
if (-not $uv) { throw 'Нужен uv: winget install astral-sh.uv' }

$eraser = Join-Path $root 'models\lama.safetensors'
if (-not (Test-Path $eraser)) { throw "Нет модели для удаления объектов: $eraser" }

function Publish($project, $output) {
    dotnet publish (Join-Path $root "src\$project") -c Release -o $output --nologo -v q
    if ($LASTEXITCODE) { throw "$project не собрался" }
}

Publish 'Upscaler.App' (Join-Path $root 'app')
$build = Join-Path $root 'src\Upscaler.Setup\bin'
Publish 'Upscaler.Setup' (Join-Path $build 'publish')

# Python с nuget.org: обычная сборка python.org в архиве, работает из любой папки
$python = Join-Path $build "python-$pythonVersion"
if (-not (Test-Path (Join-Path $python 'tools\python.exe'))) {
    $zip = "$python.zip"
    curl.exe -sS -L --fail -o $zip "https://www.nuget.org/api/v2/package/python/$pythonVersion"
    if ($LASTEXITCODE) { throw 'Python не скачался с nuget.org' }
    Expand-Archive $zip $python -Force
    Remove-Item $zip
}

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$setup = Join-Path $dist 'UpscalerSetup.exe'
$arguments = '--pack', $root, $uv, (Join-Path $python 'tools'), $setup | ForEach-Object { "`"$_`"" }
$pack = Start-Process (Join-Path $build 'publish\UpscalerSetup.exe') -ArgumentList $arguments -Wait -PassThru
if ($pack.ExitCode) { throw "Установщик не собрался, подробности: $env:TEMP\UpscalerSetup.log" }

'{0}  {1:N0} МБ' -f $setup, ((Get-Item $setup).Length / 1MB)
