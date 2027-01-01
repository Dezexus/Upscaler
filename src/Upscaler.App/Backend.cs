using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace UpscalerApp;

/// Скрытый процесс Python с нейросетью. События приходят в потоке окна.
public class Backend(DispatcherQueue ui)
{
    Process? process;
    bool closing;

    public event Action<JsonElement>? Received;
    public event Action? Died;

    /// Запускает процесс; после Died можно вызвать снова.
    public void Start()
    {
        var info = new ProcessStartInfo(Path.Combine(App.Root, "venv", "Scripts", "python.exe"), "-m upscaler.server")
        {
            WorkingDirectory = App.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        try { process = Process.Start(info)!; }
        catch (Exception e)
        {
            App.Log(e);
            ui.TryEnqueue(() => Died?.Invoke());
            return;
        }
        var started = process;
        Task.Run(() => ReadLoop(started));
    }

    async Task ReadLoop(Process started)
    {
        try
        {
            while (await started.StandardOutput.ReadLineAsync() is { } line)
            {
                var message = JsonDocument.Parse(line).RootElement;
                ui.TryEnqueue(() => Received?.Invoke(message));
            }
        }
        catch (Exception e) { App.Log(e); }
        if (!closing) ui.TryEnqueue(() => Died?.Invoke());
    }

    public void Send(object command)
    {
        try
        {
            process?.StandardInput.WriteLine(JsonSerializer.Serialize(command));
            process?.StandardInput.Flush();
        }
        catch (IOException e) { App.Log(e); }  // процесс умер, об этом скажет Died
    }

    /// Python увидит конец ввода, прервёт работу, уберёт временный файл и завершится сам.
    public void Close()
    {
        closing = true;
        try { process?.StandardInput.Close(); }
        catch (IOException) { }
    }
}
