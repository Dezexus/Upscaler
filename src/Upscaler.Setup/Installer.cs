using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace UpscalerSetup;

/// Ошибка, текст которой можно показать пользователю как есть.
class SetupError(string message) : Exception(message);

/// Что сейчас происходит. Fraction = null: сколько осталось, неизвестно.
record Status(int Step, string Stage, string Detail, double? Fraction);

static class Log
{
    public static string FilePath { get; } = Path.Combine(Path.GetTempPath(), "UpscalerSetup.log");
    static readonly object Gate = new();

    public static void Write(string text)
    {
        lock (Gate)
        {
            try { File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}"); }
            catch (IOException) { }
        }
    }
}

/// Установка и удаление. Всё лежит в одной папке пользователя, права администратора не нужны.
static class Installer
{
    public const string Name = "Upscaler";
    public const string Temp = ".setup";       // uv и его кэш на время установки
    public const int Steps = 3;
    public const long NeededBytes = 8L << 30;  // 6,5 ГБ программа и запас на время установки
    const long LibraryBytes = 5_800_000_000;   // примерный размер библиотек, для полосы прогресса
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Name;

    public static string Version => typeof(Installer).Assembly.GetName().Version!.ToString(3);

    public static string DefaultFolder()
    {
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        return key?.GetValue("InstallLocation") is string folder && IsInstalled(folder) ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Name);
    }

    public static string AppExe(string folder) => Path.Combine(folder, "app", "Upscaler.exe");
    static string Uninstaller(string folder) => Path.Combine(folder, "Uninstall.exe");

    /// Папка с прошлой установкой: её можно обновить, а при удалении - стереть целиком.
    public static bool IsInstalled(string folder) => File.Exists(Uninstaller(folder)) && File.Exists(AppExe(folder));

    public static bool IsEmpty(string folder) => !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any();

    public static bool IsRunning(string folder)
    {
        foreach (var process in Process.GetProcessesByName("Upscaler"))
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, AppExe(folder), StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        return false;
    }

    // ---------- установка ----------

    /// shell = false: только файлы, без ярлыков и записи в «Приложениях».
    public static async Task Install(string folder, bool desktop, bool shell, IProgress<Status> progress, CancellationToken cancel)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Log.Write($"установка {Version} в {folder}");
        if (!IsEmpty(folder) && !IsInstalled(folder)) throw new SetupError("В этой папке лежат другие файлы. Выберите пустую папку.");
        if (IsRunning(folder)) throw new SetupError("Upscaler сейчас открыт. Закройте его и повторите.");
        bool fresh = !Directory.Exists(folder);
        try
        {
            Directory.CreateDirectory(folder);
            await Task.Run(() => Extract(folder, progress, cancel), cancel);
            await InstallLibraries(folder, progress, cancel);
            progress.Report(new(3, "Завершаю установку", "", null));
            DeleteFolder(Path.Combine(folder, Temp));
            if (shell) await Task.Run(() => Register(folder, desktop), cancel);
            Log.Write("установка завершена");
        }
        catch (OperationCanceledException)
        {
            Log.Write("установка отменена");
            if (fresh) DeleteFolder(folder);  // после ошибки папка остаётся: повтор не скачивает всё заново
            throw;
        }
        catch (Exception e)
        {
            Log.Write($"ошибка: {e}");
            throw;
        }
    }

    static void Extract(string folder, IProgress<Status> progress, CancellationToken cancel)
    {
        // файлы прошлой версии, которых в новой может не быть; модели и настройки остаются
        DeleteFolder(Path.Combine(folder, "app"));
        DeleteFolder(Path.Combine(folder, "upscaler"));
        DeleteFolder(Path.Combine(folder, "python"));
        using var zip = Payload.Open();
        long total = zip.Entries.Sum(e => e.Length), done = 0;
        var buffer = new byte[1 << 20];
        var shown = Stopwatch.StartNew();
        foreach (var entry in zip.Entries)
        {
            string target = Path.GetFullPath(Path.Combine(folder, entry.FullName));
            if (!target.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new SetupError("Установщик повреждён. Скачайте его заново.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = File.Create(target);
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
                done += read;
                if (shown.ElapsedMilliseconds < 50) continue;
                shown.Restart();
                progress.Report(new(1, "Копирую программу", $"{Size(done)} из {Size(total)}", (double)done / total));
            }
        }
        Payload.CopyStub(Uninstaller(folder));
    }

    /// Python и библиотеки из requirements.txt ставит uv. Всё лежит внутри папки программы.
    static async Task InstallLibraries(string folder, IProgress<Status> progress, CancellationToken cancel)
    {
        const string stage = "Скачиваю PyTorch и библиотеки";
        string venv = Path.Combine(folder, "venv"), marker = Path.Combine(venv, "requirements.installed");
        string wanted = File.ReadAllText(Path.Combine(folder, "requirements.txt"));
        if (File.Exists(Path.Combine(venv, "Scripts", "python.exe")) && File.Exists(marker) && SameLibraries(File.ReadAllText(marker), wanted))
        {
            Log.Write("библиотеки уже стоят");
            return;
        }
        progress.Report(new(2, stage, "Готовлю Python", null));
        await Task.Run(() => DeleteFolder(venv), cancel);
        string cache = Path.Combine(folder, Temp, "cache");
        Task Uv(string arguments) => Run(Path.Combine(folder, Temp, "uv.exe"), arguments, folder, new()
        {
            ["UV_CACHE_DIR"] = cache, ["UV_PYTHON_DOWNLOADS"] = "never", ["UV_NO_CONFIG"] = "1", ["UV_NO_PROGRESS"] = "1",
        }, cancel);
        await Uv(@"venv venv --python python\python.exe");  // Python лежит в установщике

        // uv не сообщает, сколько скачал, поэтому следим за размером его кэша
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var watch = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                long size = FolderSize(cache);
                progress.Report(new(2, stage, $"{Size(size)} из примерно {Size(LibraryBytes)}", Math.Min(0.98, (double)size / LibraryBytes)));
                try { await Task.Delay(1500, watching.Token); } catch (OperationCanceledException) { }
            }
        });
        try
        {
            // unsafe-best-match: на сервере PyTorch лежат и другие библиотеки, но не тех версий, что нужны
            await Uv(@"pip install --python venv\Scripts\python.exe -r requirements.txt --index-strategy unsafe-best-match");
        }
        finally
        {
            watching.Cancel();
            await watch;
        }
        File.WriteAllText(marker, wanted);
    }

    /// Раньше вместе с программой ставился pytest. Ради него одного скачивать всё заново не нужно.
    static bool SameLibraries(string installed, string wanted)
    {
        static IEnumerable<string> Lines(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => l != "" && !l.StartsWith("pytest=="));
        return Lines(installed).SequenceEqual(Lines(wanted));
    }

    static readonly string[] NetworkErrors = ["error sending request", "dns error", "Failed to fetch", "Failed to download",
        "timed out", "error reading a body from connection", "Request failed after"];

    static async Task Run(string exe, string arguments, string folder, Dictionary<string, string> environment, CancellationToken cancel)
    {
        Log.Write($"> {Path.GetFileName(exe)} {arguments}");
        var info = new ProcessStartInfo(exe, arguments)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var (key, value) in environment) info.Environment[key] = value;
        using var process = Process.Start(info)!;
        bool network = false;
        void OnLine(object _, DataReceivedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            Log.Write(e.Data);
            network |= NetworkErrors.Any(e.Data.Contains);
        }
        process.OutputDataReceived += OnLine;
        process.ErrorDataReceived += OnLine;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { await process.WaitForExitAsync(cancel); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);  // иначе его файлы ещё заняты
            throw;
        }
        if (process.ExitCode == 0) return;
        throw new SetupError(network ? "Не удалось скачать библиотеки. Проверьте интернет и повторите: скачанное сохранится."
            : "Не удалось установить библиотеки.");
    }

    // ---------- ярлыки и «Приложения» ----------

    static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk");
    static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Name + ".lnk");

    static void Register(string folder, bool desktop)
    {
        CreateLink(StartMenuLink, folder);
        if (desktop) CreateLink(DesktopLink, folder);
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", Name);
        key.SetValue("DisplayVersion", Version);
        key.SetValue("DisplayIcon", AppExe(folder));
        key.SetValue("InstallLocation", folder);
        key.SetValue("UninstallString", $"\"{Uninstaller(folder)}\" --uninstall");
        key.SetValue("EstimatedSize", (int)(FolderSize(folder) / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    static void CreateLink(string path, string folder)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = AppExe(folder);
        link.WorkingDirectory = Path.Combine(folder, "app");
        link.Description = "Увеличение картинок нейросетью";
        link.Save();
    }

    static string? LinkTarget(string path)
    {
        if (!File.Exists(path)) return null;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        return shell.CreateShortcut(path).TargetPath;
    }

    // ---------- удаление ----------

    public static void Uninstall(string folder, IProgress<Status> progress)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Log.Write($"удаление из {folder}");
        if (!IsInstalled(folder)) throw new SetupError("В этой папке нет установленного Upscaler.");
        if (IsRunning(folder)) throw new SetupError("Upscaler сейчас открыт. Закройте его и повторите.");
        progress.Report(new(0, "Удаляю Upscaler", "", null));
        try
        {
            // ярлыки и запись другой копии программы не трогаем
            foreach (var link in new[] { StartMenuLink, DesktopLink })
                if (string.Equals(LinkTarget(link), AppExe(folder), StringComparison.OrdinalIgnoreCase)) File.Delete(link);
            using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
                if (string.Equals(key?.GetValue("InstallLocation") as string, folder, StringComparison.OrdinalIgnoreCase))
                    Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
            DeleteFolder(folder);
            if (Directory.Exists(folder)) throw new SetupError($"Часть файлов занята другой программой. Удалите папку вручную: {folder}");
            Log.Write("удаление завершено");
        }
        catch (Exception e)
        {
            Log.Write($"ошибка: {e}");
            throw;
        }
    }

    /// Файл запущенной программы удалить нельзя, поэтому это делает командная строка после выхода.
    public static void DeleteSelfLater() => Process.Start(new ProcessStartInfo("cmd.exe",
        $"/c ping -n 4 127.0.0.1 >nul & del /f /q \"{Environment.ProcessPath}\"") { CreateNoWindow = true, UseShellExecute = false });

    // ---------- файлы и диски ----------

    static void DeleteFolder(string folder)
    {
        for (int attempt = 0; attempt < 3 && Directory.Exists(folder); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                    if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(folder, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write($"не удаляется {folder}: {e.Message}");
                Thread.Sleep(500);
            }
        }
    }

    static long FolderSize(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Sum(f => { try { return f.Length; } catch (IOException) { return 0; } });
        }
        catch (IOException) { return 0; }  // uv как раз переносит файлы
    }

    public static string Size(long bytes) => bytes >= 1 << 30 ? $"{bytes / (double)(1 << 30):0.0} ГБ" : $"{bytes / (1 << 20)} МБ";

    public static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// true - жёсткий диск: библиотеки PyTorch читаются с него в несколько раз дольше, чем с SSD.
    public static bool IsHardDisk(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (root is null || root.Length < 2 || root[1] != ':') return false;
            using var volume = CreateFile($@"\\.\{root[..2]}", 0, FileShare.ReadWrite, 0, FileMode.Open, 0, 0);
            if (volume.IsInvalid) return false;
            var query = new PropertyQuery { PropertyId = 7 };  // StorageDeviceSeekPenaltyProperty
            return DeviceIoControl(volume, 0x2D1400, ref query, Marshal.SizeOf<PropertyQuery>(), out SeekPenalty answer,
                Marshal.SizeOf<SeekPenalty>(), out _, 0) && answer.Incurs != 0;
        }
        catch (Exception e) when (e is IOException or ArgumentException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyQuery { public int PropertyId, QueryType; public byte Additional; }

    [StructLayout(LayoutKind.Sequential)]
    struct SeekPenalty { public int Version, Size; public byte Incurs; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, int access, FileShare share, nint security, FileMode mode, int flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle device, int code, ref PropertyQuery input, int inputSize,
        out SeekPenalty output, int outputSize, out int returned, nint overlapped);
}
