using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;

namespace UpscalerApp;

/// То, что меняют редко. Действует сразу, на диск настройки пишет окно, когда диалог закрыт.
public sealed partial class SettingsDialog : ContentDialog
{
    static readonly string[] Themes = ["system", "light", "dark"];

    readonly Settings settings;
    readonly bool canChangeModels;
    readonly bool ready;  // до этого момента события полей - не от пользователя

    public event Action? ModelDeleted, ThemeChanged;
    /// Попросили добавить модель: файл выбирает и проверяет окно, когда диалог закроется.
    public bool AddModelRequested { get; private set; }

    /// canChangeModels - нейросеть запущена и ничем не занята.
    public SettingsDialog(Settings settings, IEnumerable<ModelInfo> own, bool canChangeModels)
    {
        this.settings = settings;
        this.canChangeModels = canChangeModels;
        InitializeComponent();
        ThemeBox.SelectedIndex = Math.Max(0, Array.IndexOf(Themes, settings.Theme));
        foreach (var m in own) ModelList.Children.Add(Row(m));
        AddModelButton.IsEnabled = canChangeModels;
        ShowHint();
        VersionText.Text = $"Upscaler {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        ready = true;
    }

    void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        settings.Theme = Themes[ThemeBox.SelectedIndex];
        ThemeChanged?.Invoke();
    }

    void ShowHint() => ModelHint.Text = !canChangeModels ? "Добавлять и удалять модели можно, когда программа ничем не занята"
        : ModelList.Children.Count == 0 ? "Своих моделей пока нет" : "Удалённая модель попадёт в корзину Windows";

    void OnAddModel(object sender, RoutedEventArgs e)
    {
        AddModelRequested = true;
        Hide();
    }

    void OnOpenLog(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(App.LogPath)) Process.Start(new ProcessStartInfo(App.LogPath) { UseShellExecute = true });
            else LogHint.Text = "Журнал пуст: сбоев не было";
        }
        catch (Exception ex)
        {
            App.Log(ex);
            LogHint.Text = $"Не удалось открыть журнал: {App.LogPath}";
        }
        LogHint.Visibility = LogHint.Text == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    Grid Row(ModelInfo model)
    {
        var title = new TextBlock { Text = model.Title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(title, model.File);
        var delete = new Button { Content = "Удалить", IsEnabled = canChangeModels };
        AutomationProperties.SetName(delete, $"Удалить {model.Title}");
        Grid.SetColumn(delete, 1);
        var row = new Grid { ColumnSpacing = 8, Children = { title, delete } };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        delete.Click += async (_, _) =>
        {
            delete.IsEnabled = false;
            ModelError.Visibility = Visibility.Collapsed;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(Path.Combine(App.Root, "models", model.File));
                await file.DeleteAsync(StorageDeleteOption.Default);
            }
            catch (FileNotFoundException) { }  // уже удалили вручную
            catch (Exception e)
            {
                App.Log(e);
                ModelError.Text = $"Не удалось удалить «{model.Title}». Возможно, файл занят другой программой";
                ModelError.Visibility = Visibility.Visible;
                delete.IsEnabled = true;
                return;
            }
            ModelList.Children.Remove(row);
            ShowHint();
            ModelDeleted?.Invoke();
        };
        return row;
    }
}
