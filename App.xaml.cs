using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace W1sleyEdition;

public partial class App : System.Windows.Application
{
    public const string SingleInstanceMutexName = "W1SLEYEdition.SingleInstance";
    public const string UpdaterRunningMutexName = "W1SLEYEdition.UpdaterRunning";

    private Mutex? _singleInstanceMutex;
    public bool HadCompletedSetupAtLaunch { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        HadCompletedSetupAtLaunch = File.Exists(AppPaths.SetupCompletedPath);
        AppPaths.EnsureCreated();
        if (e.Args.Any(arg => arg.Equals("--recover-safe", StringComparison.OrdinalIgnoreCase)))
        {
            base.OnStartup(e);
            var recovered = Task.Run(() => new PowerModeService(new ActionLogger()).RecoverSafeModeAsync()).GetAwaiter().GetResult();
            Shutdown(recovered ? 0 : 3);
            return;
        }
        if (e.Args.Any(arg => arg.Equals("--test-safe-recovery-task", StringComparison.OrdinalIgnoreCase)))
        {
            base.OnStartup(e);
            var result = Task.Run(() => new PowerModeService(new ActionLogger()).TestSafeRecoveryTaskAsync()).GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(AppPaths.LogsDirectory, "safe-recovery-task-test.txt"),
                $"{DateTimeOffset.Now:O}|{result.Success}|{result.Detail}");
            Shutdown(result.Success ? 0 : 4);
            return;
        }
        if (e.Args.Any(arg => arg.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            base.OnStartup(e);
            try
            {
                Task.Run(SelfTestService.RunAsync).GetAwaiter().GetResult();
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(AppPaths.LogsDirectory, "self-test-error.txt"), ex.ToString());
                Shutdown(2);
            }
            return;
        }

        if (IsUpdaterRunning())
        {
            AppDialogWindow.Show(null,
                "W1SLEY Edition şu anda güncelleniyor.\n\nKurulum tamamlandığında uygulama otomatik olarak yeniden açılacaktır.",
                "W1SLEY Edition Güncelleme",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            try { createdNew = _singleInstanceMutex.WaitOne(2000, false); }
            catch (AbandonedMutexException) { createdNew = true; }
        }
        if (!createdNew)
        {
            AppDialogWindow.Show(null, "W1SLEY Edition zaten çalışıyor.", "W1SLEY Edition", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += App_DispatcherUnhandledException;
        base.OnStartup(e);
        var showSetup = e.Args.Any(arg => arg.Equals("--setup", StringComparison.OrdinalIgnoreCase)) ||
                        !File.Exists(AppPaths.SetupCompletedPath);
        if (showSetup)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var setupWindow = new SetupWindow();
            if (setupWindow.ShowDialog() != true)
            {
                Shutdown();
                return;
            }
        }

        MainWindow = new MainWindow();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
        base.OnExit(e);
    }

    public static bool IsUpdaterRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(UpdaterRunningMutexName, out var updaterMutex))
                return false;

            using (updaterMutex)
            {
                bool acquired;
                try { acquired = updaterMutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }

                if (!acquired) return true;
                try { updaterMutex.ReleaseMutex(); } catch { }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            AppPaths.EnsureCreated();
            File.AppendAllText(Path.Combine(AppPaths.LogsDirectory, "ui-errors.log"), $"[{DateTimeOffset.Now:O}] {e.Exception}\r\n\r\n");
        }
        catch { }
        AppDialogWindow.Show(null, "Arayüz işlemi tamamlanamadı fakat W1SLEY Edition açık tutuldu. Ayrıntı hata günlüğüne yazıldı.", "W1SLEY Edition", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
