using System.Diagnostics;
using System.IO;
using System.Windows;

namespace UpscalerSetup;

/// Запуск без параметров - окно установки.
///   --uninstall [--dir папка]              окно удаления
///   --silent [--dir папка] [--files-only]  установка без окна; код выхода 0 - успех, подробности в журнале
///   --silent --uninstall --dir папка       удаление без окна
///   --pack папка_проекта uv.exe папка_python результат   сборка установщика, см. build-setup.ps1
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        string? Value(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        bool uninstall = args.Contains("--uninstall");
        string? folder = Value("--dir");

        if (args.Length == 5 && args[0] == "--pack")
        {
            Finish(() => Payload.Pack(args[1], args[2], args[3], args[4]));
        }
        else if (args.Contains("--silent"))
        {
            var quiet = new Progress<Status>();
            if (uninstall) Finish(() => Installer.Uninstall(folder ?? throw new SetupError("Не указана папка: --dir"), quiet));
            else Finish(() => Task.Run(() => Installer.Install(folder ?? Installer.DefaultFolder(), desktop: true,
                shell: !args.Contains("--files-only"), quiet, CancellationToken.None)).GetAwaiter().GetResult());
        }
        else if (uninstall && folder is null)
        {
            // из своей папки программа удаления стереть её не может: работает её копия
            string copy = Path.Combine(Path.GetTempPath(), $"UpscalerUninstall-{Guid.NewGuid():N}.exe");
            File.Copy(Environment.ProcessPath!, copy);
            Process.Start(new ProcessStartInfo(copy) { ArgumentList = { "--uninstall", "--dir", AppContext.BaseDirectory } });
            Shutdown();
        }
        else
        {
            MainWindow = new MainWindow(uninstall ? folder : null);
            MainWindow.Show();
        }
    }

    void Finish(Action action)
    {
        try
        {
            action();
            Shutdown(0);
        }
        catch (Exception e)
        {
            Log.Write($"ошибка: {e}");
            Shutdown(1);
        }
    }
}
