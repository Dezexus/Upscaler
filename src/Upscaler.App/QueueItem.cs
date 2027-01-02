using System.ComponentModel;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace UpscalerApp;

public enum ItemState { Waiting, Working, Done, Error }

/// Модель из папки models. Scale - во сколько раз она увеличивает, Own - добавил пользователь.
public record ModelInfo(string File, string Title, string Hint, int Scale, bool Own);

/// Превью: увеличенный кусок картинки. Region - в пикселях исходника.
public record Patch(string Model, string Size, Rect Region, CanvasBitmap Bitmap);

/// Удалённый объект: изменённый кусок картинки и его место в пикселях исходника. File читает модуль обработки.
public record Edit(string File, Rect Region, CanvasBitmap Bitmap);

/// С какими настройками сделан результат. Quality - только для JPG и WEBP.
public record RunOptions(string Model, string Size, string Format, string? Folder, int? Quality, string Meta, int Strength);

public class QueueItem(int id, string path, string sub, int width, int height) : INotifyPropertyChanged
{
    public int Id { get; } = id;
    public string FilePath { get; } = path;
    /// Подпапка внутри добавленной папки: при сохранении «В папку» она повторяется.
    public string Sub { get; } = sub;
    public string Name { get; } = Path.GetFileName(path);
    public int Width { get; } = width;
    public int Height { get; } = height;
    public List<Patch> Patches { get; } = [];
    /// Удалённые объекты по порядку. Исходный файл не меняется.
    public List<Edit> Edits { get; } = [];
    /// Отменённые правки: их можно вернуть, пока не сделана новая.
    public Stack<Edit> Undone { get; } = [];
    /// У каждого набора правок своё значение: после отмены оно снова прежнее.
    public string EditState => Applied.Count > 0 ? Applied[^1].File : "";
    /// Включён ли эффект «Удаление объектов». Выключенные правки не теряются.
    public bool UseEdits { get; set; } = true;
    public IReadOnlyList<Edit> Applied => UseEdits ? Edits : [];
    public string? ResultPath { get; set; }
    /// Каким был EditState, когда сделан результат.
    public string ResultEdits { get; set; } = "";
    public RunOptions? ResultOptions { get; set; }
    public string? Error { get; private set; }
    public ItemState State { get; private set; }
    /// Готово, но настройки с тех пор изменили: «Экспорт» обработает картинку заново.
    public bool Stale { get; private set; }
    public ImageSource? Thumbnail { get; private set; }
    public string SizeText { get; private set; } = "";

    public string Glyph => State switch
    {
        ItemState.Working => "\uE895",
        ItemState.Done => Stale ? "\uE72C" : "\uE73E",
        ItemState.Error => "\uE783",
        _ => "\uE823",
    };
    public string StateText => State switch
    {
        ItemState.Working => "Обрабатывается",
        ItemState.Done => !Stale ? "Готово" : ResultEdits != EditState ? "Картинка изменена" : "Настройки изменены",
        ItemState.Error => "Ошибка",
        _ => "Ожидает",
    };
    public string Tip => Error is not null ? $"{FilePath}\n{Error}"
        : State == ItemState.Done && Stale ? $"{FilePath}\nГотово, но с тех пор были изменения. «Экспорт» обработает заново, готовый файл останется\nДвойной щелчок откроет готовый результат"
        : State == ItemState.Done ? $"{FilePath}\nДвойной щелчок откроет результат" : FilePath;

    public string RemoveLabel => $"Убрать {Name} из очереди";

    /// Так карточку в очереди называет экранный диктор.
    public override string ToString() => string.Join(", ", new[] { Name, SizeText, StateText, Error }.Where(s => !string.IsNullOrEmpty(s)));

    /// Файл не прочитался: обрабатывать нечего, в экспорт он не идёт.
    public bool Broken => Width == 0;

    public (int W, int H) Output(string size) => Width == 0 ? (0, 0) : OutputSize.Of(Width, Height, size);

    public double Megapixels(string size)
    {
        var (w, h) = Output(size);
        return (double)w * h / 1e6;
    }

    public void SetState(ItemState state, string? error = null)
    {
        (State, Error) = (state, error);
        Notify(nameof(Glyph), nameof(StateText), nameof(Tip));
    }

    public void SetStale(bool value)
    {
        Stale = value;
        Notify(nameof(Glyph), nameof(StateText), nameof(Tip));
    }

    /// Можно ли сейчас убрать картинку из очереди: от этого зависит крестик на карточке.
    public bool CanRemove { get; private set; } = true;

    public void SetCanRemove(bool value)
    {
        if (CanRemove == value) return;
        CanRemove = value;
        Notify(nameof(CanRemove));
    }

    public void SetSize(string size)
    {
        var (w, h) = Output(size);
        SizeText = Width == 0 ? "" : $"{Width}×{Height} → {w}×{h}";
        Notify(nameof(SizeText));
    }

    public void SetThumbnail(ImageSource image)
    {
        Thumbnail = image;
        Notify(nameof(Thumbnail));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new(name));
    }
}
