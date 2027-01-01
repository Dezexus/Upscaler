using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace UpscalerSetup;

/// Файл установщика: сама программа установки, за ней архив ZIP с Upscaler и 16 байт:
/// где начинается архив и метка. Без архива этот же файл служит программой удаления.
static class Payload
{
    static readonly byte[] Magic = "UPSCPAY1"u8.ToArray();
    static string Self => Environment.ProcessPath!;

    /// Где начинается архив; null, если его нет.
    public static long? Offset()
    {
        using var file = File.OpenRead(Self);
        if (file.Length < 16) return null;
        Span<byte> tail = stackalloc byte[16];
        file.Seek(-16, SeekOrigin.End);
        file.ReadExactly(tail);
        return tail[8..].SequenceEqual(Magic) ? BinaryPrimitives.ReadInt64LittleEndian(tail) : null;
    }

    public static ZipArchive Open()
    {
        long offset = Offset() ?? throw new SetupError("В этом файле нет данных для установки. Скачайте установщик заново.");
        var file = File.OpenRead(Self);
        return new ZipArchive(new Slice(file, offset, file.Length - 16 - offset), ZipArchiveMode.Read);
    }

    /// Копия установщика без архива: программа удаления.
    public static void CopyStub(string target)
    {
        using var source = File.OpenRead(Self);
        using var output = File.Create(target);
        new Slice(source, 0, Offset() ?? source.Length).CopyTo(output);
    }

    /// Собирает установщик из папки проекта. python - папка с Python, uv - программа, которая поставит библиотеки.
    public static void Pack(string root, string uv, string python, string output)
    {
        string zipPath = output + ".zip";
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            void Add(string file, string name) => zip.CreateEntryFromFile(file, name,
                IsModel(file) ? CompressionLevel.NoCompression : CompressionLevel.Optimal);  // модели не сжимаются
            void AddFolder(string folder, string pattern, SearchOption depth, Func<string, bool> wanted)
            {
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), pattern, depth).Where(wanted))
                    Add(file, Path.GetRelativePath(root, file).Replace('\\', '/'));
            }
            AddFolder("app", "*", SearchOption.AllDirectories, f => !f.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
            AddFolder("upscaler", "*.py", SearchOption.TopDirectoryOnly, _ => true);
            AddFolder("models", "*", SearchOption.TopDirectoryOnly, IsModel);
            Add(Path.Combine(root, "requirements.txt"), "requirements.txt");
            Add(Path.Combine(root, "README.md"), "README.md");
            Add(uv, Installer.Temp + "/uv.exe");
            foreach (var file in Directory.EnumerateFiles(python, "*", SearchOption.AllDirectories))
                Add(file, "python/" + Path.GetRelativePath(python, file).Replace('\\', '/'));
        }
        using (var result = File.Create(output))
        {
            CopyStub(output + ".stub");
            long offset;
            using (var stub = File.OpenRead(output + ".stub")) { stub.CopyTo(result); offset = stub.Length; }
            using (var zip = File.OpenRead(zipPath)) zip.CopyTo(result);
            Span<byte> tail = stackalloc byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(tail, offset);
            Magic.CopyTo(tail[8..]);
            result.Write(tail);
        }
        File.Delete(zipPath);
        File.Delete(output + ".stub");
    }

    static bool IsModel(string file) => Path.GetExtension(file).ToLowerInvariant() is ".safetensors" or ".pth";
}

/// Часть файла как отдельный поток, только для чтения.
sealed class Slice(Stream source, long start, long length) : Stream
{
    long position;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        long left = length - position;
        if (left <= 0) return 0;
        source.Position = start + position;
        int read = source.Read(buffer[..(int)Math.Min(buffer.Length, left)]);
        position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => position + offset,
        _ => length + offset,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }
}
