using System.Windows;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker;

public partial class App : Application
{
    private Mutex? _instance;
    private bool _ownsInstance;
    private ThemeService? _themes;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new Mutex(initiallyOwned: true, @"Local\Tf2MvmTracker", out _ownsInstance);
        var minimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (!_ownsInstance)
        {
            if (!minimized)
                MessageBox.Show("记录器已运行，可从任务栏通知区域打开。", "TF2 MvM 队友记录器");
            Shutdown();
            return;
        }

        try
        {
            var dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Tf2MvmTracker");
            Directory.CreateDirectory(dataDirectory);
            var config = new ConfigStore(dataDirectory);
            var storage = new StorageService(Path.Combine(dataDirectory, "teammates.db"));
            _themes = new ThemeService(this);
            var window = new MainWindow(config, storage, _themes);
            MainWindow = window;
            window.Start(minimized);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            MessageBox.Show($"无法打开本地数据目录。\n{ex.Message}", "TF2 MvM 队友记录器",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _themes?.Dispose();
        if (_ownsInstance)
            _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
