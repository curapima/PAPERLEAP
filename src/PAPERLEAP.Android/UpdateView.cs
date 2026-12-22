using Android.Content;
using Android.Graphics;
using Android.Provider;
using Android.Views;
using Uri = Android.Net.Uri;

namespace Paperleap.Mobile;

public sealed partial class MainActivity
{
    private const int AllowUpdateInstall = 4;
    private TextView _updateButton = null!;
    private AlertDialog? _updateDialog;
    private CancellationTokenSource? _updateRequest;
    private AndroidRelease? _available;
    private bool _updateReady;
    private int _updatePercent;
    private string? _updateProblem;
    private Action? _refreshUpdate;
    private bool AutoCheckUpdates => _preferences.GetBoolean("autoCheckUpdates", true);

    private void ShowUpdates()
    {
        if (_updateDialog != null) return;
        var panel = Column();
        panel.SetPadding(Dp(22), Dp(20), Dp(22), Dp(12));
        panel.AddView(Label("安卓更新", 21, Ink, true), Fill, Wrap);
        panel.AddView(Label($"当前版本  {CurrentVersion}", 13, Muted), Fill, Dp(32));
        var title = Label("", 17, Rose, true);
        title.SetPadding(0, Dp(12), 0, Dp(6));
        panel.AddView(title, Fill, Wrap);
        var bar = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 100 };
        panel.AddView(bar, Fill, Dp(16));
        var detail = Label("", 14, Ink);
        detail.SetPadding(0, 0, 0, Dp(10));
        panel.AddView(detail, Fill, Wrap);
        var auto = new CheckBox(this) { Text = "启动时自动检查更新", Checked = AutoCheckUpdates };
        auto.SetTextColor(Muted);
        auto.CheckedChange += (_, _) => _preferences.Edit()!.PutBoolean("autoCheckUpdates", auto.Checked)!.Apply();
        panel.AddView(auto, Fill, Dp(48));
        var actions = Row();
        var secondary = Button("", () =>
        {
            if (_updateRequest != null) _updateRequest.Cancel();
            else _updateDialog?.Dismiss();
        }, Mist, Rose);
        var primary = Button("", () =>
        {
            if (_updateRequest != null) _updateDialog?.Dismiss();
            else if (_updateReady) InstallUpdate();
            else if (_available is { CanDownload: true } release) DownloadUpdate(release);
            else CheckForUpdate();
        }, Rose, Color.White);
        actions.AddView(secondary, Weighted(Dp(46)));
        actions.AddView(new Space(this), Dp(10), 1);
        actions.AddView(primary, Weighted(Dp(46)));
        panel.AddView(actions, Fill, Dp(60));
        var link = Button("查看发布页", () => OpenRelease(AndroidRelease.Releases), Color.Transparent, Rose);
        link.TextSize = 13;
        panel.AddView(link, Fill, Dp(42));
        var scroll = new ScrollView(this);
        scroll.AddView(panel, Fill, Wrap);
        var dialog = _updateDialog = new AlertDialog.Builder(this).SetView(scroll)!.Create()!;
        dialog.DismissEvent += (_, _) =>
        {
            _updateDialog = null;
            _refreshUpdate = null;
        };
        _refreshUpdate = () =>
        {
            bar.Visibility = _updateRequest != null ? ViewStates.Visible : ViewStates.Gone;
            bar.Indeterminate = _available == null;
            bar.Progress = _updatePercent;
            (title.Text, detail.Text, secondary.Text, primary.Text) = UpdateLabels();
        };
        if (_updateRequest == null && _available == null) CheckForUpdate();
        else _refreshUpdate();
        dialog.Show();
    }

    private (string Title, string Detail, string Secondary, string Primary) UpdateLabels()
    {
        if (_updateRequest != null)
        {
            if (_available == null) return ("正在检查更新…", "正在连接 GitHub Releases。", "取消", "后台检查");
            var title = _updatePercent == 100 ? "正在校验安装包…" : $"正在下载 {_available.Version}   {_updatePercent}%";
            return (title, "关闭面板后可以继续阅读。", "取消下载", "后台下载");
        }
        if (_updateProblem != null)
            return ("更新未完成", _updateProblem, "关闭", _available?.CanDownload == true ? "重新下载" : "重新检查");
        if (_available == null)
            return ("已是最新版本", "目前没有更新的安卓正式版。", "关闭", "重新检查");
        if (_updateReady)
        {
            var hint = PackageManager!.CanRequestPackageInstalls() ? "请在系统安装界面确认更新。"
                : "请在系统设置里允许 PAPERLEAP 安装应用，然后返回确认更新。";
            return ($"{_available.Version} 已就绪", $"校验通过。{hint}书架和阅读进度会保留。", "稍后", "安装更新");
        }
        string notes = _available.Notes;
        if (notes.Length > 320) notes = notes[..320] + "…";
        string size = $"安装包  {_available.Bytes / 1048576d:F1} MB";
        return ($"发现新版 {_available.Version}", notes.Length == 0 ? size : size + "\n\n" + notes, "稍后", "下载更新");
    }

    private async void CheckForUpdate()
    {
        if (_updateRequest != null) return;
        _available = null;
        _updateProblem = null;
        using var request = _updateRequest = new CancellationTokenSource();
        RefreshUpdate();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var context = ApplicationContext!;
            var (release, ready) = await Task.Run(async () =>
            {
                using var client = AndroidRelease.CreateClient();
                var latest = await AndroidRelease.CheckAsync(client, CurrentVersion, timeout.Token);
                var path = UpdateProvider.Apk(context);
                try
                {
                    if (latest != null && await latest.MatchesAsync(path, timeout.Token))
                    {
                        UpdateProvider.VerifyPackage(context, path, latest.Version);
                        return (latest, true);
                    }
                    File.Delete(path);
                }
                catch (IOException) { } // The system may have reclaimed the cached APK.
                catch (InvalidDataException) { } // Never reuse a package that fails validation.
                return (latest, false);
            });
            request.Token.ThrowIfCancellationRequested();
            _available = release;
            _updateReady = ready;
            if (release is { CanDownload: false }) _updateProblem = "发布页缺少有效的 SHA-256 校验值，请稍后重新检查。";
        }
        catch (Exception)
        {
            _updateProblem = request.IsCancellationRequested ? "已取消检查。" : "暂时无法连接 GitHub，请检查网络后重试。";
        }
        finally
        {
            _updateRequest = null;
            RefreshUpdate();
        }
    }

    private async void DownloadUpdate(AndroidRelease release)
    {
        using var request = _updateRequest = new CancellationTokenSource();
        _updatePercent = 0;
        _updateProblem = null;
        RefreshUpdate();
        var progress = new Progress<int>(percent =>
        {
            if (_updateRequest != request) return;
            _updatePercent = percent;
            RefreshUpdate();
        });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            var context = ApplicationContext!;
            await Task.Run(async () =>
            {
                using var client = AndroidRelease.CreateClient();
                await release.DownloadAsync(client, UpdateProvider.Apk(context), progress,
                    path => UpdateProvider.VerifyPackage(context, path, release.Version), timeout.Token);
            });
            _updateReady = !request.IsCancellationRequested;
        }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            if (ex is InvalidDataException)
            {
                _available = null;
                _updateProblem = "安装包校验失败，已停止安装。请重新检查更新。";
            }
            else _updateProblem = "下载未完成，请检查网络和存储空间后重试。";
        }
        finally
        {
            _updateRequest = null;
            RefreshUpdate();
        }
    }

    private void RefreshUpdate()
    {
        if (IsDestroyed || IsFinishing) return;
        _updateButton.Visibility = _available != null ? ViewStates.Visible : ViewStates.Gone;
        _updateButton.Text = _updateReady ? "安装" : _updateRequest == null ? "新版" : $"{_updatePercent}%";
        _refreshUpdate?.Invoke();
    }

    private void InstallUpdate()
    {
        try
        {
            if (!File.Exists(UpdateProvider.Apk(this)))
            {
                _updateReady = false;
                _updateProblem = "安装包已被系统清理，请重新下载。";
                RefreshUpdate();
                return;
            }
            if (!PackageManager!.CanRequestPackageInstalls())
            {
                StartActivityForResult(new Intent(Settings.ActionManageUnknownAppSources, Uri.Parse($"package:{PackageName}")),
                    AllowUpdateInstall);
                return;
            }
            var install = new Intent(Intent.ActionView);
            install.SetDataAndType(Uri.Parse(UpdateProvider.Address), UpdateProvider.Mime);
            install.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartActivity(install);
        }
        catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
        {
            Error("无法启动系统安装程序。请检查安装权限，或从发布页手动下载安装。");
        }
    }
}
