using System.IO;
using System.Threading;
using System.Windows;
using AntigravitySwitcher.App.Interop;
using AntigravitySwitcher.Core.Services;

namespace AntigravitySwitcher.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            LogError(args.Exception);

            HostStrings strings;
            try
            {
                strings = (MainWindow as MainWindow)?.Strings ?? HostStrings.English;
            }
            catch
            {
                strings = HostStrings.English;
            }

            string title;
            try
            {
                title = (MainWindow as MainWindow)?.Strings.ErrorDialogTitle
                    ?? Core.Services.HostStrings.English.ErrorDialogTitle;
            }
            catch
            {
                title = Core.Services.HostStrings.English.ErrorDialogTitle;
            }

            string message;
            try
            {
                // Exception text can carry a vault path (= the account e-mail); mask it in privacy mode.
                message = (MainWindow as MainWindow)?.MaskForDisplay(args.Exception.Message) ?? args.Exception.Message;
            }
            catch
            {
                message = args.Exception.Message;
            }

            // Localized sentence around the (masked, untranslatable) .NET detail (AGS-2-CR1 #10).
            MessageBox.Show(
                strings.ErrorDialogBody(message),
                title,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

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

        var window = new MainWindow();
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
    }

    /// <summary>Appends the full exception to %LOCALAPPDATA%\AntigravitySwitcher\error.log; never throws.</summary>
    internal static void LogError(Exception ex)
    {
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AntigravitySwitcher");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "error.log"), $"[{DateTime.Now:O}] {ex}\n\n");
        }
        catch { }
    }

    /// <summary>Appends one short line (no exception, no payload) to the same log; never throws.</summary>
    internal static void LogNote(string line)
    {
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AntigravitySwitcher");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "error.log"), $"[{DateTime.Now:O}] {line}\n");
        }
        catch { }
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
