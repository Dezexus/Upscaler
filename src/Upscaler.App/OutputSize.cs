using System.Globalization;

namespace UpscalerApp;

/// Готовый точный размер. Список приходит от модуля обработки.
public record SizePreset(string Key, string Title, int Long, int? Short);

/// Размер результата строкой: "edit" (без обработки), "1x", "2x", "4x", ключ готового размера или "5000px".
/// Считает так же, как output_factor и output_size в core.py.
public static class OutputSize
{
    public const double Max = 4;
    /// Сохранить без нейросети: только с удалёнными объектами и в нужном формате.
    public const string AsIs = "edit";
    public static List<SizePreset> Presets { get; set; } = [];

    /// Какой должна быть модель, чтобы справиться с таким размером.
    public static int NeedsScale(string size) => size switch { AsIs or "1x" => 1, "2x" => 2, _ => 4 };

    public static double Factor(int w, int h, string size)
    {
        if (size == AsIs) return 1;
        if (size is "1x" or "2x" or "4x") return size[0] - '0';
        double k;
        if (Presets.Find(p => p.Key == size) is { } preset)
        {
            k = (double)preset.Long / Math.Max(w, h);
            if (preset.Short is { } side) k = Math.Min(k, (double)side / Math.Min(w, h));
        }
        else k = int.TryParse(size.Replace("px", ""), CultureInfo.InvariantCulture, out int px) ? (double)px / Math.Max(w, h) : Max;
        return Math.Min(k, Max);
    }

    public static (int W, int H) Of(int w, int h, string size)
    {
        double k = Factor(w, h, size);
        return (Math.Max(1, (int)Math.Round(w * k)), Math.Max(1, (int)Math.Round(h * k)));
    }
}
