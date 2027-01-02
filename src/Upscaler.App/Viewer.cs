using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace UpscalerApp;

public enum CompareMode { Slider, Side, Result, Models, Erase }

/// Окошко одной модели в сравнении. Busy - превью ещё считается.
public record ModelPane(string File, string Title, IReadOnlyList<Patch> Patches, bool Busy, bool Selected);

/// Что выделено для удаления. Точки - в пикселях исходника.
public abstract class Mark(List<Vector2> points) { public List<Vector2> Points { get; } = points; }

public class Stroke(List<Vector2> points, double radius) : Mark(points) { public double Radius { get; } = radius; }

/// Что выделять в области. Color = null - всё подряд; Tolerance - в процентах, Grow - в пикселях исходника.
public record AreaRule(string? Color, int Tolerance, int Grow);

/// Обведённая область. Маску считает модуль обработки: Shown - для какого правила она на экране.
public class Area(List<Vector2> points, AreaRule rule) : Mark(points)
{
    public AreaRule Rule { get; set; } = rule;
    public AreaRule? Shown { get; set; }
    public CanvasBitmap? Mask { get; private set; }
    public Rect Region { get; private set; }
    public bool Dropped { get; private set; }

    public void SetMask(CanvasBitmap? mask, Rect region)
    {
        Mask?.Dispose();
        (Mask, Region) = (mask, region);
    }

    public void Drop() { SetMask(null, default); Dropped = true; }
}

/// Просмотр «до/после»: масштаб, перемещение, ползунок. Координаты - в пикселях исходника.
public partial class Viewer : UserControl
{
    readonly CanvasControl canvas = new();
    static readonly UISettings Ui = new();
    // Граница «до/после» для клавиатуры и экранного диктора. Её рисует canvas, мышью двигает сам просмотр,
    // а этот невидимый ползунок лежит поверх кружка: получает фокус и стрелки.
    readonly Slider handle = new()
    {
        Minimum = 0, Maximum = 100, SmallChange = 2, LargeChange = 10, Width = 40, Height = 40, CornerRadius = new CornerRadius(20),
        IsHitTestVisible = false, IsThumbToolTipEnabled = false, UseSystemFocusVisuals = true, Visibility = Visibility.Collapsed,
        Template = (ControlTemplate)XamlReader.Load(
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Slider'><Border Background='Transparent'/></ControlTemplate>"),
    };
    bool movingHandle;  // значение меняет сама программа
    static readonly CanvasTextFormat LabelFormat = new() { FontFamily = "Segoe UI Variable Text", FontSize = 12, WordWrapping = CanvasWordWrapping.NoWrap,
        TrimmingGranularity = CanvasTextTrimmingGranularity.Character, TrimmingSign = CanvasTrimmingSign.Ellipsis };

    Size image;             // размер исходника
    double scale = 4;       // во сколько раз больше результат; от него считается 100 %
    double zoom = 1;        // DIP на пиксель исходника
    Vector2 center;         // какая точка исходника в центре вида
    bool fitted = true;
    double split = 0.5;     // положение ползунка, доля ширины
    CanvasBitmap? before, after;
    // видимая часть без уменьшения, если сама картинка больше ImageLoader.ViewSide
    Patch? beforeDetail, afterDetail;
    IReadOnlyList<Patch> patches = [];
    IReadOnlyList<ModelPane> panes = [];
    Color Accent => Ui.GetColorValue(ActualTheme == ElementTheme.Light ? UIColorType.AccentDark1 : UIColorType.AccentLight2);
    CompareMode mode;
    float strength = 1;

    enum Drag { None, Pan, Split, Paint, Outline }
    Drag drag;
    Point last, pressed;

    // кисть: мазки копятся, пока закрашенное не удалят; отменённые можно вернуть
    readonly List<Mark> strokes = [];
    readonly Stack<Mark> undone = [];
    List<Vector2>? outline;  // область, которую сейчас обводят
    Point? hover;
    bool over, hand, showBrush;
    static readonly CanvasStrokeStyle RoundStroke = new() { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
    static readonly CanvasStrokeStyle Dashes = new() { DashStyle = CanvasDashStyle.Dash };
    static readonly Color BrushColor = Color.FromArgb(255, 255, 60, 60);

    public event Action? ViewChanged;
    public event Action? StrokesChanged;
    /// Обвели область.
    public event Action<List<Vector2>>? AreaDrawn;
    /// Щёлкнули по картинке инструментом «Область».
    public event Action<Vector2>? PointPicked;
    /// Alt и колесо: кисть крупнее (1) или мельче (-1).
    public event Action<int>? BrushStep;
    /// В сравнении моделей щёлкнули по окошку: имя файла модели.
    public event Action<string>? PanePicked;

    public Viewer()
    {
        var overlay = new Canvas();
        overlay.Children.Add(handle);
        Content = new Grid { Children = { canvas, overlay } };
        canvas.ClearColor = Colors.Transparent;  // фон - PictureBackground под просмотром: он знает и о контрастных темах
        ActualThemeChanged += (_, _) => canvas.Invalidate();
        AutomationProperties.SetName(handle, "Граница между «до» и «после»");
        handle.ValueChanged += (_, e) =>
        {
            if (movingHandle) return;
            split = e.NewValue / 100;
            Refresh();
        };
        handle.PreviewKeyDown += (_, e) =>
        {
            double? value = e.Key switch
            {
                VirtualKey.Left => handle.Value - handle.SmallChange, VirtualKey.Right => handle.Value + handle.SmallChange,
                VirtualKey.Home => 0, VirtualKey.End => 100, _ => null,
            };
            if (value is null) return;
            handle.Value = Math.Clamp(value.Value, 0, 100);
            e.Handled = true;
        };
        KeyDown += OnKey;
        canvas.Draw += (_, e) => Draw(e.DrawingSession);
        SizeChanged += (_, _) => Update();
        PointerWheelChanged += OnWheel;
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCaptureLost += (_, _) =>
        {
            if (drag == Drag.Paint && strokes.Count > 0) strokes.RemoveAt(strokes.Count - 1);  // мазок прервали
            outline = null;
            drag = Drag.None;
            ShowCursor(last);
            StrokesChanged?.Invoke();
        };
        PointerEntered += (_, _) => { over = true; showBrush = false; };
        PointerExited += (_, _) => { over = false; hover = null; if (mode == CompareMode.Erase) canvas.Invalidate(); };
        IsTabStop = true;  // чтобы пробел и Enter не нажимали кнопку, на которой остался фокус
        UseSystemFocusVisuals = true;
        DoubleTapped += OnDoubleTapped;
        Unloaded += (_, _) => canvas.RemoveFromVisualTree();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ViewerPeer(this);

    /// Без этого просмотра нет в дереве специальных возможностей. Имя и пояснение задаёт окно.
    sealed partial class ViewerPeer(Viewer owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(Viewer);
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
    }

    public CanvasDevice Device => canvas.Device ?? CanvasDevice.GetSharedDevice();
    public bool HasImage => before is not null;
    /// Превью есть, только если готовый результат сделан с другими настройками: тогда он скрыт, чтобы их не смешивать.
    CanvasBitmap? Shown => patches.Count > 0 ? null : after;
    bool HasAfter => after is not null || patches.Count > 0;
    string afterLabel = "", beforeLabel = "";

    /// Подписи: что показано как результат и что написать, пока показан один исходник.
    public void SetLabels(string result, string source)
    {
        if ((afterLabel, beforeLabel) == (result, source)) return;
        (afterLabel, beforeLabel) = (result, source);
        canvas.Invalidate();
    }

    public CompareMode Mode
    {
        get => mode;
        set { mode = value; Update(); }
    }

    /// Масштаб в процентах: 100 % - пиксель результата на пиксель экрана.
    public double Percent => zoom * Dpi / scale * 100;
    double Dpi => XamlRoot?.RasterizationScale ?? 1;

    /// Показывает другую картинку. Старые картинки освобождает.
    public void SetImage(CanvasBitmap? bitmap, int width, int height)
    {
        before?.Dispose();
        after?.Dispose();
        SetDetail(false, null);
        SetDetail(true, null);
        DropMarks();
        (before, after, patches, image) = (bitmap, null, [], new Size(width, height));
        Fit();
    }

    /// Та же картинка после правки: вид остаётся на месте.
    public void SetBefore(CanvasBitmap bitmap)
    {
        before?.Dispose();
        SetDetail(false, null);
        before = bitmap;
        Refresh();
    }

    public void AddEdit(Edit edit)
    {
        if (before is not null) SetBefore(WithEdits(before, new Rect(0, 0, 1, 1), [edit]));
    }

    /// Копия картинки с удалёнными объектами. part - какая это часть исходника, в долях.
    public CanvasBitmap WithEdits(CanvasBitmap bitmap, Rect part, IReadOnlyList<Edit> edits)
    {
        var px = bitmap.SizeInPixels;
        var result = new CanvasRenderTarget(bitmap, px.Width, px.Height, 96);
        double kx = px.Width / (part.Width * image.Width), ky = px.Height / (part.Height * image.Height);
        using var ds = result.CreateDrawingSession();
        ds.Clear(Colors.Transparent);
        ds.DrawImage(bitmap);
        ds.Antialiasing = CanvasAntialiasing.Aliased;
        foreach (var e in edits)
        {
            var size = e.Bitmap.SizeInPixels;
            var r = e.Region;
            var place = new Rect((r.X - part.X * image.Width) * kx, (r.Y - part.Y * image.Height) * ky, r.Width * kx, r.Height * ky);
            // сначала стереть старое: на прозрачной картинке сквозь правку был бы виден сам объект.
            // Рисовать картинку с Copy нельзя: Win2D очистил бы и всё вокруг неё
            ds.Blend = CanvasBlend.Copy;
            ds.FillRectangle(place, Colors.Transparent);
            ds.Blend = CanvasBlend.SourceOver;
            ds.DrawImage(e.Bitmap, place, new Rect(0, 0, size.Width, size.Height), 1, CanvasImageInterpolation.HighQualityCubic);
        }
        return result;
    }

    /// Диаметр кисти на экране: чем крупнее картинка, тем точнее мазок.
    public double BrushSize
    {
        get => brushSize;
        set { brushSize = value; showBrush = !over; canvas.Invalidate(); }  // меняют ползунком: размер виден посередине
    }
    double brushSize = 40;
    public bool CanPaint { get; set; }
    public IReadOnlyList<Mark> Strokes => strokes;

    bool areaTool;
    /// Инструмент: обводить область, а не рисовать кистью.
    public bool AreaTool { get => areaTool; set { areaTool = value; canvas.Invalidate(); } }

    public void AddArea(Area area)
    {
        DropUndone();
        strokes.Add(area);
        ChangeStrokes();
    }

    /// Маска области изменилась.
    public void RefreshMarks() => canvas.Invalidate();

    void DropUndone()
    {
        foreach (var a in undone.OfType<Area>()) a.Drop();
        undone.Clear();
    }

    void DropMarks()
    {
        foreach (var a in strokes.OfType<Area>()) a.Drop();
        strokes.Clear();
        DropUndone();
    }
    public bool CanRedoStroke => undone.Count > 0;
    public bool IsPointerOver => over;

    public void ClearStrokes()
    {
        DropMarks();
        ChangeStrokes();
    }

    public void UndoStroke()
    {
        if (strokes.Count == 0) return;
        undone.Push(strokes[^1]);
        strokes.RemoveAt(strokes.Count - 1);
        ChangeStrokes();
    }

    public void RedoStroke()
    {
        if (!undone.TryPop(out var s)) return;
        strokes.Add(s);
        ChangeStrokes();
    }

    void ChangeStrokes() { canvas.Invalidate(); StrokesChanged?.Invoke(); }

    /// Зажат пробел: мышь двигает картинку, что бы ни было под ней. Начатый мазок при этом не прерывается.
    public bool Hand
    {
        get => hand;
        set
        {
            if (hand == value) return;
            hand = value;
            ShowCursor(last);
            canvas.Invalidate();
        }
    }

    public void SetAfter(CanvasBitmap? bitmap)
    {
        after?.Dispose();
        SetDetail(true, null);
        after = bitmap;
        Update();
    }

    /// Картинка показана уменьшенной копией, и в этом масштабе ей не хватает пикселей.
    bool Lacks(CanvasBitmap bitmap)
    {
        var px = bitmap.SizeInPixels;
        return Math.Max(px.Width, px.Height) >= ImageLoader.ViewSide - 1 && zoom * Dpi * image.Width > px.Width * 1.001;
    }

    /// Какую часть картинки (в долях) нужно догрузить без уменьшения; null, если всё и так чётко.
    public Rect? NeedsDetail(bool ofAfter)
    {
        bool shown = ofAfter ? mode is not (CompareMode.Models or CompareMode.Erase) : mode != CompareMode.Result || Shown is null;
        if (!shown || (ofAfter ? Shown : before) is not { } bitmap || !Lacks(bitmap)) return null;
        double w = PaneWidth / zoom / 2, h = PaneHeight / zoom / 2;
        double x0 = Math.Max(0, center.X - w), x1 = Math.Min(image.Width, center.X + w);
        double y0 = Math.Max(0, center.Y - h), y1 = Math.Min(image.Height, center.Y + h);
        if (x1 <= x0 || y1 <= y0) return null;
        const double e = 0.01;
        if ((ofAfter ? afterDetail : beforeDetail)?.Region is { } r
            && r.Left <= x0 + e && r.Right >= x1 - e && r.Top <= y0 + e && r.Bottom >= y1 - e) return null;
        return new Rect(x0 / image.Width, y0 / image.Height, (x1 - x0) / image.Width, (y1 - y0) / image.Height);
    }

    /// part - в долях картинки, как в NeedsDetail.
    public void SetDetail(bool ofAfter, CanvasBitmap? bitmap, Rect part = default)
    {
        ref var detail = ref ofAfter ? ref afterDetail : ref beforeDetail;
        detail?.Bitmap.Dispose();
        detail = bitmap is null ? null : new Patch("", "",
            new Rect(part.X * image.Width, part.Y * image.Height, part.Width * image.Width, part.Height * image.Height), bitmap);
        canvas.Invalidate();
    }

    public void SetPatches(IReadOnlyList<Patch> list) { patches = list; Update(); }

    /// Сила обработки 0..1. Превью посчитаны в полную силу, сквозь них просвечивает исходник - как и в готовом файле.
    public void SetStrength(double value) { strength = (float)value; canvas.Invalidate(); }

    public void SetPanes(IReadOnlyList<ModelPane> list) { panes = list; Update(); }

    public void SetScale(double value) { scale = value; Refresh(); }

    void Update() { if (fitted) Fit(); else Refresh(); }
    void Refresh() { SyncHandle(); canvas.Invalidate(); ViewChanged?.Invoke(); }

    void SyncHandle()
    {
        bool shown = HasImage && mode == CompareMode.Slider && HasAfter;
        handle.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown) return;
        Canvas.SetLeft(handle, split * ActualWidth - handle.Width / 2);
        Canvas.SetTop(handle, (ActualHeight - handle.Height) / 2);
        movingHandle = true;
        handle.Value = Math.Round(split * 100);  // целые проценты: так значение читает экранный диктор
        movingHandle = false;
    }

    // ---------- вид ----------

    bool SideBySide => mode == CompareMode.Side && HasAfter;
    /// Сетка: исходник и все модели.
    bool Comparing => mode == CompareMode.Models && panes.Any(p => p.Busy || p.Patches.Count > 0);
    public bool HasPanes => Comparing;
    int Columns => SideBySide ? 2 : Comparing ? GridColumns : 1;
    int GridColumns => panes.Count < 3 ? panes.Count + 1 : (int)Math.Ceiling(Math.Sqrt(panes.Count + 1));
    int GridRows => (panes.Count + GridColumns) / GridColumns;
    int Rows => Comparing ? GridRows : 1;
    const double Gap = 2;
    double PaneWidth => Math.Max(1, (ActualWidth - Gap * (Columns - 1)) / Columns);
    double PaneHeight => Math.Max(1, (ActualHeight - Gap * (Rows - 1)) / Rows);
    Rect PaneRect(int index) => new(index % Columns * (PaneWidth + Gap), index / Columns * (PaneHeight + Gap), PaneWidth, PaneHeight);
    double FitZoom => image.Width == 0 || ActualHeight < 20 ? 1
        : Math.Min(Math.Max(1, PaneWidth - 24) / image.Width, Math.Max(1, PaneHeight - 24) / image.Height);

    public void Fit()
    {
        fitted = true;
        zoom = FitZoom;
        center = new Vector2((float)image.Width / 2, (float)image.Height / 2);
        Refresh();
    }

    public void ShowActualSize() => ZoomTo(scale / Dpi, new Point(PaneWidth / 2, PaneHeight / 2));

    /// Масштаб кнопками и клавишами: середина вида остаётся на месте.
    public void ZoomBy(double factor) => ZoomTo(zoom * factor, new Point(PaneWidth / 2, PaneHeight / 2));

    /// Показывает кусок исходника во всю величину окошка.
    public void ShowRegion(Rect r)
    {
        zoom = Math.Min(PaneWidth / r.Width, PaneHeight / r.Height);
        center = new Vector2((float)(r.X + r.Width / 2), (float)(r.Y + r.Height / 2));
        fitted = false;
        Refresh();
    }

    /// Меняет масштаб, оставляя точку под курсором на месте.
    void ZoomTo(double value, Point at)
    {
        if (!HasImage) return;
        double min = Math.Min(FitZoom, 1) / 2, max = Math.Max(32, FitZoom);
        value = Math.Clamp(value, min, max);
        double dx = at.X - PaneWidth / 2, dy = at.Y - PaneHeight / 2;
        center += new Vector2((float)(dx / zoom - dx / value), (float)(dy / zoom - dy / value));
        zoom = value;
        fitted = false;
        ClampCenter();
        Refresh();
    }

    void ClampCenter() => center = Vector2.Clamp(center, Vector2.Zero, new((float)image.Width, (float)image.Height));

    /// Вся видимая часть исходника.
    public Rect VisibleRegion()
    {
        double w = Math.Min(image.Width, Math.Ceiling(PaneWidth / zoom));
        double h = Math.Min(image.Height, Math.Ceiling(PaneHeight / zoom));
        double x = Math.Clamp(Math.Round(center.X - w / 2), 0, image.Width - w);
        double y = Math.Clamp(Math.Round(center.Y - h / 2), 0, image.Height - h);
        return new Rect(x, y, w, h);
    }

    /// Кусок для сравнения моделей: заполнит окошко в масштабе 100 % или крупнее.
    public Rect CompareRegion(int side)
    {
        double paneW = ActualWidth / GridColumns, paneH = ActualHeight / GridRows, z = Math.Max(zoom, scale / Dpi);
        z = Math.Max(z, Math.Max(paneW, paneH) / side);
        double w = Math.Clamp(Math.Ceiling(paneW / z), 1, image.Width), h = Math.Clamp(Math.Ceiling(paneH / z), 1, image.Height);
        double x = Math.Clamp(Math.Round(center.X - w / 2), 0, image.Width - w);
        double y = Math.Clamp(Math.Round(center.Y - h / 2), 0, image.Height - h);
        return new Rect(x, y, w, h);
    }

    // ---------- мышь ----------

    bool NearSplit(Point p) => mode == CompareMode.Slider && HasAfter && Math.Abs(p.X - split * ActualWidth) < 14;

    /// Точка любого окошка соответствует такой же точке первого.
    Point ToPane(Point p) => new(p.X % (PaneWidth + Gap), p.Y % (PaneHeight + Gap));

    ModelPane? PaneAt(Point p)
    {
        if (!Comparing) return null;
        int index = (int)(p.Y / (PaneHeight + Gap)) * Columns + (int)(p.X / (PaneWidth + Gap)) - 1;
        return index >= 0 && index < panes.Count ? panes[index] : null;
    }

    void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        // Ctrl и колесо - тоже масштаб, как во всех программах; размер кисти - на Alt
        if (mode == CompareMode.Erase && e.KeyModifiers.HasFlag(VirtualKeyModifiers.Menu))
        {
            BrushStep?.Invoke(Math.Sign(p.Properties.MouseWheelDelta));
            e.Handled = true;
            return;
        }
        ZoomTo(zoom * Math.Pow(1.2, p.Properties.MouseWheelDelta / 120.0), ToPane(p.Position));
        e.Handled = true;
    }

    /// Стрелки двигают картинку, когда фокус в просмотре.
    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        var move = e.Key switch
        {
            VirtualKey.Left => new Vector2(-1, 0), VirtualKey.Right => new Vector2(1, 0),
            VirtualKey.Up => new Vector2(0, -1), VirtualKey.Down => new Vector2(0, 1), _ => Vector2.Zero,
        };
        if (!HasImage || move == Vector2.Zero) return;
        center += move * (float)(48 / zoom);
        fitted = false;
        ClampCenter();
        Refresh();
        e.Handled = true;
    }

    void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!HasImage) return;
        var point = e.GetCurrentPoint(this);
        last = pressed = point.Position;
        Focus(FocusState.Pointer);
        drag = !hand && NearSplit(last) ? Drag.Split : Drag.Pan;
        if (mode == CompareMode.Erase && !hand && point.Properties.IsLeftButtonPressed)
        {
            if (!CanPaint) { drag = Drag.None; return; }
            if (areaTool)
            {
                drag = Drag.Outline;
                outline = [ToImage(last)];
            }
            else
            {
                drag = Drag.Paint;
                DropUndone();
                strokes.Add(new Stroke([ToImage(last)], BrushSize / 2 / zoom));
            }
            canvas.Invalidate();
        }
        CapturePointer(e.Pointer);
        ShowCursor(last);
    }

    void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;
        bool click = drag == Drag.Pan && !hand && Math.Abs(p.X - pressed.X) < 4 && Math.Abs(p.Y - pressed.Y) < 4;
        bool painted = drag == Drag.Paint;
        var drawn = drag == Drag.Outline ? outline : null;
        outline = null;
        drag = Drag.None;
        ReleasePointerCapture(e.Pointer);
        ShowCursor(p);
        if (painted) StrokesChanged?.Invoke();
        if (drawn is null) return;
        canvas.Invalidate();
        bool still = Math.Abs(p.X - pressed.X) < 4 && Math.Abs(p.Y - pressed.Y) < 4;
        if (drawn.Count > 2 && Spread(drawn) * zoom > 6) AreaDrawn?.Invoke(drawn);
        else if (still) PointPicked?.Invoke(drawn[0]);
        if (click && PaneAt(p) is { } pane) PanePicked?.Invoke(pane.File);
    }

    /// Меньшая сторона области: случайный штрих областью не считается.
    static double Spread(List<Vector2> p) => Math.Min(p.Max(v => v.X) - p.Min(v => v.X), p.Max(v => v.Y) - p.Min(v => v.Y));

    Vector2 ToImage(Point p) => center + new Vector2((float)((p.X - PaneWidth / 2) / zoom), (float)((p.Y - PaneHeight / 2) / zoom));

    void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;
        if (mode == CompareMode.Erase)
        {
            hover = p;
            if (drag == Drag.Paint && p != last) strokes[^1].Points.Add(ToImage(p));
            if (drag == Drag.Outline && p != last) outline!.Add(ToImage(p));
            canvas.Invalidate();
        }
        if (drag == Drag.Split)
        {
            split = Math.Clamp(p.X / ActualWidth, 0, 1);
            Refresh();
        }
        else if (drag == Drag.Pan && p != last)
        {
            center -= new Vector2((float)((p.X - last.X) / zoom), (float)((p.Y - last.Y) / zoom));
            fitted = false;
            ClampCenter();
            Refresh();
        }
        else if (drag == Drag.None) ShowCursor(p);
        last = p;
    }

    void ShowCursor(Point p) => ProtectedCursor = InputSystemCursor.Create(
        drag == Drag.Pan && (hand || mode == CompareMode.Erase) ? InputSystemCursorShape.SizeAll
        : hand && drag == Drag.None ? InputSystemCursorShape.Hand
        : NearSplit(p) ? InputSystemCursorShape.SizeWestEast
        : mode == CompareMode.Erase ? InputSystemCursorShape.Cross
        : PaneAt(p) is not null ? InputSystemCursorShape.Hand : InputSystemCursorShape.Arrow);

    void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var p = e.GetPosition(this);
        if (hand || NearSplit(p) || mode == CompareMode.Erase) return;
        if (fitted) ZoomTo(scale / Dpi, ToPane(p)); else Fit();
    }

    // ---------- рисование ----------

    void Draw(CanvasDrawingSession ds)
    {
        if (before is null) return;
        LabelFormat.FontSize = 12 * (float)Ui.TextScaleFactor;  // подписи растут вместе с текстом Windows
        double w = ActualWidth, h = ActualHeight;
        if (mode == CompareMode.Models)
        {
            DrawModels(ds);
            return;
        }
        if (mode == CompareMode.Erase)
        {
            DrawErase(ds);
            return;
        }
        if (!HasAfter)
        {
            DrawPane(ds, new Rect(0, 0, w, h), new Rect(0, 0, w, h), false);
            if (beforeLabel != "") Label(ds, beforeLabel, 12, w - 24);
            return;
        }
        switch (mode)
        {
            case CompareMode.Result:
                DrawPane(ds, new Rect(0, 0, w, h), new Rect(0, 0, w, h), true);
                Label(ds, afterLabel, 12, w - 24);
                break;
            case CompareMode.Side:
                var left = new Rect(0, 0, PaneWidth, h);
                var right = new Rect(PaneWidth + 2, 0, PaneWidth, h);
                DrawPane(ds, left, left, false);
                DrawPane(ds, right, right, true);
                Label(ds, "До", 12, PaneWidth - 24);
                Label(ds, afterLabel, right.X + 12, PaneWidth - 24);
                break;
            default:
                var x = split * w;
                DrawPane(ds, new Rect(0, 0, w, h), new Rect(0, 0, x, h), false);
                DrawPane(ds, new Rect(0, 0, w, h), new Rect(x, 0, w - x, h), true);
                var fx = (float)x;
                var shade = Color.FromArgb(90, 0, 0, 0);  // чтобы белый ползунок был виден и на светлом
                ds.DrawLine(fx, 0, fx, (float)h, shade, 4);
                ds.FillCircle(fx, (float)h / 2, 16, shade);
                ds.DrawLine(fx, 0, fx, (float)h, Colors.White, 2);
                ds.FillCircle(fx, (float)h / 2, 15, Colors.White);
                foreach (var side in new[] { -1, 1 })
                {
                    ds.DrawLine(fx + side * 4, (float)h / 2 - 5, fx + side * 9, (float)h / 2, Colors.Black, 2);
                    ds.DrawLine(fx + side * 9, (float)h / 2, fx + side * 4, (float)h / 2 + 5, Colors.Black, 2);
                }
                if (x > 70) Label(ds, "До", 12, x - 24);
                if (w - x > 90) Label(ds, afterLabel, w - 12, w - x - 24, alignRight: true);
                break;
        }
    }

    void DrawErase(CanvasDrawingSession ds)
    {
        var all = new Rect(0, 0, ActualWidth, ActualHeight);
        DrawPane(ds, all, all, false);
        Vector2 ToScreen(Vector2 p) => (p - center) * (float)zoom + new Vector2((float)PaneWidth / 2, (float)PaneHeight / 2);
        using (ds.CreateLayer(0.55f))  // прозрачность общая, иначе пересечения мазков были бы темнее
            foreach (var mark in strokes)
            {
                if (mark is Area { Mask: { } mask } area)
                {
                    var (a, b) = (ToScreen(new((float)area.Region.Left, (float)area.Region.Top)), ToScreen(new((float)area.Region.Right, (float)area.Region.Bottom)));
                    DrawBitmap(ds, mask, new Rect(a.X, a.Y, b.X - a.X, b.Y - a.Y), all);
                }
                if (mark is not Stroke s) continue;
                float radius = (float)(s.Radius * zoom);
                if (s.Points.Count == 1) { ds.FillCircle(ToScreen(s.Points[0]), radius, BrushColor); continue; }
                using var path = new CanvasPathBuilder(ds);
                path.BeginFigure(ToScreen(s.Points[0]));
                foreach (var p in s.Points.Skip(1)) path.AddLine(ToScreen(p));
                path.EndFigure(CanvasFigureLoop.Open);
                using var line = CanvasGeometry.CreatePath(path);
                ds.DrawGeometry(line, BrushColor, radius * 2, RoundStroke);
            }
        foreach (var points in strokes.OfType<Area>().Select(a => a.Points).Append(outline))
        {
            if (points is not { Count: > 1 }) continue;
            using var path = new CanvasPathBuilder(ds);
            path.BeginFigure(ToScreen(points[0]));
            foreach (var p in points.Skip(1)) path.AddLine(ToScreen(p));
            path.EndFigure(CanvasFigureLoop.Closed);
            using var line = CanvasGeometry.CreatePath(path);
            ds.DrawGeometry(line, Color.FromArgb(200, 0, 0, 0), 2);
            ds.DrawGeometry(line, Colors.White, 2, Dashes);  // видно и на светлом, и на тёмном
        }
        if (areaTool) return;
        var circle = showBrush ? new Point(ActualWidth / 2, ActualHeight / 2) : hover;
        if (circle is { } h && CanPaint && (!hand || drag == Drag.Paint) && drag != Drag.Pan)
        {
            ds.DrawCircle((float)h.X, (float)h.Y, (float)BrushSize / 2, Color.FromArgb(160, 0, 0, 0), 3);
            ds.DrawCircle((float)h.X, (float)h.Y, (float)BrushSize / 2, Colors.White, 1);
        }
    }

    void DrawModels(CanvasDrawingSession ds)
    {
        var first = PaneRect(0);
        DrawPane(ds, first, first, before!, []);
        if (!Comparing) return;
        Label(ds, "Исходник", 12, PaneWidth - 24);
        for (int i = 0; i < panes.Count; i++)
        {
            var (p, r) = (panes[i], PaneRect(i + 1));
            DrawPane(ds, r, r, before!, p.Patches);
            if (p.Selected) ds.DrawRectangle(new Rect(r.X + 1.5, r.Y + 1.5, r.Width - 3, r.Height - 3), Accent, 3);
            var state = p.Busy ? " — считаю…" : p.Patches.Count == 0 ? " — нет превью" : p.Selected ? " — выбрана" : "";
            Label(ds, p.Title + state, r.X + 12, r.Width - 24, r.Y + 12);
        }
    }

    void DrawPane(CanvasDrawingSession ds, Rect pane, Rect clip, bool showAfter) =>
        DrawPane(ds, pane, clip, showAfter && Shown is { } result ? result : before!, showAfter ? patches : []);

    /// pane задаёт, где центр картинки; clip - какую часть экрана закрасить.
    void DrawPane(CanvasDrawingSession ds, Rect pane, Rect clip, CanvasBitmap bitmap, IReadOnlyList<Patch> patches)
    {
        if (clip.Width < 1 || clip.Height < 1) return;
        double left = pane.X + pane.Width / 2 - center.X * zoom, top = pane.Y + pane.Height / 2 - center.Y * zoom;
        // по целым пикселям экрана, иначе при 100 % картинка размывается сдвигом на долю пикселя
        (left, top) = (Math.Round(left * Dpi) / Dpi, Math.Round(top * Dpi) / Dpi);
        using var layer = ds.CreateLayer(1, clip);
        var frame = new Rect(left, top, image.Width * zoom, image.Height * zoom);
        Checkerboard(ds, frame, clip);
        Rect Place(Rect r) => new(left + r.X * zoom, top + r.Y * zoom, r.Width * zoom, r.Height * zoom);
        if ((bitmap == after ? afterDetail : beforeDetail) is { } detail && Lacks(bitmap))
        {
            // части прозрачной картинки накладываются не поверх уменьшенной копии, а вместо неё
            var r = Place(detail.Region);
            using (ds.CreateLayer(1, Outside(ds, frame, r))) DrawBitmap(ds, bitmap, frame, clip);
            DrawBitmap(ds, detail.Bitmap, r, clip);
        }
        else DrawBitmap(ds, bitmap, frame, clip);
        foreach (var p in patches)
        {
            var r = Place(p.Region);
            DrawBitmap(ds, p.Bitmap, r, clip, strength);
            ds.DrawRectangle(r, Color.FromArgb(150, 255, 255, 255), 1);
        }
    }

    static CanvasGeometry Outside(CanvasDrawingSession ds, Rect frame, Rect hole)
    {
        using var a = CanvasGeometry.CreateRectangle(ds, frame);
        using var b = CanvasGeometry.CreateRectangle(ds, hole);
        return a.CombineWith(b, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
    }

    /// Рисует только видимую часть: быстрее на больших картинках.
    static void DrawBitmap(CanvasDrawingSession ds, CanvasBitmap bitmap, Rect dest, Rect clip, float opacity = 1)
    {
        var px = bitmap.SizeInPixels;
        double kx = dest.Width / px.Width, ky = dest.Height / px.Height;
        double x0 = Math.Max(0, Math.Floor((clip.Left - dest.X) / kx) - 4), y0 = Math.Max(0, Math.Floor((clip.Top - dest.Y) / ky) - 4);
        double x1 = Math.Min(px.Width, Math.Ceiling((clip.Right - dest.X) / kx) + 4), y1 = Math.Min(px.Height, Math.Ceiling((clip.Bottom - dest.Y) / ky) + 4);
        if (x1 <= x0 || y1 <= y0) return;
        ds.DrawImage(bitmap, new Rect(dest.X + x0 * kx, dest.Y + y0 * ky, (x1 - x0) * kx, (y1 - y0) * ky),
            new Rect(x0, y0, x1 - x0, y1 - y0), opacity, CanvasImageInterpolation.HighQualityCubic);
    }

    /// Клетка под прозрачными местами.
    static void Checkerboard(CanvasDrawingSession ds, Rect frame, Rect clip)
    {
        frame.Intersect(clip);
        if (frame.IsEmpty) return;
        ds.FillRectangle(frame, Color.FromArgb(255, 58, 58, 60));
        using var tile = new CanvasRenderTarget(ds, 24, 24, 96);
        using (var t = tile.CreateDrawingSession())
        {
            t.Clear(Color.FromArgb(255, 58, 58, 60));
            t.FillRectangle(0, 0, 12, 12, Color.FromArgb(255, 72, 72, 74));
            t.FillRectangle(12, 12, 12, 12, Color.FromArgb(255, 72, 72, 74));
        }
        using var brush = new Microsoft.Graphics.Canvas.Brushes.CanvasImageBrush(ds, tile)
        {
            ExtendX = CanvasEdgeBehavior.Wrap,
            ExtendY = CanvasEdgeBehavior.Wrap,
        };
        ds.FillRectangle(frame, brush);
    }

    static void Label(CanvasDrawingSession ds, string text, double at, double maxWidth, double top = 12, bool alignRight = false)
    {
        if (maxWidth < 40) return;
        float k = LabelFormat.FontSize / 12;
        using var layout = new CanvasTextLayout(ds, text, LabelFormat, (float)maxWidth - 16, 20 * k);
        var (x, y) = ((float)at, (float)top);
        float w = (float)layout.LayoutBounds.Width + 16;
        if (alignRight) x -= w;
        ds.FillRoundedRectangle(x, y, w, 24 * k, 4, 4, Color.FromArgb(170, 0, 0, 0));
        ds.DrawTextLayout(layout, x + 8, y + 3 * k, Colors.White);
    }
}
