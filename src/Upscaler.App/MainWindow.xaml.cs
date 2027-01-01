using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.System;

namespace UpscalerApp;

public sealed partial class MainWindow : Window
{
    const double BigMegapixels = 100;
    const int MinWidth = 1060;
    const int CompareSide = 448;  // сравнение считают все модели, поэтому кусок небольшой

    readonly Settings settings = Settings.Load();
    readonly Backend backend;
    readonly Shell shell;
    readonly ObservableCollection<QueueItem> items = [];
    readonly SemaphoreSlim thumbnailSlots = new(2);

    string device = "";          // cuda, cpu или пусто, пока считать нечем
    bool initialized;            // до этого момента события переключателей - не от пользователя
    bool running, previewing, addingModel;
    bool comparing;              // в просмотре сетка моделей вместо обычного вида
    bool backendReady, stopping;
    List<ModelInfo> models = [];
    string? model;               // файл выбранной модели
    List<QueueItem> batch = [];  // что обрабатывается сейчас
    RunOptions? batchOptions;
    (string Key, QueueItem Item, string Model, string Size, Rect Region, string File)? preview;
    string previewStatus = "";   // строка состояния превью, к ней дописываются проценты
    readonly Queue<string> previewQueue = [];  // модели, которым ещё предстоит это же превью
    int previewTotal;
    int nextId, viewVersion;
    readonly Stopwatch batchTime = new();  // идёт с первого фрагмента: загрузка модели в прогноз не входит
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer detailTimer;
    bool loadingDetail, dialogOpen, closeConfirmed;
    string? pasted;              // вставленная картинка: её выбрать, когда появится в очереди
    readonly Dictionary<string, TaskCompletionSource> decodes = [];  // картинки, которые для просмотра читает Python

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleArea);
        ApplyTheme();
        var icon = Path.Combine(AppContext.BaseDirectory, "app.ico");
        AppWindow.SetIcon(icon);
        TitleIcon.Source = new BitmapImage(new Uri(icon));
        RestoreWindow();

        Queue.ItemsSource = items;
        ApplySettings();
        shell = new Shell(WinRT.Interop.WindowNative.GetWindowHandle(this));
        detailTimer = DispatcherQueue.CreateTimer();
        (detailTimer.Interval, detailTimer.IsRepeating) = (TimeSpan.FromMilliseconds(150), false);
        detailTimer.Tick += async (_, _) => await LoadDetails();
        View.ViewChanged += () => { UpdateZoom(); detailTimer.Start(); };  // Start начинает отсчёт заново
        View.PanePicked += file => { if (AddModelButton.IsEnabled) { SelectModel(file); settings.Save(); } };
        var delete = new KeyboardAccelerator { Key = VirtualKey.Delete };
        delete.Invoked += (_, e) => { if (RemoveButton.IsEnabled) OnRemove(this, new()); e.Handled = true; };
        Queue.KeyboardAccelerators.Add(delete);
        var paste = new KeyboardAccelerator { Key = VirtualKey.V, Modifiers = VirtualKeyModifiers.Control };
        paste.Invoked += async (_, e) =>
        {
            if (FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox) return;  // вставка в поле с числом
            e.Handled = true;
            await Paste();
        };
        Root.KeyboardAccelerators.Add(paste);
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;  // иначе подсказка «Ctrl+V» всплывает над всем окном

        backend = new Backend(DispatcherQueue);
        backend.Received += OnMessage;
        backend.Died += OnBackendDied;
        AppWindow.Closing += OnClosing;
        Closed += (_, _) => { SaveWindow(); settings.Save(); backend.Close(); };
        Root.Loaded += (_, _) =>
        {
            backend.Start();
            AddPaths(Environment.GetCommandLineArgs().Skip(1));
            _ = SingleInstance.Listen(paths => DispatcherQueue.TryEnqueue(() => { shell.BringToFront(); AddPaths(paths); }));
        };
        StatusText.Text = "Запускаю нейросеть…";
        UpdateUi();
    }

    // ---------- окно и настройки ----------

    void ApplyTheme()
    {
        (Root.RequestedTheme, AppWindow.TitleBar.PreferredTheme) = settings.Theme switch
        {
            "light" => (ElementTheme.Light, TitleBarTheme.Light),
            "system" => (ElementTheme.Default, TitleBarTheme.UseDefaultAppMode),
            _ => (ElementTheme.Dark, TitleBarTheme.Dark),
        };
    }

    void RestoreWindow()
    {
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = settings.Width > 0 ? settings.Width : area.Width * 3 / 4;
        int h = settings.Height > 0 ? settings.Height : area.Height * 4 / 5;
        (w, h) = (Math.Clamp(w, MinWidth, area.Width), Math.Clamp(h, 640, area.Height));
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        presenter.PreferredMinimumWidth = MinWidth;
        presenter.PreferredMinimumHeight = 640;
        if (settings.Maximized) presenter.Maximize();
    }

    void SaveWindow()
    {
        var state = ((OverlappedPresenter)AppWindow.Presenter).State;
        settings.Maximized = state == OverlappedPresenterState.Maximized;
        if (state == OverlappedPresenterState.Restored)
            (settings.Width, settings.Height) = (AppWindow.Size.Width, AppWindow.Size.Height);
    }

    async void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (!running || closeConfirmed) return;
        e.Cancel = true;
        shell.BringToFront();  // окно могли закрывать с панели задач свёрнутым
        int left = batch.Count(i => i.State is ItemState.Waiting or ItemState.Working);
        if (!await Ask("Обработка ещё идёт", $"Осталось картинок: {left}. Готовые файлы сохранены, текущая картинка пропадёт.",
                "Прервать и закрыть", "Продолжить обработку")) return;
        closeConfirmed = true;
        Close();
    }

    void ApplySettings()
    {
        (settings.Size switch { "1x" => Scale1, "2x" => Scale2, "4x" => Scale4, _ => ScaleExact }).IsChecked = true;
        CustomBox.Value = settings.CustomSide;
        StrengthSlider.Value = settings.Strength;
        ShowStrength();
        (settings.Format switch { "jpg" => FormatJpg, "webp" => FormatWebp, _ => FormatPng }).IsChecked = true;
        (settings.ToFolder && settings.Folder is not null ? SaveFolder : SaveBeside).IsChecked = true;
        (settings.Compare switch { "Side" => ModeSide, "Result" => ModeResult, _ => ModeSlider }).IsChecked = true;
        initialized = true;
        ReadOptions();
    }

    /// Переносит положение переключателей в настройки.
    void ReadOptions()
    {
        settings.Size = Scale1.IsChecked == true ? "1x" : Scale2.IsChecked == true ? "2x" : Scale4.IsChecked == true ? "4x"
            : settings.Exact == CustomKey ? $"{settings.CustomSide}px" : settings.Exact;
        settings.Format = FormatJpg.IsChecked == true ? "jpg" : FormatWebp.IsChecked == true ? "webp" : "png";
        settings.ToFolder = SaveFolder.IsChecked == true;
        foreach (var item in items) item.SetSize(settings.Size);
        SelectModel(settings.Model);
    }

    const string CustomKey = "custom";

    void ShowPresets(JsonElement list)
    {
        if (ExactBox.Items.Count > 0) return;
        OutputSize.Presets = list.EnumerateArray().Select(p => new SizePreset(p.GetProperty("key").GetString()!, p.GetProperty("title").GetString()!,
            p.GetProperty("long").GetInt32(), p.GetProperty("short") is { ValueKind: JsonValueKind.Number } s ? s.GetInt32() : null)).ToList();
        foreach (var p in OutputSize.Presets.Append(new(CustomKey, "Своё число пикселей", 0, null)))
        {
            var item = new ComboBoxItem { Content = p.Title, Tag = p.Key };
            ExactBox.Items.Add(item);
            if (p.Key == settings.Exact) ExactBox.SelectedItem = item;
        }
        ExactBox.SelectedItem ??= ExactBox.Items[0];
    }

    void OnExactChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ExactBox.SelectedItem is not ComboBoxItem { Tag: string key }) return;
        settings.Exact = key;
        ReadOptions();
        settings.Save();
    }

    /// На диск не пишет: во время перетаскивания событий много, а настройки сохранятся при закрытии.
    void OnStrengthChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!initialized) return;
        settings.Strength = (int)Math.Round(e.NewValue);
        ShowStrength();
        ShowPatches();
        UpdateUi();
    }

    void ShowStrength()
    {
        StrengthText.Text = $"{settings.Strength} %";
        View.SetStrength(settings.Strength / 100.0);
    }

    void OnDoneChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || DoneBox.SelectedIndex < 0) return;
        (settings.OpenWhenDone, settings.ShutDownWhenDone) = (DoneBox.SelectedIndex == 1, DoneBox.SelectedIndex == 2);
    }

    void OnCustomSideChanged(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (!initialized) return;
        if (double.IsNaN(e.NewValue)) { sender.Value = settings.CustomSide; return; }  // поле очистили
        settings.CustomSide = (int)Math.Round(e.NewValue);
        ReadOptions();
        settings.Save();
    }

    // ---------- модели ----------

    int NeedsScale => OutputSize.NeedsScale(settings.Size);

    static string Hint(ModelInfo m, bool fits) => fits ? m.Hint : $"Только для {m.Scale}x";

    void ShowModels(JsonElement list, string? added)
    {
        models = list.EnumerateArray().Select(m => new ModelInfo(m.GetProperty("file").GetString()!, m.GetProperty("title").GetString()!,
            m.GetProperty("hint").GetString()!, m.GetProperty("scale").GetInt32(), m.GetProperty("own").GetBoolean())).ToList();
        ModelPanel.Children.Clear();
        foreach (var m in models)
        {
            var title = new TextBlock { Text = m.Title, TextTrimming = TextTrimming.CharacterEllipsis };
            var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["Caption"] };
            var card = new RadioButton
            {
                Tag = m, GroupName = "Model", Style = (Style)Application.Current.Resources["ModelCard"],
                Content = new StackPanel { Spacing = 1, Children = { title, hint } },
            };
            AutomationProperties.SetName(card, m.Title);
            ToolTipService.SetToolTip(card, m.File);
            card.Checked += OnModelChecked;
            ModelPanel.Children.Add(card);
        }
        NoModels.Visibility = models.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (added is not null && models.Find(m => m.File == added) is { } own && own.Scale < NeedsScale)
        {
            settings.Model = added;
            Scale2.IsChecked = true;  // модель 2x не умеет 4x; переключение само её выберет
            return;
        }
        SelectModel(added ?? settings.Model);
        if (added is not null) settings.Save();
    }

    /// Выбирает модель, а если она не подходит к размеру - первую подходящую.
    void SelectModel(string? file)
    {
        var fitting = models.Where(m => m.Scale >= NeedsScale).ToList();
        model = (fitting.Find(m => m.File == file) ?? fitting.FirstOrDefault())?.File;
        settings.Model = model ?? settings.Model;  // список моделей мог ещё не прийти
        foreach (var card in ModelPanel.Children.OfType<RadioButton>())
        {
            var m = (ModelInfo)card.Tag;
            var hint = (TextBlock)((StackPanel)card.Content).Children[1];
            hint.Text = Hint(m, m.Scale >= NeedsScale);
            hint.Visibility = hint.Text == "" ? Visibility.Collapsed : Visibility.Visible;  // у встроенных моделей описания нет
            card.IsChecked = m.File == model;
        }
        ShowPatches();
        UpdateUi();
    }

    void OnModelChecked(object sender, RoutedEventArgs e)
    {
        var file = ((ModelInfo)((RadioButton)sender).Tag).File;
        if (file == model) return;  // отметила сама программа
        SelectModel(file);
        settings.Save();
    }

    async void OnAddModel(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(".safetensors");
        picker.FileTypeFilter.Add(".pth");
        if (await picker.PickSingleFileAsync() is not { } file) return;
        AppMessage.IsOpen = false;
        addingModel = true;
        StatusText.Text = "Проверяю модель…";
        backend.Send(new { cmd = "add_model", path = file.Path });
        UpdateUi();
    }

    async void OnSettings(object sender, RoutedEventArgs e)
    {
        if (dialogOpen) return;
        dialogOpen = true;
        try
        {
            var dialog = new SettingsDialog(settings, models.Where(m => m.Own), model is null ? "" : ModelTitle(model))
                { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            dialog.ModelDeleted += () => backend.Send(new { cmd = "models" });
            dialog.ThemeChanged += () => { ApplyTheme(); dialog.RequestedTheme = Root.ActualTheme; };
            await dialog.ShowAsync();
        }
        finally { dialogOpen = false; }
        settings.Save();
        UpdateUi();  // от настроек зависит, что нужно обработать заново
    }

    string ModelTitle(string file) => models.Find(m => m.File == file)?.Title ?? file;

    async void OnOptionChecked(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        if (ReferenceEquals(sender, SaveFolder) && settings.Folder is null && !await PickFolder())
        {
            SaveBeside.IsChecked = true;
            return;
        }
        ReadOptions();
        settings.Save();
    }

    void OnModeChecked(object sender, RoutedEventArgs e)
    {
        settings.Compare = (string)((RadioButton)sender).Tag;
        if (!comparing) View.Mode = Enum.Parse<CompareMode>(settings.Compare);
        if (initialized) settings.Save();
    }

    void SetComparing(bool value)
    {
        if (comparing == value) return;
        comparing = value;
        View.Mode = value ? CompareMode.Models : Enum.Parse<CompareMode>(settings.Compare);
        ModeHost.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        EndCompareButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        ShowPatches();
    }

    void OnEndCompare(object sender, RoutedEventArgs e)
    {
        if (previewing && !stopping) OnStop(sender, e);  // остальные модели уже не нужны
        SetComparing(false);
    }

    async void OnPickFolder(object sender, RoutedEventArgs e)
    {
        if (!await PickFolder()) return;
        settings.Save();
        UpdateUi();
    }

    async Task<bool> PickFolder()
    {
        var folder = await new FolderPicker(AppWindow.Id).PickSingleFolderAsync();
        if (folder is null) return false;
        settings.Folder = folder.Path;
        return true;
    }

    RunOptions CurrentOptions => new(model ?? "", settings.Size, settings.Format, settings.ToFolder ? settings.Folder : null,
        settings.Format == "png" ? null : settings.Quality, settings.Meta, settings.Strength);

    // ---------- очередь ----------

    /// Готовые с теми же настройками повторно не обрабатываются.
    List<QueueItem> Pending => items.Where(i => i.State != ItemState.Done || i.ResultOptions != CurrentOptions).ToList();

    void AddPaths(IEnumerable<string> paths)
    {
        var list = paths.Select(Path.GetFullPath).ToList();
        if (list.Count > 0) backend.Send(new { cmd = "probe", paths = list });
    }

    async void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp", ".heic", ".heif", ".avif", ".bmp", ".tif", ".tiff" }) picker.FileTypeFilter.Add(ext);
        AddPaths((await picker.PickMultipleFilesAsync()).Select(f => f.Path));
    }

    async void OnAddFolder(object sender, RoutedEventArgs e)
    {
        if (await new FolderPicker(AppWindow.Id).PickSingleFolderAsync() is { } folder) AddPaths([folder.Path]);
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Добавить в очередь";
    }

    async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try { AddPaths((await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p != "")); }
        finally { deferral.Complete(); }
    }

    /// Ctrl+V: скопированные файлы или сама картинка. У картинки нет файла, поэтому он создаётся в «Изображениях».
    async Task Paste()
    {
        try
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.StorageItems))
            {
                AddPaths((await data.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p != ""));
                return;
            }
            if (!data.Contains("PNG") && !data.Contains(StandardDataFormats.Bitmap))
            {
                ShowMessage(InfoBarSeverity.Informational, "В буфере обмена нет картинки.");
                return;
            }
            var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Upscaler")).FullName;
            var path = Path.Combine(folder, $"Вставка {DateTime.Now:yyyy-MM-dd HH-mm-ss-fff}.png");
            await ImageLoader.SavePasted(data, path);
            pasted = path;
            AddPaths([path]);
            ShowMessage(InfoBarSeverity.Informational, $"Картинка из буфера сохранена: {path}");
        }
        catch (Exception e)
        {
            App.Log(e);
            ShowMessage(InfoBarSeverity.Error, "Не удалось вставить картинку из буфера обмена.");
        }
    }

    void AddProbed(JsonElement list)
    {
        var known = items.Select(i => i.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (var p in list.EnumerateArray())
        {
            var path = p.GetProperty("path").GetString()!;
            if (!known.Add(path)) continue;
            var item = new QueueItem(nextId++, path, p.GetProperty("sub").GetString()!, p.GetProperty("width").GetInt32(), p.GetProperty("height").GetInt32());
            item.SetSize(settings.Size);
            if (p.GetProperty("error").GetString() is { } error) item.SetState(ItemState.Error, error);
            else _ = LoadThumbnail(item);
            items.Add(item);
            added++;
            if (path == pasted)
            {
                pasted = null;
                Queue.SelectedItem = item;
                Queue.ScrollIntoView(item);
            }
        }
        if (list.GetArrayLength() == 0) ShowMessage(InfoBarSeverity.Informational, "В этой папке нет подходящих картинок.");
        if (Queue.SelectedItem is null && added > 0) Queue.SelectedIndex = 0;
        UpdateUi();
    }

    async Task LoadThumbnail(QueueItem item)
    {
        await thumbnailSlots.WaitAsync();
        try
        {
            using var bitmap = await LoadPicture(item.FilePath, 128);
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            item.SetThumbnail(source);
        }
        catch (Exception e) { App.Log(e); }  // без миниатюры можно обойтись
        finally { thumbnailSlots.Release(); }
    }

    void OnRemove(object sender, RoutedEventArgs e)
    {
        if (Queue.SelectedItem is not QueueItem item) return;
        int index = Queue.SelectedIndex;
        items.Remove(item);
        Queue.SelectedIndex = Math.Min(index, items.Count - 1);
        Forget(item);
        UpdateUi();
    }

    void OnClear(object sender, RoutedEventArgs e)
    {
        var old = items.ToList();
        items.Clear();
        old.ForEach(Forget);
        UpdateUi();
    }

    void OnShowInFolder(object sender, RoutedEventArgs e)
    {
        if (Selected?.ResultPath is { } path) ShowInFolder(path);
    }

    void ShowInFolder(string path)
    {
        if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
        else ShowMessage(InfoBarSeverity.Warning, $"Файл не найден, его переместили или удалили: {path}");
    }

    /// Открывает результат, а если его ещё нет - исходник.
    void OnQueueDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not QueueItem item) return;
        try { Process.Start(new ProcessStartInfo(item.ResultPath ?? item.FilePath) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            App.Log(ex);
            ShowMessage(InfoBarSeverity.Warning, "Не удалось открыть файл: его переместили, удалили или для него нет программы.");
        }
    }

    static void Forget(QueueItem item)
    {
        foreach (var p in item.Patches) p.Bitmap.Dispose();
        item.Patches.Clear();
    }

    // ---------- просмотр ----------

    QueueItem? Selected => Queue.SelectedItem as QueueItem;

    async void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int version = ++viewVersion;
        var item = Selected;
        NoView.Visibility = Visibility.Collapsed;
        View.SetImage(null, 0, 0);
        if (item is null) SetComparing(false);
        UpdateUi();
        if (item is null || item.Width == 0) return;
        try
        {
            var bitmap = await LoadBitmap(item.FilePath);
            if (version != viewVersion) { bitmap.Dispose(); return; }
            View.SetImage(bitmap, item.Width, item.Height);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            if (version == viewVersion) NoView.Visibility = Visibility.Visible;
            return;
        }
        ShowPatches();
        UpdateUi();
        await ShowResult(item);
    }

    async Task ShowResult(QueueItem item)
    {
        if (item.ResultPath is null) return;
        int version = viewVersion;
        try
        {
            var bitmap = await LoadBitmap(item.ResultPath);
            if (version != viewVersion || !View.HasImage) { bitmap.Dispose(); return; }
            View.SetAfter(bitmap);
            ShowPatches();
        }
        catch (Exception e)
        {
            App.Log(e);
            ShowMessage(InfoBarSeverity.Warning, "Результат сохранён, но показать его не удалось.");
        }
    }

    async Task<CanvasBitmap> LoadBitmap(string path)
    {
        using var bitmap = await LoadPicture(path, ImageLoader.ViewSide);
        return ToCanvas(bitmap);
    }

    CanvasBitmap ToCanvas(SoftwareBitmap bitmap)
    {
        bitmap.DpiX = bitmap.DpiY = 96;  // иначе Win2D мерит картинку по её DPI, а не в пикселях
        return CanvasBitmap.CreateFromSoftwareBitmap(View.Device, bitmap);
    }

    /// Windows читает эти форматы только с платными или отдельно установленными кодеками.
    static bool NeedsPython(string path) => Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif" or ".avif";

    async Task<SoftwareBitmap> LoadPicture(string path, uint side)
    {
        if (!NeedsPython(path)) return await ImageLoader.Load(path, side);
        var key = Guid.NewGuid().ToString("N");
        var target = Path.Combine(Path.GetTempPath(), $"upscaler-{key}.png");
        var done = decodes[key] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            backend.Send(new { cmd = "decode", key, path, side, target });
            await done.Task;
            return await ImageLoader.Load(target, side);
        }
        finally
        {
            decodes.Remove(key);
            DeleteQuietly(target);
        }
    }

    /// Догружает видимую часть без уменьшения, когда большую картинку приблизили.
    async Task LoadDetails()
    {
        if (loadingDetail) return;  // текущая загрузка в конце сама проверит, что видно теперь
        loadingDetail = true;
        int version = viewVersion;
        try
        {
            foreach (bool after in new[] { true, false })
                while (Selected is { } item && (after ? item.ResultPath : item.FilePath) is { } path
                       && !NeedsPython(path) && View.NeedsDetail(after) is { } part)
                {
                    if (await ImageLoader.LoadPart(path, part) is not var (bitmap, loaded)) break;
                    using (bitmap)
                    {
                        if (version != viewVersion || after && item.ResultPath != path) return;
                        View.SetDetail(after, ToCanvas(bitmap), loaded);
                    }
                }
        }
        catch (Exception e) { App.Log(e); }  // останется уменьшенная копия
        finally
        {
            loadingDetail = false;
            if (version != viewVersion) detailTimer.Start();
        }
    }

    /// Обновляет в просмотре превью и сравнение моделей.
    /// Превью показываются, если готового результата с такими типом и размером ещё нет.
    void ShowPatches()
    {
        var item = Selected;
        bool ready = IsCurrent(item?.ResultOptions);
        List<Patch> Of(string? file) => item?.Patches.Where(p => p.Model == file && p.Size == settings.Size).ToList() ?? [];
        var probes = ready ? [] : Of(model);
        // 100 % считается от того, что показано: прежний результат мог быть другого размера
        var shownSize = !comparing && probes.Count == 0 && item?.ResultOptions is { } old ? old.Size : settings.Size;
        if (item is { Width: > 0 }) View.SetScale(OutputSize.Factor(item.Width, item.Height, shownSize));
        View.SetPatches(probes);
        View.SetPanes(item is null ? [] : models.Where(m => m.Scale >= NeedsScale).Select(m => new ModelPane(m.File, m.Title, Of(m.File),
            preview is { } p && p.Item == item && (p.Model == m.File || previewQueue.Contains(m.File)), m.File == model)).ToList());
        UpdateView();
    }

    /// Выглядит ли результат так же, как получится сейчас. Формат и данные о съёмке на вид не влияют.
    bool IsCurrent(RunOptions? o) => o is not null && o.Model == model && o.Size == settings.Size && o.Strength == settings.Strength;

    static string StrengthTitle(int strength) => strength < 100 ? $", сила {strength} %" : "";

    /// Подписи в просмотре и переключатель вида: без превью или результата сравнивать не с чем.
    void UpdateView()
    {
        var item = Selected;
        bool same = IsCurrent(item?.ResultOptions);
        bool probe = !same && item is not null && item.Patches.Any(p => p.Model == model && p.Size == settings.Size);
        var result = probe ? $"После: {ModelTitle(model!)}, {SizeTitle(settings.Size)}{StrengthTitle(settings.Strength)}"
            : item?.ResultOptions is { } r ? $"После: {ModelTitle(r.Model)}, {SizeTitle(r.Size)}{StrengthTitle(r.Strength)}" + (same ? "" : " · прежние настройки") : "";
        bool canTry = backendReady && !running && !previewing && device != "" && model is not null;
        View.SetLabels(result, result != "" ? "" : canTry ? "Исходник. Чтобы увидеть результат, нажмите «Превью» или «Старт»" : "Исходник");
        ModeSlider.IsEnabled = ModeSide.IsEnabled = ModeResult.IsEnabled = result != "";
    }

    static string SizeTitle(string size) => size.Replace("px", " px");

    void UpdateZoom() => ZoomText.Text = View.HasImage ? $"{View.Percent:0} %" : "";
    void OnFit(object sender, RoutedEventArgs e) => View.Fit();
    void OnActualSize(object sender, RoutedEventArgs e) => View.ShowActualSize();

    void OnPreview(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item || model is null) return;
        SetComparing(false);
        previewQueue.Clear();
        previewTotal = 0;
        AppMessage.IsOpen = false;
        stopping = false;
        StartPreview(item, View.VisibleRegion(), model);
    }

    /// То же превью, но всеми подходящими моделями по очереди.
    void OnCompare(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item || model is null) return;
        SetComparing(true);
        var region = View.CompareRegion(CompareSide);
        previewQueue.Clear();
        foreach (var m in models.Where(m => m.Scale >= NeedsScale)) previewQueue.Enqueue(m.File);
        previewTotal = previewQueue.Count;
        AppMessage.IsOpen = false;
        stopping = false;
        StartPreview(item, region, previewQueue.Dequeue());
        View.ShowRegion(region);
    }

    void StartPreview(QueueItem item, Rect region, string file)
    {
        var key = Guid.NewGuid().ToString("N");
        var target = Path.Combine(Path.GetTempPath(), $"upscaler-{key}.png");
        preview = (key, item, file, settings.Size, region, target);
        previewing = true;
        StatusText.Text = previewStatus = previewTotal == 0 ? "Считаю превью…"
            : $"Считаю превью: {ModelTitle(file)}, {previewTotal - previewQueue.Count} из {previewTotal}…";
        backend.Send(new
        {
            cmd = "preview", key, path = item.FilePath, model = file, size = settings.Size, device, target,
            region = new[] { (int)region.X, (int)region.Y, (int)region.Width, (int)region.Height },
        });
        ShowPatches();
        UpdateUi();
    }

    async Task FinishPreview(string key, string? error)
    {
        if (preview is not { } p || p.Key != key) return;
        bool ok = false;
        try
        {
            if (error is not null) ShowMessage(InfoBarSeverity.Error, error);
            else if (File.Exists(p.File) && items.Contains(p.Item))
            {
                p.Item.Patches.Add(new Patch(p.Model, p.Size, p.Region, await LoadBitmap(p.File)));
                ok = true;
            }
        }
        catch (Exception e)
        {
            App.Log(e);
            ShowMessage(InfoBarSeverity.Error, "Не удалось показать превью.");
        }
        finally
        {
            DeleteQuietly(p.File);
            if (ok && !stopping && previewQueue.TryDequeue(out var next)) StartPreview(p.Item, p.Region, next);
            else
            {
                previewQueue.Clear();
                preview = null;
                previewing = false;
                ShowReady();
                ShowPatches();
                UpdateUi();
            }
        }
    }

    // ---------- обработка ----------

    async void OnStart(object sender, RoutedEventArgs e)
    {
        var list = Pending;
        var big = list.Where(i => i.Megapixels(settings.Size) > BigMegapixels).ToList();
        if (big.Count > 0)
        {
            var max = big.MaxBy(i => i.Megapixels(settings.Size))!;
            var (w, h) = max.Output(settings.Size);
            var text = $"Больше {BigMegapixels:0} Мп получится картинок: {big.Count}. Самая большая — {max.Name}: " +
                       $"{w}×{h}, {max.Megapixels(settings.Size):0} Мп.\n\n" +
                       "Обработка займёт много времени и памяти, а файлы будут большими.";
            if (!await Ask("Результат будет очень большим", text, "Всё равно начать", "Отмена")) return;
        }
        AppMessage.IsOpen = false;
        SetComparing(false);
        batch = list;
        batchOptions = CurrentOptions;
        SetRunning(true);
        batchTime.Reset();
        foreach (var item in batch) item.SetState(ItemState.Waiting);
        FileProgress.Value = TotalProgress.Value = 0;
        FileProgressText.Text = "Загружаю модель…";
        TotalProgressText.Text = "";
        StatusText.Text = "";
        stopping = false;
        SendBatch(batch);
        UpdateUi();
    }

    /// Во время обработки компьютер не засыпает, а на панели задач виден прогресс.
    void SetRunning(bool value)
    {
        running = value;
        shell.SetBusy(value);
    }

    void SendBatch(List<QueueItem> list) => backend.Send(new
    {
        cmd = "start", device, model = batchOptions!.Model, size = batchOptions.Size, format = batchOptions.Format,
        quality = batchOptions.Quality, meta = batchOptions.Meta, strength = batchOptions.Strength, suffix = settings.Suffix,
        @out = batchOptions.Folder, items = list.Select(i => new { id = i.Id, path = i.FilePath, sub = i.Sub }),
    });

    void OnStop(object sender, RoutedEventArgs e)
    {
        stopping = true;
        backend.Send(new { cmd = "stop" });
        StopButton.IsEnabled = false;
        StatusText.Text = "Останавливаю после текущего фрагмента…";
    }

    /// Общий прогресс считается по площади: большие картинки весят больше.
    void ShowProgress(QueueItem item, double part)
    {
        static double Area(QueueItem i) => Math.Max(1.0, (double)i.Width * i.Height);
        int index = batch.IndexOf(item);
        FileProgress.Value = part;
        TotalProgress.Value = (batch.Take(index).Sum(Area) + Area(item) * part) / batch.Sum(Area);
        FileProgressText.Text = $"{item.Name} — {part * 100:0} %";
        TotalProgressText.Text = $"Файл {index + 1} из {batch.Count}{TimeLeft()}";
        shell.SetProgress(TotalProgress.Value);

        // скорость считается только по тому, что действительно обработано: файлы с ошибкой её завысили бы
        string TimeLeft()
        {
            double worked = batch.Take(index).Where(i => i.State == ItemState.Done).Sum(Area)
                + (item.State == ItemState.Error ? 0 : Area(item) * part);
            double left = batch.Skip(index + 1).Sum(Area) + Area(item) * (1 - part);
            if (worked <= 0 || left <= 0 || batchTime.Elapsed.TotalSeconds < 5) return "";
            var time = batchTime.Elapsed * (left / worked);
            int minutes = (int)Math.Ceiling(time.TotalMinutes);
            return " · осталось " + (time.TotalMinutes < 1 ? "меньше минуты"
                : minutes < 60 ? $"около {minutes} мин" : $"около {minutes / 60} ч {minutes % 60} мин");
        }
    }

    async void OnMessage(JsonElement m)
    {
        string Text(string name) => m.GetProperty(name).GetString() ?? "";
        QueueItem? Item() => batch.Find(i => i.Id == m.GetProperty("id").GetInt32());

        switch (Text("event"))
        {
            case "ready":
                await OnReady(m.GetProperty("cuda").GetBoolean(), m.GetProperty("gpu").GetString());
                break;
            case "fatal":
                Fail(Text("message"));
                break;
            case "models":
                var added = m.GetProperty("added").GetString();
                if (addingModel) { addingModel = false; ShowReady(); }
                ShowPresets(m.GetProperty("presets"));
                ShowModels(m.GetProperty("items"), added);
                break;
            case "model_error":
                addingModel = false;
                ShowReady();
                ShowMessage(InfoBarSeverity.Error, Text("message"));
                UpdateUi();
                break;
            case "decoded":
                if (decodes.TryGetValue(Text("key"), out var waiting))
                {
                    if (m.GetProperty("error").GetString() is { } reason) waiting.TrySetException(new IOException(reason));
                    else waiting.TrySetResult();
                }
                break;
            case "probed":
                AddProbed(m.GetProperty("items"));
                break;
            case "preview_done":
                await FinishPreview(Text("key"), null);
                break;
            case "preview_error":
                await FinishPreview(Text("key"), m.GetProperty("message").GetString());
                break;
            case "file_start" when Item() is { } item:
                item.SetState(ItemState.Working);
                ShowProgress(item, 0);
                break;
            case "progress" when Item() is { } item:
                batchTime.Start();
                ShowProgress(item, m.GetProperty("done").GetDouble() / m.GetProperty("total").GetDouble());
                break;
            case "preview_progress" when preview is { } p && p.Key == Text("key") && !stopping:
                StatusText.Text = $"{previewStatus} {100 * m.GetProperty("done").GetInt32() / m.GetProperty("total").GetInt32()} %";
                break;
            case "file_done" when Item() is { } item:
                item.SetState(ItemState.Done);
                (item.ResultPath, item.ResultOptions) = (Text("path"), batchOptions);
                ShowProgress(item, 1);
                UpdateUi();
                if (item == Selected && View.HasImage) await ShowResult(item);
                break;
            case "file_error" when Item() is { } item:
                item.SetState(ItemState.Error, Text("message"));
                ShowProgress(item, 1);
                UpdateUi();
                break;
            case "file_cancelled" when Item() is { } item:
                item.SetState(ItemState.Waiting);
                break;
            case "finished":
                FinishBatch(m.GetProperty("stopped").GetBoolean());
                break;
        }
    }

    void FinishBatch(bool stopped)
    {
        SetRunning(false);
        if (!stopped) shell.Flash();
        int done = batch.Count(i => i.State == ItemState.Done), failed = batch.Count(i => i.State == ItemState.Error);
        var result = batch.LastOrDefault(i => i.State == ItemState.Done)?.ResultPath;
        var text = stopped ? $"Остановлено. Готово: {done} из {batch.Count}"
            : batch.Count == 1 && done == 1 ? $"Готово: {batch[0].Name}" : $"Готово: {done} из {batch.Count}";
        if (failed > 0) text += $", с ошибкой: {failed}";
        ShowMessage(failed > 0 ? InfoBarSeverity.Warning : stopped ? InfoBarSeverity.Informational : InfoBarSeverity.Success, text,
            result);
        ShowReady();
        UpdateUi();
        bool shutDown = settings.ShutDownWhenDone && !stopped;
        settings.ShutDownWhenDone = false;
        if (shutDown) _ = ShutDown();
        else if (!stopped && settings.OpenWhenDone && result is not null) ShowInFolder(result);
    }

    /// Выключает компьютер через минуту, если не отменить. Программы с несохранёнными данными Windows не закроет силой.
    async Task ShutDown()
    {
        if (dialogOpen)
        {
            ShowMessage(InfoBarSeverity.Warning, "Всё готово, но компьютер не выключен: в окне был открыт вопрос.");
            return;
        }
        dialogOpen = true;
        int left = 60;
        bool expired = false;
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void ShowLeft() => text.Text = $"Обработка закончена. Компьютер выключится через {left} с.";
        ShowLeft();
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = "Выключение компьютера", Content = text,
            PrimaryButtonText = "Выключить сейчас", CloseButtonText = "Отменить", DefaultButton = ContentDialogButton.Close,
        };
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            left--;
            ShowLeft();
            if (left > 0) return;
            timer.Stop();
            expired = true;
            dialog.Hide();
        };
        shell.SetBusy(true);  // иначе компьютер мог бы уснуть посреди отсчёта и выключиться уже после пробуждения
        timer.Start();
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary && !expired) return;
            settings.Save();
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0") { CreateNoWindow = true });
        }
        catch (Exception e)
        {
            App.Log(e);
            ShowMessage(InfoBarSeverity.Error, "Не удалось выключить компьютер.");
        }
        finally
        {
            timer.Stop();
            shell.SetBusy(false);
            dialogOpen = false;
        }
    }

    /// Процесс обработки упал: запускаем его заново. Файл, на котором это случилось, получает ошибку,
    /// остальные продолжатся после события ready. Каждое падение убирает файл из очереди, поэтому цикла не будет.
    void OnBackendDied()
    {
        foreach (var d in decodes.Values) d.TrySetException(new IOException("Обработка прервалась"));
        if (!backendReady)  // упал, не успев запуститься: повтор не поможет
        {
            Fail("Модуль обработки не запускается. Перезапустите программу.");
            return;
        }
        backendReady = false;
        if (running)
        {
            var culprit = batch.Find(i => i.State == ItemState.Working) ?? batch.Find(i => i.State == ItemState.Waiting);
            if (culprit is not null)
            {
                culprit.SetState(ItemState.Error, "Обработка аварийно прервалась на этом файле");
                DeleteTempFiles(batchOptions?.Folder is { } f ? Path.Combine(f, culprit.Sub) : Path.GetDirectoryName(culprit.FilePath)!);
            }
            FileProgressText.Text = "Перезапускаю обработку…";
        }
        else if (previewing || addingModel)
        {
            if (preview is { } p) DeleteQuietly(p.File);
            preview = null;
            previewQueue.Clear();
            previewing = addingModel = false;
            ShowPatches();
            ShowMessage(InfoBarSeverity.Error, "Обработка аварийно прервалась. Она перезапущена, попробуйте ещё раз.");
        }
        StatusText.Text = "Перезапускаю нейросеть…";
        backend.Start();
        UpdateUi();
    }

    void ResumeBatch()
    {
        var rest = batch.Where(i => i.State == ItemState.Waiting).ToList();
        if (stopping || rest.Count == 0) FinishBatch(stopping);
        else SendBatch(rest);
    }

    /// Недописанные файлы, которые упавший процесс не успел убрать.
    static void DeleteTempFiles(string folder)
    {
        try { foreach (var file in Directory.GetFiles(folder, "~upscaler-*.tmp")) DeleteQuietly(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Log(e); }
    }

    static void DeleteQuietly(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    async Task OnReady(bool cuda, string? gpu)
    {
        backendReady = true;
        if (cuda) device = "cuda";
        else if (device != "cpu" && await Ask("Видеокарта недоступна",
                     "Программа не нашла видеокарту NVIDIA. Обновите драйвер и перезапустите программу.\n\n" +
                     "Можно продолжить на процессоре, но это очень медленно: одна картинка может занять десятки минут.",
                     "Работать на процессоре", "Не сейчас")) device = "cpu";
        gpuName = gpu;
        ShowReady();
        if (running) ResumeBatch();
        else if (device == "cuda" && model is not null) backend.Send(new { cmd = "warm", device, model });  // чтобы первый «Старт» не ждал загрузки
        UpdateUi();
    }

    string? gpuName;

    void ShowReady() => StatusText.Text = device switch
    {
        "cuda" => gpuName,
        "cpu" => "Медленный режим: процессор",
        _ => "Видеокарта недоступна",
    };

    void Fail(string message)
    {
        device = "";
        if (running) shell.Flash();
        SetRunning(false);
        previewing = addingModel = false;
        foreach (var item in batch.Where(i => i.State == ItemState.Working)) item.SetState(ItemState.Error, "Обработка прервалась");
        StatusText.Text = "";
        ShowMessage(InfoBarSeverity.Error, $"{message} Подробности: {App.LogPath}");
        UpdateUi();
    }

    // ---------- общее состояние окна ----------

    void UpdateUi()
    {
        if (!initialized) return;
        var item = Selected;
        var pending = Pending;
        bool busy = running || previewing || addingModel || !backendReady, any = items.Count > 0;

        EmptyPanel.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        QueuePanel.Visibility = Toolbar.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        QueueTitle.Text = $"Очередь: {items.Count}";
        var options = CurrentOptions;
        foreach (var i in items) i.SetStale(i.State == ItemState.Done && i.ResultOptions != options);
        ViewInfo.Text = item?.Name ?? "";
        ItemError.IsOpen = item?.Error is not null;
        ItemError.Message = item is null ? "" : $"{item.Name}: {item.Error}";

        foreach (var c in OptionsPanel.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
                     .SelectMany(g => g.Children).OfType<Control>()) c.IsEnabled = !busy;
        foreach (var card in ModelPanel.Children.OfType<RadioButton>()) card.IsEnabled = !busy && ((ModelInfo)card.Tag).Scale >= NeedsScale;
        bool exact = ScaleExact.IsChecked == true;
        ExactBox.IsEnabled = CustomBox.IsEnabled = StrengthSlider.IsEnabled = !busy;
        DoneBox.SelectedIndex = settings.ShutDownWhenDone ? 2 : settings.OpenWhenDone ? 1 : 0;
        SizeHint.Visibility = Scale1.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ExactBox.Visibility = exact ? Visibility.Visible : Visibility.Collapsed;
        CustomBox.Visibility = exact && settings.Exact == CustomKey ? Visibility.Visible : Visibility.Collapsed;
        AddModelButton.IsEnabled = !busy && device != "";
        FolderButton.IsEnabled = SettingsButton.IsEnabled = !busy;
        FolderButton.Visibility = settings.ToFolder ? Visibility.Visible : Visibility.Collapsed;
        SaveHint.Visibility = settings.ToFolder ? Visibility.Collapsed : Visibility.Visible;
        FolderText.Text = settings.Folder ?? "";
        ToolTipService.SetToolTip(FolderButton, settings.Folder);

        var s = settings.Size;
        var lines = new List<string>();
        if (item is { Width: > 0 })
        {
            var (w, h) = item.Output(s);
            bool capped = exact && OutputSize.Factor(item.Width, item.Height, s) == OutputSize.Max;
            lines.Add($"Выбранная: {w}×{h}, {item.Megapixels(s):0.#} Мп" + (capped ? "\nБольше 4x не увеличивается" : ""));
        }
        if (any) lines.Add($"К обработке: {pending.Count}, всего {pending.Sum(i => i.Megapixels(s)):0.#} Мп");
        TotalText.Text = string.Join("\n", lines);
        int big = pending.Count(i => i.Megapixels(s) > BigMegapixels);
        BigWarning.Visibility = big > 0 ? Visibility.Visible : Visibility.Collapsed;
        BigWarning.Text = $"Больше {BigMegapixels:0} Мп: {big}. Это долго и займёт много места";

        ProgressPanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StartButton.IsEnabled = !busy && device != "" && model is not null && pending.Count > 0;
        StopButton.IsEnabled = (running || previewing) && backendReady && !stopping;
        ShowButton.IsEnabled = item?.ResultPath is not null;
        PreviewButton.IsEnabled = !busy && device != "" && model is not null && View.HasImage;
        CompareButton.IsEnabled = PreviewButton.IsEnabled;
        CompareButton.Visibility = models.Count(m => m.Scale >= NeedsScale) > 1 ? Visibility.Visible : Visibility.Collapsed;
        RemoveButton.IsEnabled = !busy && item is not null;
        ClearButton.IsEnabled = !busy;
        FitButton.IsEnabled = ActualButton.IsEnabled = View.HasImage;
        UpdateZoom();
        UpdateView();
    }

    /// result - готовый файл: рядом с сообщением появится кнопка, которая покажет его в папке.
    void ShowMessage(InfoBarSeverity severity, string text, string? result = null)
    {
        Button? open = null;
        if (result is not null)
        {
            open = new Button { Content = "Открыть папку" };
            open.Click += (_, _) => ShowInFolder(result);
        }
        AppMessage.ActionButton = open;
        (AppMessage.Severity, AppMessage.Message, AppMessage.IsOpen) = (severity, text, true);
    }

    async Task<bool> Ask(string title, string text, string yes, string no)
    {
        if (dialogOpen) return false;  // двух вопросов сразу WinUI не допускает
        dialogOpen = true;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = yes, CloseButtonText = no, DefaultButton = ContentDialogButton.Close,
        };
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        finally { dialogOpen = false; }
    }
}
