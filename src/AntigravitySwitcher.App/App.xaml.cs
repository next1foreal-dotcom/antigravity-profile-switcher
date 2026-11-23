using System.IO;
using System.Threading;
using System.Windows;
using AntigravitySwitcher.App.Interop;

namespace AntigravitySwitcher.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                var logDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AntigravitySwitcher");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(
                    Path.Combine(logDir, "error.log"),
                    $"[{DateTime.Now:O}] {args.Exception}\n\n");
            }
            catch { }

            MessageBox.Show(
                args.Exception.Message,
                "Antigravity Switcher Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        string? screenshotPath = null;
        bool openAddModal = false;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--self-screenshot" && i + 1 < e.Args.Length)
                screenshotPath = e.Args[++i];
            else if (e.Args[i] == "--open-add-modal")
                openAddModal = true;
        }

        bool isSelfScreenshot = screenshotPath != null;
        if (!isSelfScreenshot)
        {
            var deskName = DwmInterop.GetCurrentDesktopSafeName();
            var mutexName = $"Local\\AntigravityAccountSwitcher_SingleInstance_{deskName}";
            var wakeName = $"Local\\AntigravityAccountSwitcher_Wake_{deskName}";

            _singleInstanceMutex = new Mutex(true, mutexName, out bool isNew);
            if (!isNew)
            {
                try
                {
                    using var existingWake = EventWaitHandle.OpenExisting(wakeName);
                    existingWake.Set();
                }
                catch { }
                Shutdown();
                return;
            }

            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, wakeName);
        }

        var window = new MainWindow(isSelfScreenshotMode: isSelfScreenshot);
        MainWindow = window;
        window.Show();

        if (_wakeEvent != null)
        {
            _wakeCts = new CancellationTokenSource();
            var token = _wakeCts.Token;
            var waitHandle = _wakeEvent;
            _ = Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    int signaled = WaitHandle.WaitAny(new WaitHandle[] { waitHandle, token.WaitHandle });
                    if (signaled == 0 && !token.IsCancellationRequested)
                    {
                        Dispatcher.Invoke(() => window.RestoreFromTray());
                    }
                    else
                    {
                        break;
                    }
                }
            }, token);
        }

        if (screenshotPath != null)
        {
            try
            {
                await window.CaptureWebViewScreenshotAsync(screenshotPath, openAddModal);
            }
            finally
            {
                window.CloseForSelfTest();
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wakeCts?.Cancel();
        _wakeCts?.Dispose();
        _wakeEvent?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
