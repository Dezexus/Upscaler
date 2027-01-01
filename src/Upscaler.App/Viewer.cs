using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.UI;

namespace UpscalerApp;

public enum CompareMode { Slider, Side, Result, Models }

/// Окошко одной модели в сравнении. Busy - превью ещё считается.
public record ModelPane(string File, string Title, IReadOnlyList<Patch> Patches, bool Busy, bool Selected);

/// Просмотр «до/после»: масштаб, перемещение, ползунок. Координаты - в пикселях исходника.
public partial class Viewer : UserControl
{
    readonly CanvasControl canvas = new();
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
    static readonly Color Accent = Color.FromArgb(255, 76, 194, 255);
    CompareMode mode;
    float strength = 1;

    enum Drag { None, Pan, Split }
    Drag drag;
    Point last, pressed;

    public event Action? ViewChanged;
    /// В сравнении моделей щёлкнули по окошку: имя файла модели.
    public event Action<string>? PanePicked;

    public Viewer()
    {
        Content = canvas;
        ActualThemeChanged += (_, _) => ApplyTheme();
        ApplyTheme();
        canvas.Draw += (_, e) => Draw(e.DrawingSession);
        SizeChanged += (_, _) => Update();
        PointerWheelChanged += OnWheel;
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCaptureLost += (_, _) => drag = Drag.None;
        DoubleTapped += OnDoubleTapped;
        Unloaded += (_, _) => canvas.RemoveFromVisualTree();
    }

    /// Фон тот же, что PictureBackground в App.xaml.
    void ApplyTheme()
    {
        canvas.ClearColor = ActualTheme == ElementTheme.Light ? Color.FromArgb(255, 230, 230, 233) : Color.FromArgb(255, 22, 22, 24);
        canvas.Invalidate();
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
        (before, after, patches, image) = (bitmap, null, [], new Size(width, height));
        Fit();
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
        bool shown = ofAfter ? mode != CompareMode.Models : mode != CompareMode.Result || Shown is null;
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
    void Refresh() { canvas.Invalidate(); ViewChanged?.Invoke(); }

    // ---------- вид ----------

    bool SideBySide => mode == CompareMode.Side && HasAfter;
    /// Сетка: исходник и все модели.
    bool Comparing => mode == CompareMode.Models && panes.Any(p => p.Busy || p.Patches.Count > 0);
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
        ZoomTo(zoom * Math.Pow(1.2, p.Properties.MouseWheelDelta / 120.0), ToPane(p.Position));
        e.Handled = true;
    }

    void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!HasImage) return;
        last = pressed = e.GetCurrentPoint(this).Position;
        drag = NearSplit(last) ? Drag.Split : Drag.Pan;
        CapturePointer(e.Pointer);
    }

    void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;
        bool click = drag == Drag.Pan && Math.Abs(p.X - pressed.X) < 4 && Math.Abs(p.Y - pressed.Y) < 4;
        drag = Drag.None;
        ReleasePointerCapture(e.Pointer);
        if (click && PaneAt(p) is { } pane) PanePicked?.Invoke(pane.File);
    }

    void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;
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
        else if (drag == Drag.None)
            ProtectedCursor = InputSystemCursor.Create(NearSplit(p) ? InputSystemCursorShape.SizeWestEast
                : PaneAt(p) is not null ? InputSystemCursorShape.Hand : InputSystemCursorShape.Arrow);
        last = p;
    }

    void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var p = e.GetPosition(this);
        if (NearSplit(p)) return;
        if (fitted) ZoomTo(scale / Dpi, ToPane(p)); else Fit();
    }

    // ---------- рисование ----------

    void Draw(CanvasDrawingSession ds)
    {
        if (before is null) return;
        double w = ActualWidth, h = ActualHeight;
        if (mode == CompareMode.Models)
        {
            DrawModels(ds);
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

    void DrawModels(CanvasDrawingSession ds)
    {
        var first = PaneRect(0);
        DrawPane(ds, first, first, before!, []);
        if (!Comparing)
        {
            Label(ds, "Приблизьте важное место, например лицо, и нажмите «Сравнить модели»", 12, ActualWidth - 24);
            return;
        }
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
        using var layout = new CanvasTextLayout(ds, text, LabelFormat, (float)maxWidth - 16, 20);
        var (x, y) = ((float)at, (float)top);
        float w = (float)layout.LayoutBounds.Width + 16;
        if (alignRight) x -= w;
        ds.FillRoundedRectangle(x, y, w, 24, 5, 5, Color.FromArgb(170, 0, 0, 0));
        ds.DrawTextLayout(layout, x + 8, y + 3, Colors.White);
    }
}
