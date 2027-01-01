using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Microsoft.Win32;

namespace UpscalerSetup;

/// Одно окно на всё: выбор папки, ход работы, итог. removing - папка, из которой программу удаляют.
public partial class MainWindow : Window
{
    enum Page { Welcome, Working, Done, Failed, ConfirmRemove, Removed }

    readonly string? removing;
    Page page;
    string folder = "";
    CancellationTokenSource? cancel;
    bool closing;  // окно закрыли во время установки: закроется, когда отмена завершится

    public MainWindow(string? removing)
    {
        this.removing = removing is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(removing));
        InitializeComponent();
        // в значке несколько размеров, нужен самый большой
        Logo.Source = BitmapDecoder.Create(new Uri("pack://application:,,,/app.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
            .Frames.MaxBy(f => f.PixelWidth);
        TaskbarItemInfo = new TaskbarItemInfo();
        if (removing is null)
        {
            FolderBox.Text = Installer.DefaultFolder();
            Show(Page.Welcome);
        }
        else
        {
            Title = "Удаление Upscaler";
            Show(Page.ConfirmRemove);
        }
    }

    void Show(Page next, string? error = null)
    {
        page = next;
        WelcomePage.Visibility = next == Page.Welcome ? Visibility.Visible : Visibility.Collapsed;
        ProgressPage.Visibility = next == Page.Working ? Visibility.Visible : Visibility.Collapsed;
        MessagePage.Visibility = next is Page.Welcome or Page.Working ? Visibility.Collapsed : Visibility.Visible;
        TaskbarItemInfo.ProgressState = next == Page.Failed ? TaskbarItemProgressState.Error : TaskbarItemProgressState.None;
        FooterNote.Text = "";
        MainButton.IsEnabled = SecondButton.IsEnabled = true;
        SecondButton.Visibility = Visibility.Visible;
        MainButton.Visibility = Visibility.Visible;
        switch (next)
        {
            case Page.Welcome:
                SecondButton.Visibility = Visibility.Collapsed;
                FooterNote.Text = "Понадобится интернет: скачается около 3 ГБ";
                UpdateFolder();
                break;
            case Page.Working:
                MainButton.Visibility = Visibility.Collapsed;
                SecondButton.Content = "Отмена";
                SecondButton.Visibility = removing is null ? Visibility.Visible : Visibility.Collapsed;
                break;
            case Page.Done:
                MessageTitle.Text = "Upscaler установлен";
                MessageText.Text = "Ярлык лежит в меню «Пуск». Удалить программу можно в «Параметры → Приложения».";
                MainButton.Content = "Запустить";
                SecondButton.Content = "Закрыть";
                break;
            case Page.Failed:
                MessageTitle.Text = removing is null ? "Установить не получилось" : "Удалить не получилось";
                MessageText.Text = $"{error}\n\nПодробности: {Log.FilePath}";
                MainButton.Content = "Повторить";
                SecondButton.Content = "Закрыть";
                break;
            case Page.ConfirmRemove:
                MessageTitle.Text = "Удалить Upscaler?";
                MessageText.Text = $"Папка {removing} будет удалена целиком: программа, модели, в том числе добавленные вами, и настройки.\n\n" +
                                   "Обработанные картинки останутся на месте.";
                MainButton.Content = "Удалить";
                SecondButton.Content = "Отмена";
                break;
            case Page.Removed:
                MessageTitle.Text = "Upscaler удалён";
                MessageText.Text = "";
                MainButton.Content = "Закрыть";
                SecondButton.Visibility = Visibility.Collapsed;
                break;
        }
        MainButton.Focus();
    }

    // ---------- выбор папки ----------

    void OnFolderChanged(object sender, TextChangedEventArgs e)
    {
        if (page == Page.Welcome && MainButton is not null) UpdateFolder();
    }

    void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Папка для Upscaler" };
        if (dialog.ShowDialog(this) != true) return;
        string chosen = dialog.FolderName;
        // в папке с чужими файлами ставим в подпапку: при удалении папка программы стирается целиком
        FolderBox.Text = Installer.IsEmpty(chosen) || Installer.IsInstalled(chosen) ? chosen : Path.Combine(chosen, Installer.Name);
    }

    void UpdateFolder()
    {
        string? problem = null, warning = null;
        bool update = false;
        try
        {
            folder = FolderBox.Text.Trim();
            if (!Path.IsPathFullyQualified(folder)) problem = "Укажите папку полностью, например C:\\Programs\\Upscaler";
            else
            {
                folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                update = Installer.IsInstalled(folder);
                if (!update && !Installer.IsEmpty(folder)) problem = "В этой папке лежат другие файлы. Выберите пустую папку";
                else if (Installer.FreeSpace(folder) is not { } free) problem = "Такого диска нет";
                else
                {
                    SpaceText.Text = update ? "Здесь уже стоит Upscaler. Настройки и свои модели сохранятся"
                        : $"Нужно {Installer.Size(Installer.NeededBytes)}, свободно {Installer.Size(free)}";
                    if (!update && free < Installer.NeededBytes) problem = $"На диске мало места: нужно {Installer.Size(Installer.NeededBytes)}, свободно {Installer.Size(free)}";
                    else if (Installer.IsHardDisk(folder)) warning = "Это жёсткий диск. С него нейросеть запускается в несколько раз дольше: лучше выбрать SSD.";
                }
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            problem = "Такую папку создать нельзя";
        }
        if (problem is not null) SpaceText.Text = "";
        WarningText.Text = problem ?? warning ?? "";
        Warning.Visibility = WarningText.Text == "" ? Visibility.Collapsed : Visibility.Visible;
        MainButton.Content = update ? "Обновить" : "Установить";
        MainButton.IsEnabled = problem is null;
    }

    // ---------- кнопки ----------

    async void OnMain(object sender, RoutedEventArgs e)
    {
        switch (page)
        {
            case Page.Welcome:
                await Work();
                break;
            case Page.Failed when removing is null:
                Show(Page.Welcome);
                break;
            case Page.ConfirmRemove or Page.Failed:
                await Work();
                break;
            case Page.Done:
                Process.Start(new ProcessStartInfo(Installer.AppExe(folder)) { WorkingDirectory = Path.GetDirectoryName(Installer.AppExe(folder)) });
                Close();
                break;
            case Page.Removed:
                Close();
                break;
        }
    }

    void OnSecond(object sender, RoutedEventArgs e)
    {
        if (page != Page.Working) Close();
        else if (cancel is { IsCancellationRequested: false })
        {
            cancel.Cancel();
            SecondButton.IsEnabled = false;
            DetailText.Text = "Отменяю…";
        }
    }

    async Task Work()
    {
        Show(Page.Working);
        OnStatus(new(removing is null ? 1 : 0, removing is null ? "Копирую программу" : "Удаляю Upscaler", "", null));
        var progress = new Progress<Status>(OnStatus);
        cancel = new CancellationTokenSource();
        try
        {
            if (removing is null)
            {
                await Installer.Install(folder, DesktopBox.IsChecked == true, shell: true, progress, cancel.Token);
                Show(Page.Done);
            }
            else
            {
                await Task.Run(() => Installer.Uninstall(removing, progress));
                Show(Page.Removed);
            }
            Flash();
        }
        catch (OperationCanceledException)
        {
            Show(Page.Welcome);
        }
        catch (Exception e)
        {
            Show(Page.Failed, e is SetupError ? e.Message : "Что-то пошло не так.");
            Flash();
        }
        finally
        {
            cancel = null;
        }
        if (closing) Close();
    }

    void OnStatus(Status status)
    {
        if (page != Page.Working || cancel is { IsCancellationRequested: true }) return;
        StepText.Text = status.Step > 0 ? $"Шаг {status.Step} из {Installer.Steps}" : "";
        StageText.Text = status.Stage;
        DetailText.Text = status.Detail;
        Bar.IsIndeterminate = status.Fraction is null;
        Bar.Value = status.Fraction ?? 0;
        TaskbarItemInfo.ProgressState = status.Fraction is null ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
        TaskbarItemInfo.ProgressValue = status.Fraction ?? 0;
    }

    /// Установка идёт минуты, окно могли свернуть: кнопка на панели задач мигает.
    void Flash()
    {
        if (!IsActive) FlashWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle, true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool FlashWindow(nint window, bool invert);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (page == Page.Working)
        {
            e.Cancel = true;  // сначала отмена: она останавливает скачивание и убирает начатое
            if (removing is null)
            {
                closing = true;
                OnSecond(this, new RoutedEventArgs());
            }
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (removing is not null) Installer.DeleteSelfLater();
        base.OnClosed(e);
    }
}
