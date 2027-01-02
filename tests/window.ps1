# Проверка настоящего окна. Запускать через run.ps1 или отдельно: .\tests\window.ps1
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
function Switch-Effect($id) { (Get-Control $id).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() }
function Open-Block($id, $open = $true) {
    $pattern = (Get-Control $id).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($open) { $pattern.Expand() } else { $pattern.Collapse() }
}
function Set-Scale($value) { (Get-Control 'ScaleSlider').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).SetValue($value) }
function Get-Side($id) {  # само поле ввода внутри NumberBox
    (Get-Control $id).FindFirst('Subtree', (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)))
}
function Test-Size($w, $h) {
    $shown = 'WidthBox', 'HeightBox' | ForEach-Object { (Get-Side $_).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
    "$shown" -eq "$w $h"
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

function Get-Center {  # середина просмотра на экране
    $view = (Get-Control 'View').Current.BoundingRectangle
    [int](($view.Left + $view.Right) / 2); [int](($view.Top + $view.Bottom) / 2)
}
function Test-Scale($text) { (Get-Control 'ScaleText').Current.Name -eq $text }  # «4x» написано и под ползунком, поэтому по имени поля
function Get-Brightness($dx, $dy) {  # точка просмотра относительно середины; удаляемый объект - в самой середине
    $x, $y = Get-Center
    $r = New-Object UpscalerTest.Native+Rect
    [void][UpscalerTest.Native]::GetWindowRect($app.MainWindowHandle, [ref]$r)
    Save-Screenshot "$dir\view.png"
    $shot = [Drawing.Bitmap]::FromFile("$dir\view.png")
    try { $shot.GetPixel($x + $dx - $r.Left, $y + $dy - $r.Top).G } finally { $shot.Dispose() }  # у выделенного красным G меньше
}
function Invoke-Stroke($side = 20) {  # мазок пальцем посередине картинки: настоящий курсор мыши остаётся на месте
    $x, $y = Get-Center
    [UpscalerTest.Touch]::Stroke($app.MainWindowHandle, @(($x - $side), $y, ($x + $side), $y))
}
function Invoke-Outline($side) {  # обвести квадрат вокруг середины
    $x, $y = Get-Center
    [UpscalerTest.Touch]::Stroke($app.MainWindowHandle, @(($x - $side), ($y - $side), ($x + $side), ($y - $side), ($x + $side), ($y + $side), ($x - $side), ($y + $side)))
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
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Threading;
namespace UpscalerTest {
public static class Touch {
    [StructLayout(LayoutKind.Sequential)] struct Info {
        public int Type; public uint Id, Frame; public int Flags; public IntPtr Device, Target;
        public int X, Y, HimetricX, HimetricY, RawX, RawY, RawHimetricX, RawHimetricY;
        public uint Time, History; public int Data; public uint Keys; public ulong Counter; public int Change, Padding;
        public int TouchFlags, TouchMask, L, T, R, B, RL, RT, RR, RB; public uint Orientation, Pressure;
    }
    [DllImport("user32.dll", SetLastError = true)] static extern bool InitializeTouchInjection(uint count, uint mode);
    [DllImport("user32.dll", SetLastError = true)] static extern bool InjectTouchInput(uint count, ref Info info);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    // false, если активно другое окно: пробел достался бы ему
    public static bool Space(IntPtr window, bool down) {
        if (down) { SetForegroundWindow(window); Thread.Sleep(300); if (GetForegroundWindow() != window) return false; }
        keybd_event(0x20, 0x39, down ? 0u : 2u, UIntPtr.Zero);
        Thread.Sleep(100);
        return true;
    }
    static void Send(int x, int y, int flags) {
        var i = new Info { Type = 2, Flags = flags, X = x, Y = y, TouchMask = 7, L = x - 1, T = y - 1, R = x + 1, B = y + 1, Orientation = 90, Pressure = 32000 };
        if (!InjectTouchInput(1, ref i)) throw new System.ComponentModel.Win32Exception();
        Thread.Sleep(20);
    }
    public static void Stroke(IntPtr window, int[] p) {
        SetWindowPos(window, (IntPtr)(-1), 0, 0, 0, 0, 0x13);  // поверх всех, чтобы касание не досталось другому окну
        try {
            Thread.Sleep(300);
            if (!InitializeTouchInjection(1, 3)) throw new System.ComponentModel.Win32Exception();
            Send(p[0], p[1], 0x10006);
            for (int i = 2; i < p.Length; i += 2)
                for (int k = 1; k <= 10; k++) Send(p[i - 2] + (p[i] - p[i - 2]) * k / 10, p[i - 1] + (p[i + 1] - p[i - 1]) * k / 10, 0x20006);
            Send(p[p.Length - 2], p[p.Length - 1], 0x40000);
        }
        finally { SetWindowPos(window, (IntPtr)(-2), 0, 0, 0, 0, 0x13); }
    }
}}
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
im = Image.radial_gradient('L').resize((160, 120)).convert('RGB')
im.paste('white', (76, 56, 84, 64))  # этот объект потом удаляется
im.save(sys.argv[1] + '/photo.jpg', exif=exif)
open(sys.argv[1] + '/broken.jpg', 'wb').write(b'not a picture')
'@ "$dir\in"
    if ($LASTEXITCODE) { throw 'Не удалось подготовить картинки' }
    [IO.File]::WriteAllText("$dir\settings.json", '{"Size":"2x","Format":"jpg","Model":"4xRealWebPhoto_v4_dat2.safetensors","Width":1300,"Height":900}')

    $app = Start-Process "$dir\app\Upscaler.exe" -ArgumentList "`"$dir\in\photo.jpg`"", "`"$dir\in\broken.jpg`"" -PassThru
    Wait-For 'окно открылось' { $app.Refresh(); $app.MainWindowHandle -ne 0 }
    $window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    Wait-For 'нейросеть запустилась, картинка видна' { Test-Enabled 'PreviewButton' }
    if ($env:UPSCALER_SHOT) { Save-Screenshot ($env:UPSCALER_SHOT -replace '\.png$', '-start.png') }
    Assert 'без результата переключать вид нельзя' (-not (Test-Enabled 'ModeSide'))
    Assert 'повреждённый файл отмечен ошибкой' (Test-Text 'Ошибка')
    $card = Find ([Windows.Automation.AutomationElement]::ControlTypeProperty) ([Windows.Automation.ControlType]::ListItem)
    Assert 'карточка в очереди названа по файлу' ($card.Current.Name -like 'photo.jpg, *')
    Assert 'повреждённый файл в экспорт не идёт' (Test-Text 'к экспорту 1 · с ошибкой 1')

    Invoke-Button 'PreviewButton'
    Wait-For 'превью готово' { (Test-Enabled 'ModeSide') -and (Test-Enabled 'PreviewButton') }
    Assert 'превью не создаёт файлов' (@(Get-ChildItem "$dir\in").Count -eq 2)

    Invoke-Button 'CompareButton'
    Wait-For 'сравнение моделей началось' { Get-Control 'EndCompareButton' } 5
    Wait-For 'сравнение моделей закончено' { Test-Enabled 'PreviewButton' }
    Invoke-Button 'EndCompareButton'
    Wait-For 'обычный просмотр вернулся' { Get-Control 'ModeSlider' } 5

    Invoke-Button 'StartButton'
    Wait-For 'обработка закончена' { Test-Text 'Готово: photo.jpg. Пропущено нечитаемых файлов: 1' }
    Wait-For 'экспортировать больше нечего' { (Test-Text 'к экспорту 0 · с ошибкой 1') -and -not (Test-Enabled 'StartButton') } 5
    $picture = Get-Picture 'photo_2x.jpg'
    Assert 'файл 2x верного размера, камера сохранена' ($picture.Size -eq '320x240' -and $picture.Camera)

    Invoke-Button 'SettingsButton'
    Wait-For 'настройки открылись' { Get-Control 'ThemeBox' } 5
    Select-Item 'ThemeBox' 'Светлая'
    Invoke-Button 'CloseButton'
    Wait-For 'настройки закрылись' { -not (Get-Control 'ThemeBox') } 5
    Set-Scale 4
    Wait-For 'готовая картинка ждёт нового экспорта' { Test-Text 'Настройки изменены' } 5
    Invoke-Button 'ExportOptionsButton'
    Wait-For 'параметры экспорта открылись' { Get-Control 'NamingBox' } 5
    Select-Item 'NamingBox' 'С размером и моделью'
    Select-Item 'MetaBox' 'Убирать всё'
    Assert 'пример имени верный' (Test-Text 'Пример: фото_4x_Фото.jpg')
    if ($env:UPSCALER_SHOT) { Save-Screenshot ($env:UPSCALER_SHOT -replace '\.png$', '-export.png') }
    Invoke-Button 'StartButton'
    Wait-For 'повторная обработка закончена' { Test-Path "$dir\in\photo_4x_Фото.jpg" }
    Wait-For 'окно снова свободно' { Test-Enabled 'PreviewButton' }
    $picture = Get-Picture 'photo_4x_Фото.jpg'
    Assert 'файл 4x верного размера, данных о съёмке нет' ($picture.Size -eq '640x480' -and -not $picture.Camera)

    Assert 'поля показывают размер результата' (Test-Size 640 480)
    Set-Scale 1.5
    Wait-For 'ползунок меняет поля' { (Test-Size 240 180) -and (Test-Scale '1,5x') } 5
    foreach ($try in @('WidthBox', '333', 333, 250), @('HeightBox', '301', 401, 301), @('WidthBox', '9999', 640, 480), @('WidthBox', '5', 160, 120)) {
        $box = Get-Side $try[0]
        $box.SetFocus()
        $box.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($try[1])
        (Get-Control 'StrengthSlider').SetFocus()
        Wait-For "введено $($try[1]), получится $($try[2])×$($try[3])" { Test-Size $try[2] $try[3] } 5
    }
    Set-Scale 2.5
    Start-Sleep -Milliseconds 500
    if ($env:UPSCALER_SHOT) { Save-Screenshot ($env:UPSCALER_SHOT -replace '\.png$', '-factor.png') }
    Set-Scale 4
    Wait-For 'снова 4x' { (Test-Size 640 480) -and (Test-Scale '4x') } 5

    Open-Block 'EraseExpander'
    Wait-For 'блок удаления раскрыт' { Get-Control 'UndoButton' } 5
    Start-Sleep -Milliseconds 500
    Assert 'второй блок остался раскрытым, кисть сама не включилась' ((Get-Control 'StrengthSlider') -and -not (Get-Control 'BrushSlider') -and (Test-Enabled 'ModeSide'))
    if ($env:UPSCALER_SHOT) { Save-Screenshot ($env:UPSCALER_SHOT -replace '\.png$', '-both.png') }
    Select-Option 'BrushTool'
    Wait-For 'кисть включена' { Get-Control 'BrushSlider' } 5
    Assert 'отменять пока нечего' (-not (Test-Enabled 'UndoButton'))
    Invoke-Stroke
    Wait-For 'мазок виден и ничего не удаляет сам' { Test-Enabled 'ApplyEraseButton' } 5
    Open-Block 'UpscaleExpander' $false
    Start-Sleep -Milliseconds 700
    Assert 'сворачивание увеличения не трогает удаление' (-not (Get-Control 'StrengthSlider') -and (Test-Enabled 'ApplyEraseButton'))
    Open-Block 'EraseExpander' $false
    Start-Sleep -Milliseconds 700
    Assert 'можно свернуть оба блока' (-not (Get-Control 'StrengthSlider') -and -not (Get-Control 'UndoButton'))
    Open-Block 'EraseExpander'
    Wait-For 'мазок после сворачивания на месте' { Test-Enabled 'ApplyEraseButton' } 5
    Assert 'увеличение само не раскрылось' (-not (Get-Control 'StrengthSlider'))
    Open-Block 'UpscaleExpander'
    Select-Option 'ViewTool'
    Start-Sleep -Milliseconds 500
    Assert 'с мазками кисть не выключается' ((Get-Control 'BrushSlider') -and (Test-Enabled 'ApplyEraseButton'))
    Switch-Effect 'EraseSwitch'
    Start-Sleep -Milliseconds 300
    Assert 'с мазками удаление не выключается' (Test-Enabled 'ApplyEraseButton')
    Set-Scale 3  # иначе экспортировать нечего: картинка готова, а повреждённый файл в экспорт не идёт
    Wait-For 'с другим размером есть что экспортировать' { Test-Enabled 'StartButton' } 5
    Invoke-Button 'StartButton'
    Assert 'неудалённые мазки не теряются' (Test-Enabled 'ApplyEraseButton')
    Set-Scale 4
    Invoke-Button 'UndoButton'
    Wait-For 'мазок отменён' { -not (Test-Enabled 'ApplyEraseButton') -and -not (Test-Enabled 'UndoButton') } 5
    Invoke-Button 'RedoButton'
    Wait-For 'мазок возвращён' { Test-Enabled 'ApplyEraseButton' } 5
    Invoke-Button 'ApplyEraseButton'
    Wait-For 'объект удалён' { (Test-Enabled 'UndoButton') -and -not (Test-Enabled 'ApplyEraseButton') }
    Assert 'картинка ждёт новой обработки' (Test-Text 'Картинка изменена')
    Start-Sleep -Milliseconds 500
    Assert 'объекта в просмотре нет, остальное на месте' ((Get-Brightness 0 0) -lt 90 -and (Get-Brightness 0 -100) -gt 110)
    Invoke-Button 'UndoButton'
    Wait-For 'удаление отменено, результат снова верен' { (Test-Text 'Готово') -and -not (Test-Enabled 'UndoButton') } 5
    Start-Sleep -Milliseconds 500
    Assert 'объект в просмотре вернулся' ((Get-Brightness 0 0) -gt 200)
    Select-Option 'AreaTool'
    Wait-For 'настройки области видны' { Get-Control 'ToleranceSlider' } 5
    Invoke-Outline 50
    Wait-For 'область обведена' { Test-Enabled 'ApplyEraseButton' } 5
    Start-Sleep -Milliseconds 700
    $mark = Get-Brightness 0 0
    Assert 'белый объект в области выделен, фон рядом нет' ($mark -gt 100 -and $mark -lt 200 -and (Get-Brightness 0 -26) -lt 60)
    if ($env:UPSCALER_SHOT) { Save-Screenshot ($env:UPSCALER_SHOT -replace '\.png$', '-area.png') }
    Select-Option 'AreaOwn'
    Select-Option 'AreaBlack'
    Start-Sleep -Milliseconds 700
    Assert 'с другим цветом выделение другое' ((Get-Brightness 0 0) -gt 200)
    Select-Option 'AreaWhite'
    Start-Sleep -Milliseconds 700
    Invoke-Button 'ApplyEraseButton'
    Wait-For 'выделенное по цвету удалено' { (Test-Enabled 'UndoButton') -and -not (Test-Enabled 'ApplyEraseButton') -and (Get-Brightness 0 0) -lt 90 }
    Invoke-Button 'UndoButton'
    Start-Sleep -Milliseconds 700
    Select-Option 'BrushTool'
    Invoke-Button 'RedoButton'
    Start-Sleep -Milliseconds 500
    Assert 'удаление возвращено' ((Get-Brightness 0 0) -lt 90)
    if ([UpscalerTest.Touch]::Space($app.MainWindowHandle, $true)) {
        try { Invoke-Stroke 100 } finally { [void][UpscalerTest.Touch]::Space($app.MainWindowHandle, $false) }
        Start-Sleep -Milliseconds 300
        Assert 'с пробелом картинка двигается, а не закрашивается' (-not (Test-Enabled 'ApplyEraseButton') -and (Get-Brightness -110 0) -gt 200)
        Invoke-Stroke
        Wait-For 'без пробела кисть снова рисует' { Test-Enabled 'ApplyEraseButton' } 5
        if ($env:UPSCALER_SHOT) { Save-Screenshot ($env:UPSCALER_SHOT -replace '\.png$', '-paint.png') }
        Invoke-Button 'UndoButton'
    }
    else { Write-Host 'ПРОПУЩЕНО: пробел, окно не удалось сделать активным' -ForegroundColor Yellow }
    if ($env:UPSCALER_SHOT) { Save-Screenshot $env:UPSCALER_SHOT }
    Select-Option 'ViewTool'
    Wait-For 'кисть выключена, оба блока раскрыты' { -not (Get-Control 'BrushSlider') -and (Get-Control 'UndoButton') -and (Get-Control 'StrengthSlider') } 5
    Invoke-Button 'RemoveButton'
    Wait-For 'убранную картинку с правкой можно вернуть' { (Test-Text 'Вернуть в очередь') -and (Test-Text 'Очередь: 1') } 5
    (Find ([Windows.Automation.AutomationElement]::NameProperty) 'Вернуть в очередь').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For 'картинка вернулась вместе с правкой' { (Test-Text 'Очередь: 2') -and (Test-Enabled 'UndoButton') } 5
    Invoke-Button 'StartButton'
    Wait-For 'картинка без объекта обработана' { Test-Path "$dir\in\photo_4x_Фото_2.jpg" }
    Wait-For 'окно освободилось' { Test-Enabled 'PreviewButton' }
    $changed = & $python -I -c @'
import sys
from PIL import Image, ImageChops
a, b = (Image.open(p).convert('L') for p in sys.argv[1:])
d = ImageChops.difference(a, b)
print(int(d.crop((280, 200, 360, 280)).getextrema()[1] > 20 and d.crop((0, 0, 640, 60)).getextrema()[1] < 20))
'@ "$dir\in\photo_4x_Фото.jpg" "$dir\in\photo_4x_Фото_2.jpg"
    Assert 'в файле изменилась только закрашенная середина' ($changed -eq '1')

    Switch-Effect 'UpscaleSwitch'
    Wait-For 'увеличение выключено, его настройки скрыты' { -not (Get-Control 'StrengthSlider') } 5
    if ($env:UPSCALER_SHOT) { Save-Screenshot ($env:UPSCALER_SHOT -replace '\.png$', '-none.png') }
    Invoke-Button 'StartButton'
    Wait-For 'сохранено без увеличения' { Test-Path "$dir\in\photo_edit_*.jpg", "$dir\in\photo_edit.jpg" -PathType Leaf | Where-Object { $_ } }
    Assert 'размер прежний' ((Get-Picture 'photo_edit.jpg').Size -eq '160x120')
    Wait-For 'окно готово' { Test-Enabled 'UpscaleSwitch' } 10
    Switch-Effect 'EraseSwitch'
    Wait-For 'без удаления объектов картинку нужно экспортировать заново' { (Test-Text 'Картинка изменена') -and (Test-Text 'Удалений: 1, выключены') } 5
    Switch-Effect 'EraseSwitch'
    Wait-For 'удаление включено обратно и не потерялось' { (Test-Text 'Готово') -and (Test-Text 'Удалений: 1') } 5
    Switch-Effect 'UpscaleSwitch'
    Wait-For 'размер 4x запомнился' { Get-Control 'StrengthSlider' } 5

    [void]$app.CloseMainWindow()
    Assert 'окно закрылось' $app.WaitForExit(10000)
    $saved = Get-Content "$dir\settings.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert 'настройки сохранены' ($saved.Size -eq '4x' -and $saved.Upscale -and $saved.Theme -eq 'light' -and $saved.Meta -eq 'none' -and $saved.Naming -eq 'model')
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
    if ($passed) {  # после неудачи папка остаётся для разбора
        $limit = [Diagnostics.Stopwatch]::StartNew()
        while (Test-Path $dir) {  # Python завершается чуть позже окна и ещё держит папку
            try { Remove-Item $dir -Recurse -Force -ErrorAction Stop }
            catch { if ($limit.Elapsed.TotalSeconds -gt 15) { throw }; Start-Sleep -Milliseconds 300 }
        }
    }
}
