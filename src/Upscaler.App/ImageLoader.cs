using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace UpscalerApp;

public static class ImageLoader
{
    /// Видеокарта не принимает картинки больше 16384 по стороне; для просмотра всей картинки хватает 8192,
    /// а при сильном приближении видимая часть догружается через LoadPart.
    public const uint ViewSide = 8192;

    /// Читает картинку с учётом поворота EXIF и цветового профиля, при необходимости уменьшая.
    public static Task<SoftwareBitmap> Load(string path, uint maxSide) => Task.Run(async () =>
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
        double k = Math.Min(1, (double)maxSide / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        if (k < 1)
        {
            transform.ScaledWidth = Math.Max(1, (uint)(decoder.PixelWidth * k));
            transform.ScaledHeight = Math.Max(1, (uint)(decoder.PixelHeight * k));
        }
        return await Decode(decoder, transform);
    });

    static async Task<SoftwareBitmap> Decode(BitmapDecoder decoder, BitmapTransform transform)
    {
        async Task<SoftwareBitmap> With(ColorManagementMode colors) => await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, colors);
        try { return await With(ColorManagementMode.ColorManageToSRgb); }
        catch (Exception) { return await With(ColorManagementMode.DoNotColorManage); }  // испорченный профиль
    }

    /// Сохраняет картинку из буфера обмена в PNG.
    public static async Task SavePasted(DataPackageView data, string path)
    {
        // «PNG» кладут программы, которые копируют с прозрачностью
        using var png = data.Contains("PNG") ? await data.GetDataAsync("PNG") as IRandomAccessStream : null;
        using var source = png ?? await (await data.GetBitmapAsync()).OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(source);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);
        var pixels = new byte[4 * bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        bool empty = true;
        for (int i = 3; i < pixels.Length && empty; i += 4) empty = pixels[i] == 0;
        if (empty)  // программа не заполнила прозрачность: картинка на самом деле непрозрачная
        {
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            bitmap.CopyFromBuffer(pixels.AsBuffer());
        }
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var target = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
    }

    /// Читает часть картинки без уменьшения, с запасом по краям. Координаты - доли картинки, от 0 до 1.
    /// null, если часть больше ViewSide: без уменьшения её на экране всё равно не увидеть.
    public static Task<(SoftwareBitmap Bitmap, Rect Part)?> LoadPart(string path, Rect part) => Task.Run(async () =>
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        uint width = decoder.OrientedPixelWidth, height = decoder.OrientedPixelHeight;

        static (uint Start, uint Length)? Side(double from, double to, uint size)
        {
            double a = Math.Clamp(Math.Floor(from * size), 0, size - 1), b = Math.Clamp(Math.Ceiling(to * size), a + 1, size);
            if (b - a > ViewSide) return null;
            double margin = Math.Floor(Math.Min((b - a) / 2, (ViewSide - (b - a)) / 2));
            (a, b) = (Math.Max(0, a - margin), Math.Min(size, b + margin));
            return ((uint)a, (uint)(b - a));
        }
        if (Side(part.Left, part.Right, width) is not var (x, w) || Side(part.Top, part.Bottom, height) is not var (y, h))
            return ((SoftwareBitmap, Rect)?)null;

        var bounds = new BitmapBounds { X = x, Y = y, Width = w, Height = h };  // уже с учётом поворота по EXIF
        var bitmap = await Decode(decoder, new BitmapTransform { Bounds = bounds });
        return (bitmap, new Rect((double)x / width, (double)y / height, (double)w / width, (double)h / height));
    });
}
