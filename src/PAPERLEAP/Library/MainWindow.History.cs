using System.Windows;
using System.Windows.Threading;

namespace PAPERLEAP;

public partial class MainWindow
{
    private readonly Library.ReadingHistoryStore _readingHistory = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PAPERLEAP", "reading-history.json"));
    private readonly DispatcherTimer _historySaveTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private string? _localBookPath;

    private void RecordLocalProgress()
    {
        if (_localBookPath is null || _suppressProgress || _onlineSelection is not null || !_viewModel.HasDocument) return;
        _readingHistory.Record(_localBookPath, _viewModel.CurrentPage, _viewModel.PageCount);
        _historySaveTimer.Stop();
        _historySaveTimer.Start();
    }

    private void SaveLocalHistory()
    {
        _historySaveTimer.Stop();
        try { _readingHistory.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _viewModel.ReportStatus("本地阅读进度保存失败：" + e.Message);
        }
    }

    private async Task SaveLocalHistoryAsync()
    {
        _historySaveTimer.Stop();
        try { await _readingHistory.SaveAsync(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _viewModel.ReportStatus("本地阅读进度保存失败：" + e.Message);
        }
    }
}
