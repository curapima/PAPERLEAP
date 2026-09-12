using System.Windows;
using PAPERLEAP.Rendering.Pdfium;

namespace PAPERLEAP;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            await Task.Run(() => Domain.UserDataMigration.Migrate(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
            MainWindow = new MainWindow();
            MainWindow.Show();
        }
        catch (Exception exception)
        {
            MessageBox.Show($"无法初始化 PAPERLEAP 数据目录。旧版数据仍然保留，请检查磁盘空间和目录权限后重试。\n\n{exception.Message}",
                "PAPERLEAP", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        PdfiumRuntime.Shutdown();
        base.OnExit(e);
    }
}
