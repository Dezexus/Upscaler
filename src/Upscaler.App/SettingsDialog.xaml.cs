using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;

namespace UpscalerApp;

/// То, что меняют редко. Действует сразу, на диск настройки пишет окно, когда диалог закрыт.
public sealed partial class SettingsDialog : ContentDialog
{
    static readonly string[] Namings = ["size", "model", "custom"], Metas = ["all", "no_gps", "none"], Themes = ["dark", "light", "system"];

    readonly Settings settings;
    readonly string modelTitle;
    readonly bool ready;  // до этого момента события полей - не от пользователя

    public event Action? ModelDeleted, ThemeChanged;

    public SettingsDialog(Settings settings, IEnumerable<ModelInfo> own, string modelTitle)
    {
        (this.settings, this.modelTitle) = (settings, modelTitle);
        InitializeComponent();
        NamingBox.SelectedIndex = Math.Max(0, Array.IndexOf(Namings, settings.Naming));
        SuffixBox.Text = settings.CustomSuffix;
        QualitySlider.Value = settings.Quality;
        MetaBox.SelectedIndex = Math.Max(0, Array.IndexOf(Metas, settings.Meta));
        DoneBox.SelectedIndex = settings.ShutDownWhenDone ? 2 : settings.OpenWhenDone ? 1 : 0;
        ThemeBox.SelectedIndex = Math.Max(0, Array.IndexOf(Themes, settings.Theme));
        foreach (var m in own) ModelList.Children.Add(Row(m));
        ShowHint();
        ShowName();
        QualityText.Text = $"{settings.Quality}";
        ready = true;
    }

    void ShowName()
    {
        SuffixBox.Visibility = settings.Naming == "custom" ? Visibility.Visible : Visibility.Collapsed;
        NameExample.Text = "Пример: фото" + settings.Suffix.Replace("{size}", settings.Size).Replace("{model}", modelTitle) + "." + settings.Format;
    }

    void OnNamingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        settings.Naming = Namings[NamingBox.SelectedIndex];
        ShowName();
    }

    void OnSuffixChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready) return;
        var allowed = string.Concat(SuffixBox.Text.Split(Path.GetInvalidFileNameChars()));
        if (allowed != SuffixBox.Text)
        {
            int at = SuffixBox.SelectionStart - (SuffixBox.Text.Length - allowed.Length);
            SuffixBox.Text = allowed;  // событие придёт ещё раз
            SuffixBox.SelectionStart = Math.Max(0, at);
            return;
        }
        settings.CustomSuffix = allowed;
        ShowName();
    }

    void OnQualityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!ready) return;
        settings.Quality = (int)e.NewValue;
        QualityText.Text = $"{settings.Quality}";
    }

    void OnMetaChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) settings.Meta = Metas[MetaBox.SelectedIndex];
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
