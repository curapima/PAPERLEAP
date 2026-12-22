using Android.Content;
using Uri = Android.Net.Uri;

namespace Paperleap.Mobile;

public sealed partial class MainActivity
{
    private static readonly Version CurrentVersion =
        new(typeof(MainActivity).Assembly.GetName().Version!.ToString(3));

    private void Help()
    {
        new AlertDialog.Builder(this).SetTitle($"PAPERLEAP  {CurrentVersion}")!
            .SetItems(["阅读与操作", "重看手势指南", "离线下载", "检查安卓更新", "第三方许可"], (_, e) =>
            {
                switch (e.Which)
                {
                    case 0:
                        new AlertDialog.Builder(this).SetTitle("阅读与操作")!
                            .SetMessage("点两侧或横扫翻页，点中央收起工具栏。双击中央或双指缩放，放大后拖动。点页码跳转，设置里可开启音量键翻页。\n\n在本地书库添加总目录，按文件夹浏览分卷。长按书架封面管理进度。在线目录长按单章下载。\n\n手柄 LB、RB 翻页，扳机缩放，摇杆平移，X 打开目录，Y 打开设置，B 返回。")!
                            .SetPositiveButton("知道了", (_, _) => { })!.Show();
                        break;
                    case 1: ShowShelf(); OpenEntry(BookEntry.Guide); break;
                    case 2: DownloadCenter(); break;
                    case 3: ShowUpdates(); break;
                    case 4: ShowNotices(); break;
                }
            })!.Show();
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
