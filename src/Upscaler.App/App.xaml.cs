using Microsoft.UI.Xaml;

namespace UpscalerApp;

public partial class App : Application
{
    Window? window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!SingleInstance.Claim(Environment.GetCommandLineArgs().Skip(1))) Environment.Exit(0);
        window = new MainWindow();
        window.Activate();
    }

    /// Папка проекта: окно лежит в её подпапке app.
    public static string Root { get; } =
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!;

    public static string LogPath => Path.Combine(Root, "upscaler.log");

    public static void Log(Exception e)
    {
        try
        {
            // лог одновременно держит открытым Python
            using var file = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            file.Write(System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} WINDOW {e}\n"));
        }
        catch (IOException) { }
    }
}
