using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UpscalerApp;

/// Связь с Windows: прогресс на панели задач, запрет сна, привлечение внимания.
public class Shell(nint window)
{
    readonly ITaskbarList3? taskbar = CreateTaskbar();

    static ITaskbarList3? CreateTaskbar()
    {
        try
        {
            var list = (ITaskbarList3)new TaskbarList();
            list.HrInit();
            return list;
        }
        catch (Exception e) when (e is COMException or InvalidCastException) { App.Log(e); return null; }
    }

    /// Пока идёт работа, компьютер не засыпает сам. Экран гаснуть может. Вызывать из потока окна.
    public void SetBusy(bool busy)
    {
        SetThreadExecutionState(busy ? Continuous | SystemRequired : Continuous);
        Try(t => t.SetProgressState(window, busy ? Indeterminate : NoProgress));
    }

    public void SetProgress(double part) => Try(t => t.SetProgressValue(window, (ulong)(Math.Clamp(part, 0, 1) * 1000), 1000));

    /// Кнопка на панели задач мигает, пока окно не откроют. Если оно и так на переднем плане, ничего не происходит.
    public void Flash()
    {
        if (GetForegroundWindow() == window) return;
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = FlashAll | FlashUntilForeground, Count = uint.MaxValue };
        FlashWindowEx(ref info);
    }

    public void BringToFront()
    {
        if (IsIconic(window)) ShowWindow(window, Restore);
        SetForegroundWindow(window);
    }

    void Try(Action<ITaskbarList3> action)
    {
        if (taskbar is null) return;
        try { action(taskbar); }
        catch (COMException) { }  // Проводник перезапускается; прогресс не критичен
    }

    const uint Continuous = 0x80000000, SystemRequired = 1, FlashAll = 3, FlashUntilForeground = 12;
    const int NoProgress = 0, Indeterminate = 1, Restore = 9;

    [StructLayout(LayoutKind.Sequential)]
    struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }

    [DllImport("kernel32")] static extern uint SetThreadExecutionState(uint flags);
    [DllImport("user32")] static extern bool FlashWindowEx(ref FlashInfo info);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern bool IsIconic(nint window);
    [DllImport("user32")] static extern bool ShowWindow(nint window, int command);

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    class TaskbarList;

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        void HrInit();
        void AddTab(nint window);
        void DeleteTab(nint window);
        void ActivateTab(nint window);
        void SetActiveAlt(nint window);
        void MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(nint window, ulong done, ulong total);
        void SetProgressState(nint window, int state);
    }
}

/// Одна копия программы: повторный запуск передаёт свои файлы уже открытому окну.
public static class SingleInstance
{
    // у копий программы в разных папках своё окно
    static readonly string Name = "Upscaler-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(App.Root.ToLowerInvariant())))[..16];
    static Mutex? mutex;

    /// true - окно ещё не открыто, продолжаем запуск. false - файлы переданы открытому окну.
    public static bool Claim(IEnumerable<string> paths)
    {
        var message = JsonSerializer.SerializeToUtf8Bytes(paths.Select(Path.GetFullPath));
        for (int attempt = 0; attempt < 20; attempt++)
        {
            mutex = new Mutex(false, Name, out bool first);
            if (first) return true;
            mutex.Dispose();
            try
            {
                using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(500);
                AllowSetForegroundWindow(-1);  // иначе Windows не даст открытому окну выйти вперёд
                pipe.Write(message);
                return false;
            }
            // окно ещё запускается, занято другой копией или как раз закрывается
            catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { }
        }
        return true;
    }

    /// Принимает файлы от повторных запусков. received вызывается не в потоке окна.
    public static async Task Listen(Action<string[]> received)
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                received(await JsonSerializer.DeserializeAsync<string[]>(pipe) ?? []);
            }
            catch (Exception e)
            {
                App.Log(e);
                await Task.Delay(1000);
            }
        }
    }

    [DllImport("user32")] static extern bool AllowSetForegroundWindow(int process);
}
