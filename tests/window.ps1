# Проверка настоящего окна. Запускать через test.ps1 или отдельно: .\tests\window.ps1
# Сборка кладётся в отдельную папку со своими настройками, рабочая программа и её папка app не затрагиваются.
# Выключение компьютера и удаление моделей здесь намеренно не проверяются.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$dir = Join-Path $root 'src\Upscaler.App\bin\window-test'
$python = Join-Path $root 'venv\Scripts\python.exe'
$app = $null
$passed = $false
$clock = [Diagnostics.Stopwatch]::StartNew()

function Remove-Links {  # сначала ссылки, иначе вместе с папкой удалились бы настоящие модели и venv
    foreach ($name in 'venv', 'models') {
        $link = Get-Item (Join-Path $dir $name) -ErrorAction Ignore
        if ($link) {
            if ($link.LinkType -ne 'Junction') { throw "$($link.FullName) - не ссылка, не удаляю" }
            [IO.Directory]::Delete($link.FullName, $false)
        }
    }
}

function Find($property, $value, $from = $window) {
    $from.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition($property, $value)))
}
function Get-Control($id) { Find ([Windows.Automation.AutomationElement]::AutomationIdProperty) $id }
function Test-Text($text) { $null -ne (Find ([Windows.Automation.AutomationElement]::NameProperty) $text) }
function Test-Enabled($id) { $c = Get-Control $id; $c -and $c.Current.IsEnabled }

function Wait-For($what, [scriptblock]$condition, $seconds = 60) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while (-not (& $condition)) {
        if ($app.HasExited) { throw "Окно закрылось, не дождались: $what" }
        if ($limit.Elapsed.TotalSeconds -gt $seconds) { throw "Не дождались за $seconds с: $what" }
        Start-Sleep -Milliseconds 150
    }
    '{0,5:0.0} с  {1}' -f $clock.Elapsed.TotalSeconds, $what | Write-Host
}
function Assert($what, $condition) {
    if (-not $condition) { throw "Не так: $what" }
    '{0,5:0.0} с  {1}' -f $clock.Elapsed.TotalSeconds, $what | Write-Host
}

function Invoke-Button($id) {
    if (-not (Test-Enabled $id)) { throw "Кнопка $id недоступна" }
    (Get-Control $id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Select-Option($id) { (Get-Control $id).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Select-Item($id, $text) {
    $box = Get-Control $id
    $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 500
    $item = Find ([Windows.Automation.AutomationElement]::NameProperty) $text $box
    if (-not $item) { throw "В списке $id нет «$text»" }
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 300
}

function Get-Picture($name) {  # размер и есть ли данные о камере
    $image = [Drawing.Image]::FromFile((Join-Path $dir "in\$name"))
    try { [pscustomobject]@{ Size = "$($image.Width)x$($image.Height)"; Camera = $image.PropertyIdList -contains 271 } }
    finally { $image.Dispose() }
}

function Save-Screenshot($path) {
    $r = New-Object UpscalerTest.Native+Rect
    [void][UpscalerTest.Native]::GetWindowRect($app.MainWindowHandle, [ref]$r)
    $bitmap = New-Object Drawing.Bitmap(($r.Right - $r.Left), ($r.Bottom - $r.Top))
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $hdc = $graphics.GetHdc()
    [void][UpscalerTest.Native]::PrintWindow($app.MainWindowHandle, $hdc, 2)
    $graphics.ReleaseHdc($hdc)
    $bitmap.Save($path)
    $graphics.Dispose(); $bitmap.Dispose()
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -Namespace UpscalerTest -Name Native -MemberDefinition @'
public struct Rect { public int Left, Top, Right, Bottom; }
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr hdc, uint flags);
'@

Remove-Links
if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
New-Item -ItemType Directory "$dir\in", "$dir\upscaler" | Out-Null
try {
    dotnet publish (Join-Path $root 'src\Upscaler.App') -c Release -o "$dir\app" --nologo -v q
    if ($LASTEXITCODE) { throw 'Окно не собралось' }
    Copy-Item (Join-Path $root 'upscaler\*.py') "$dir\upscaler"
    foreach ($name in 'venv', 'models') { New-Item -ItemType Junction "$dir\$name" -Target (Join-Path $root $name) | Out-Null }
    & $python -I -c @'
import sys
from PIL import Image
exif = Image.Exif()
exif[271] = 'Camera'
Image.radial_gradient('L').resize((160, 120)).convert('RGB').save(sys.argv[1] + '/photo.jpg', exif=exif)
open(sys.argv[1] + '/broken.jpg', 'wb').write(b'not a picture')
'@ "$dir\in"
    if ($LASTEXITCODE) { throw 'Не удалось подготовить картинки' }
    [IO.File]::WriteAllText("$dir\settings.json", '{"Size":"2x","Format":"jpg","Model":"4xRealWebPhoto_v4_dat2.safetensors","Width":1300,"Height":900}')

    $app = Start-Process "$dir\app\Upscaler.exe" -ArgumentList "`"$dir\in\photo.jpg`"", "`"$dir\in\broken.jpg`"" -PassThru
    Wait-For 'окно открылось' { $app.Refresh(); $app.MainWindowHandle -ne 0 }
    $window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    Wait-For 'нейросеть запустилась, картинка видна' { Test-Enabled 'PreviewButton' }
    Assert 'без результата переключать вид нельзя' (-not (Test-Enabled 'ModeSide'))
    Assert 'повреждённый файл отмечен ошибкой' (Test-Text 'Ошибка')

    Invoke-Button 'PreviewButton'
    Wait-For 'превью готово' { (Test-Enabled 'ModeSide') -and (Test-Enabled 'PreviewButton') }
    Assert 'превью не создаёт файлов' (@(Get-ChildItem "$dir\in").Count -eq 2)

    Invoke-Button 'CompareButton'
    Wait-For 'сравнение моделей началось' { Get-Control 'EndCompareButton' } 5
    Wait-For 'сравнение моделей закончено' { Test-Enabled 'PreviewButton' }
    Invoke-Button 'EndCompareButton'
    Wait-For 'обычный просмотр вернулся' { Get-Control 'ModeSlider' } 5

    Invoke-Button 'StartButton'
    Wait-For 'обработка закончена' { Test-Text 'Готово: 1 из 2, с ошибкой: 1' }
    $picture = Get-Picture 'photo_2x.jpg'
    Assert 'файл 2x верного размера, камера сохранена' ($picture.Size -eq '320x240' -and $picture.Camera)

    Invoke-Button 'SettingsButton'
    Wait-For 'настройки открылись' { Get-Control 'NamingBox' } 5
    Select-Item 'NamingBox' 'С размером и моделью'
    Select-Item 'MetaBox' 'Убирать всё: место, камеру, дату, автора'
    Select-Item 'ThemeBox' 'Светлая'
    Invoke-Button 'CloseButton'
    Wait-For 'готовая картинка ждёт новой обработки' { Test-Text 'Настройки изменены' } 5

    Select-Option 'Scale4'
    Invoke-Button 'StartButton'
    Wait-For 'повторная обработка закончена' { Test-Path "$dir\in\photo_4x_Фото.jpg" }
    Wait-For 'окно снова свободно' { Test-Enabled 'PreviewButton' }
    $picture = Get-Picture 'photo_4x_Фото.jpg'
    Assert 'файл 4x верного размера, данных о съёмке нет' ($picture.Size -eq '640x480' -and -not $picture.Camera)

    [void]$app.CloseMainWindow()
    Assert 'окно закрылось' $app.WaitForExit(10000)
    $saved = Get-Content "$dir\settings.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert 'настройки сохранены' ($saved.Size -eq '4x' -and $saved.Theme -eq 'light' -and $saved.Meta -eq 'none' -and $saved.Naming -eq 'model')
    $log = if (Test-Path "$dir\upscaler.log") { Get-Content "$dir\upscaler.log" -Raw -Encoding UTF8 } else { '' }
    Assert 'в журнале нет сбоев окна' ($log -notmatch ' WINDOW ')
    $passed = $true
    Write-Host 'Окно работает.' -ForegroundColor Green
}
catch {
    if ($app -and -not $app.HasExited) {
        try { Save-Screenshot "$dir\failure.png"; Write-Host "Снимок окна: $dir\failure.png" } catch { }
    }
    throw
}
finally {
    if ($app -and -not $app.HasExited) {
        [void]$app.CloseMainWindow()
        if (-not $app.WaitForExit(5000)) { $app.Kill(); [void]$app.WaitForExit(5000) }
    }
    Remove-Links
    if ($passed) { Remove-Item $dir -Recurse -Force }  # после неудачи папка остаётся для разбора
}
