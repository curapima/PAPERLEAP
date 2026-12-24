using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using PAPERLEAP.Online;
using RowParams = Android.Widget.LinearLayout.LayoutParams;

namespace Paperleap.Mobile;

public sealed partial class MainActivity
{
    private AlertDialog? _downloads;

    private async void ResumeOnline(BookEntry book)
    {
        if (book.ChapterId != null)
        {
            await Downloads.Ready;
            if (IsDestroyed || _reader != null || _opening != null || _online != null || _localTab) return;
            if (Downloads.Source(book.Source!) is { } source &&
                Downloads.Find(source, book.ComicId!, book.ChapterId) is { Complete: true } cached)
            {
                ReadOffline(cached.Info);
                return;
            }
        }
        ShowOnline(book, true);
    }

    private void ReadOffline(OfflineChapter info)
    {
        if (_reader != null || _opening != null || !Downloads.Matches(info))
        {
            EndChapterSwitch();
            return;
        }
        var group = Downloads.Store.Snapshot().Where(s => s.Complete && s.Info.Scope == info.Scope &&
            s.Info.Comic == info.Comic && s.Info.Chapter.Group == info.Chapter.Group)
            .Select(s => s.Info).OrderBy(c => c.Position).ToArray();
        int index = Array.FindIndex(group, c => c.Key == info.Key);
        if (index < 0)
        {
            EndChapterSwitch();
            return;
        }
        var entry = _shelf.Find(info.BookId) ?? new BookEntry(info.BookId, info.Title, info.Source, info.Comic);
        Read(entry with
        {
            ChapterId = info.Chapter.Id, ChapterTitle = info.Chapter.Title,
            Page = entry.ChapterId == info.Chapter.Id ? entry.Page : 0
        }, new OfflineBook(info), new ReadingOrder("章", group.Select(c => c.Chapter.Title).ToArray(),
            index, i => ReadOffline(group[i]), group.Select(c => c.Position).ToArray()));
    }

    internal async void QueueChapters(BookEntry entry, IComicSource source, OnlineChapter[] group, OnlineChapter? single)
    {
        var scope = AccountSettings.CacheScope(source);
        var items = group.Select((c, i) =>
            new OfflineChapter(scope, source.Id, entry.ComicId!, entry.Title, c, i, []))
            .Where(c => single == null || c.Chapter == single).ToArray();
        await QueueAsync(items);
        if (!IsDestroyed) DownloadCenter(entry.Id);
    }

    private async Task QueueAsync(IEnumerable<OfflineChapter> chapters)
    {
        try { await Downloads.EnqueueAsync(this, chapters); }
        catch (Exception)
        {
            if (!IsDestroyed) Error("无法启动下载，请检查可用空间或回到前台重试。");
        }
    }

    internal async void DownloadCenter(string? bookId = null)
    {
        await Downloads.Ready;
        if (IsDestroyed || IsFinishing || _downloads != null) return;
        var view = Column();
        view.SetPadding(Dp(20), Dp(16), Dp(20), Dp(16));

        var top = Row();
        var heading = Label(bookId == null ? "离线下载" : "本书下载", 18, PaperTheme.PrimaryText, true);
        top.AddView(heading, Weighted(Wrap));
        var closeBtn = OutlinedButton("关闭", () => _downloads?.Dismiss(), size: 12.5f);
        closeBtn.SetPadding(Dp(12), 0, Dp(12), 0);
        top.AddView(closeBtn, Wrap, Dp(34));
        view.AddView(top, Fill, Wrap);

        var summary = Label("", 12.5f, PaperTheme.SecondaryText);
        summary.SetPadding(0, Dp(8), 0, Dp(12));
        view.AddView(summary, Fill, Wrap);
        view.AddView(PaperTheme.Hairline(this), new RowParams(Fill, Math.Max(1, Dp(1))));

        var list = new ListView(this)
        {
            Divider = new ColorDrawable(PaperTheme.SubtleBorder),
            DividerHeight = Math.Max(1, Dp(1)),
            VerticalScrollBarEnabled = false
        };
        list.Selector = new ColorDrawable(Color.Transparent);
        var adapter = new DownloadAdapter(this);
        list.Adapter = adapter;
        list.ItemClick += (_, args) =>
        {
            if (args.Position < adapter.Count) Manage(adapter[args.Position]);
        };
        view.AddView(list, new RowParams(Fill, 0, 1));

        var controls = Row();
        controls.SetPadding(0, Dp(12), 0, 0);
        var pause = OutlinedButton("暂停全部", () => Downloads.Pause(bookId: bookId), size: 13f);
        var resume = PrimaryButton("全部续传", () =>
            _ = QueueAsync(adapter.Items.Where(s => !s.Complete).Select(s => s.Info)), size: 13f);
        controls.AddView(pause, Weighted(Dp(40)));
        controls.AddView(new Space(this), Dp(8), 1);
        controls.AddView(resume, Weighted(Dp(40)));
        view.AddView(controls, Fill, Wrap);

        var dialog = _downloads = new AlertDialog.Builder(this).SetView(view)!.Create()!;
        dialog.DismissEvent += (_, _) =>
        {
            Downloads.Changed -= Refresh;
            _downloads = null;
        };
        Downloads.Changed += Refresh;
        Refresh();
        dialog.Show();
        dialog.Window?.SetLayout(Fill, (int)(_root.Height * .82));

        void Refresh()
        {
            adapter.Items = Downloads.Store.Snapshot().Where(s => bookId == null || s.Info.BookId == bookId)
                .OrderBy(s => s.Info.Title).ThenBy(s => s.Info.Chapter.Group).ThenBy(s => s.Info.Position).ToArray();
            var items = adapter.Items;
            summary.Text = items.Length == 0 ? "还没有下载。到在线章节目录，长按章节下载，或选择整组下载。" :
                $"完成 {items.Count(s => s.Complete)} / {items.Length} 章 · {items.Sum(s => s.Bytes) / 1048576d:F1} MB\n点选章节阅读或管理，删除不会清除进度。";
            controls.Visibility = items.Any(s => !s.Complete) ? ViewStates.Visible : ViewStates.Gone;
            pause.Enabled = items.Any(s => Downloads.Busy(s.Info.Key));
            resume.Enabled = items.Any(s => !s.Complete && !Downloads.Busy(s.Info.Key) && Downloads.Matches(s.Info));
            pause.Alpha = pause.Enabled ? 1 : .42f;
            resume.Alpha = resume.Enabled ? 1 : .42f;
            adapter.NotifyDataSetChanged();
        }

        void Manage(DownloadState state)
        {
            var info = state.Info;
            var actions = new AlertDialog.Builder(this).SetTitle(info.Chapter.Title)!.SetMessage(info.Title)!;
            if (Downloads.Busy(info.Key))
                actions.SetPositiveButton("暂停下载", (_, _) => Downloads.Pause(info.Key));
            else
            {
                if (Downloads.Matches(info))
                {
                    if (state.Complete) actions.SetPositiveButton("离线阅读", (_, _) =>
                    {
                        _downloads?.Dismiss();
                        ReadOffline(info);
                    });
                    else actions.SetPositiveButton("继续下载", (_, _) => _ = QueueAsync([info]));
                }
                actions.SetNegativeButton("删除下载", (_, _) =>
                    new AlertDialog.Builder(this).SetTitle("删除此章的离线文件？")!
                        .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("删除", async (_, _) =>
                        {
                            try { await Downloads.RemoveAsync(info); }
                            catch (Exception) { if (!IsDestroyed) Error("删除失败，请稍后重试。"); }
                        })!.Show());
            }
            actions.SetNeutralButton("取消", (_, _) => { })!.Show();
        }
    }

    private sealed class DownloadAdapter(MainActivity owner) : BaseAdapter<DownloadState>
    {
        public DownloadState[] Items { get; set; } = [];
        public override int Count => Items.Length;
        public override DownloadState this[int position] => Items[position];
        public override long GetItemId(int position) => position;

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var view = convertView as LinearLayout;
            if (view == null)
            {
                view = owner.Column();
                view.SetPadding(0, owner.Dp(12), 0, owner.Dp(12));
                var title = owner.Label("", 14, PaperTheme.PrimaryText, true);
                title.SetMaxLines(2);
                title.Ellipsize = TextUtils.TruncateAt.End;
                view.AddView(title);
                var sub = owner.Label("", 12, PaperTheme.SecondaryText);
                sub.SetPadding(0, owner.Dp(4), 0, owner.Dp(8));
                view.AddView(sub);
                view.AddView(PaperTheme.SlimProgress(owner), Fill, owner.Dp(3));
            }
            var state = this[position];
            var c = state.Info;
            ((TextView)view.GetChildAt(0)!).Text = $"{c.Title} · {c.Chapter.Title}";
            var progress = (ProgressBar)view.GetChildAt(2)!;
            progress.Max = Math.Max(1, c.Pages.Length);
            progress.Progress = state.Saved;
            var error = Downloads.Error(c.Key);
            var mismatched = !Downloads.Matches(c);
            var status = mismatched ? "请切回下载时的账号和线路" :
                state.Complete ? "已下载" : Downloads.Busy(c.Key) ? "下载中" : error ?? "已暂停";
            var subLabel = (TextView)view.GetChildAt(1)!;
            subLabel.SetTextColor(mismatched || error != null ? PaperTheme.Danger : PaperTheme.SecondaryText);
            subLabel.Text = $"{Downloads.Source(c.Source)?.Name} · {status} · {state.Saved} / {c.Pages.Length} 页";
            return view;
        }
    }
}
