using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;

namespace UpscalerApp;

/// То, что меняют редко. Действует сразу, на диск настройки пишет окно, когда диалог закрыт.
public sealed partial class SettingsDialog : ContentDialog
{
    static readonly string[] Themes = ["dark", "light", "system"];

    readonly Settings settings;
    readonly bool ready;  // до этого момента события полей - не от пользователя

    public event Action? ModelDeleted, ThemeChanged;

    public SettingsDialog(Settings settings, IEnumerable<ModelInfo> own)
    {
        this.settings = settings;
        InitializeComponent();
        DoneBox.SelectedIndex = settings.ShutDownWhenDone ? 2 : settings.OpenWhenDone ? 1 : 0;
        ThemeBox.SelectedIndex = Math.Max(0, Array.IndexOf(Themes, settings.Theme));
        foreach (var m in own) ModelList.Children.Add(Row(m));
        ShowHint();
        ready = true;
    }

    void OnDoneChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) (settings.OpenWhenDone, settings.ShutDownWhenDone) = (DoneBox.SelectedIndex == 1, DoneBox.SelectedIndex == 2);
    }

    void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        settings.Theme = Themes[ThemeBox.SelectedIndex];
        ThemeChanged?.Invoke();
    }

    void ShowHint() => ModelHint.Text = ModelList.Children.Count == 0
        ? "Своих моделей пока нет. Добавить их можно под списком моделей" : "Удалённая модель попадёт в корзину Windows";

    Grid Row(ModelInfo model)
    {
        var title = new TextBlock { Text = model.Title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(title, model.File);
        var delete = new Button { Content = "Удалить" };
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
