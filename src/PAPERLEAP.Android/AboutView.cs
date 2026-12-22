using Android.Content;
using Android.Net;
using Uri = Android.Net.Uri;

namespace Paperleap.Mobile;

public sealed partial class MainActivity
{
    private static readonly Version CurrentVersion =
        new(typeof(MainActivity).Assembly.GetName().Version!.ToString(3));
    private CancellationTokenSource? _checking;

    private void Help()
    {
        new AlertDialog.Builder(this).SetTitle($"PAPERLEAP  {CurrentVersion}")!
            .SetItems(["阅读与操作", "重看手势指南", "离线下载", "检查安卓更新", "第三方许可"], (_, e) =>
            {
                switch (e.Which)
                {
                    case 0:
                        new AlertDialog.Builder(this).SetTitle("阅读与操作")!
                            .SetMessage("点两侧或横扫翻页，点中央收起工具栏。双击或双指缩放，放大后拖动。点页码跳转，设置里可开启音量键翻页。\n\n在本地书库添加总目录，按文件夹浏览分卷。长按书架封面管理进度。在线目录长按单章下载。\n\n手柄 LB、RB 翻页，扳机缩放，摇杆平移，X 打开目录，Y 打开设置，B 返回。")!
                            .SetPositiveButton("知道了", (_, _) => { })!.Show();
                        break;
                    case 1: ShowShelf(); OpenEntry(BookEntry.Guide); break;
                    case 2: DownloadCenter(); break;
                    case 3: CheckForUpdate(); break;
                    case 4: ShowNotices(); break;
                }
            })!.Show();
    }

    private async void CheckForUpdate()
    {
        if (_checking != null) return;
        using var cancel = _checking = new CancellationTokenSource();
        var progress = new AlertDialog.Builder(this).SetTitle("正在检查安卓更新…")!
            .SetNegativeButton("取消", (_, _) => cancel.Cancel())!.Show()!;
        progress.CancelEvent += (_, _) => cancel.Cancel();
        try
        {
            var release = await Task.Run(() => AndroidRelease.CheckAsync(cancel.Token), cancel.Token);
            if (cancel.IsCancellationRequested) return;
            if (release == null) Message("尚未找到已发布的安卓安装包。");
            else if (release.Version <= CurrentVersion) Message($"当前版本 {CurrentVersion} 已是最新。");
            else
            {
                new AlertDialog.Builder(this).SetTitle($"发现新版 {release.Version}")!
                    .SetMessage($"当前版本 {CurrentVersion}。将在浏览器下载官方安装包（{release.Bytes / 1048576d:F1} MB），下载后请点开确认安装。")!
                    .SetNegativeButton("稍后", (_, _) => { })!
                    .SetPositiveButton("下载 APK", (_, _) => OpenRelease(release.Download))!.Show();
            }
        }
        catch (Exception)
        {
            if (!cancel.IsCancellationRequested) Message("暂时无法连接 GitHub，可稍后重试或查看发布页。");
        }
        finally
        {
            _checking = null;
            progress.Dismiss();
        }

        void Message(string message) => new AlertDialog.Builder(this).SetTitle("安卓更新")!.SetMessage(message)!
            .SetNegativeButton("查看发布页", (_, _) => OpenRelease(AndroidRelease.Releases))!
            .SetPositiveButton("知道了", (_, _) => { })!.Show();
    }

    private void OpenRelease(string url)
    {
        try { StartActivity(new Intent(Intent.ActionView, Uri.Parse(url))); }
        catch (ActivityNotFoundException) { Error("请安装浏览器以打开发布页。"); }
    }

    private void ShowNotices()
    {
        var files = new[] { "LICENSE.txt", "THIRD-PARTY-NOTICES.md", "SharpCompress.txt", "AngleSharp.txt",
            "LibTiff.NET.txt", "NTIRE2026_ESR.txt", "ONNXRuntime.txt", "ONNXRuntime-Notices.txt" };
        new AlertDialog.Builder(this).SetTitle("开源与许可")!.SetItems(files, async (_, e) =>
        {
            var name = files[e.Which];
            try
            {
                var text = await Task.Run(() =>
                {
                    using var reader = new StreamReader(Assets!.Open("licenses/" + name));
                    return reader.ReadToEnd();
                });
                if (IsDestroyed) return;
                new AlertDialog.Builder(this).SetTitle(name)!.SetMessage(text)!
                    .SetPositiveButton("关闭", (_, _) => { })!.Show();
            }
            catch (IOException) { if (!IsDestroyed) Error("无法读取许可文件。"); }
        })!.Show();
    }
}
