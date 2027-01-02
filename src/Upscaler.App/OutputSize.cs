using System.Globalization;

namespace UpscalerApp;

/// Размер результата строкой: "edit" (без обработки) или множитель: "1x", "2x", "1.5x".
/// Считает так же, как output_factor и output_size в core.py.
public static class OutputSize
{
    public const double Max = 4;
    /// Сохранить без нейросети: только с удалёнными объектами и в нужном формате.
    public const string AsIs = "edit";

    public static string Of(double factor) => factor.ToString("0.######", CultureInfo.InvariantCulture) + "x";

    /// Коротко, как в имени файла: "1.555916x" - это "1.56x".
    public static string Short(string size) => size == AsIs ? size : Factor(size).ToString("0.##", CultureInfo.InvariantCulture) + "x";

    public static bool IsValid(string size) => size == AsIs || size.EndsWith('x')
        && double.TryParse(size[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double k) && k is >= 1 and <= Max;

    /// Какой должна быть модель, чтобы справиться с таким размером.
    public static int NeedsScale(string size) => Factor(size) switch { <= 1 => 1, <= 2 => 2, _ => 4 };

    public static double Factor(string size) => size == AsIs ? 1 : double.Parse(size[..^1], CultureInfo.InvariantCulture);

    public static (int W, int H) Of(int w, int h, string size)
    {
        double k = Factor(size);
        return (Math.Max(1, (int)Math.Round(w * k)), Math.Max(1, (int)Math.Round(h * k)));
    }
}
