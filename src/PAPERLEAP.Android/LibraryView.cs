using System.Text.Json;
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Uri = Android.Net.Uri;
using RowParams = Android.Widget.LinearLayout.LayoutParams;

namespace Paperleap.Mobile;

public sealed partial class MainActivity
{
    private List<LibraryLocation> _libraries = [];
    private LibraryLocation? _route;
    private LibraryIndex? _directory;
    private LibrarySort _sort;
    private string _filter = "";
    private ListView? _listing;
    private CancellationTokenSource? _scan;
    private bool _localTab;
    private static readonly string[] SortNames = ["自然排序", "最近阅读", "名称倒序", "仅看未读"];

    private void LoadLibraries()
    {
        try
        {
            _libraries = JsonSerializer.Deserialize<List<LibraryLocation>>(
                _preferences.GetString("libraries", "[]")!) ?? [];
            _libraries.RemoveAll(r => r?.Path is not { Length: 1 } || string.IsNullOrWhiteSpace(r.Root));
        }
        catch (JsonException) { _libraries = []; }
        _sort = (LibrarySort)Math.Clamp(_preferences.GetInt("sort", 0), 0, SortNames.Length - 1);
    }

    private void SaveLibraries() =>
        _preferences.Edit()!.PutString("libraries", JsonSerializer.Serialize(_libraries))!.Apply();

    private void LeaveLibrary()
    {
        _scan?.Cancel();
        _scan = null;
        _listing = null;
        _localTab = false;
    }

    private void LibraryBack()
    {
        if (_route is null) ShowShelf();
        else if (_route.Path.Length == 1) ShowLibraries();
        else ShowLibraries(_route with { Path = _route.Path[..^1] });
    }

    private void ShowLibraries(LibraryLocation? route = null, int selection = 0)
    {
        LeaveLibrary();
        _online?.Close();
        _online = null;
        _covers?.Cancel();
        _covers?.Dispose();
        _covers = new CancellationTokenSource();
        _localTab = true;
        if (_route != route) _filter = "";
        _route = route;
        _directory = null;
        SelectTab(false);
        _content.RemoveAllViews();
        var body = Column();
        body.SetPadding(Dp(16), 0, Dp(16), 0);
        _content.AddView(body, Fill, Fill);
        var header = Row();
        body.AddView(header, Fill, Dp(60));
        if (route == null)
        {
            header.AddView(Label("本地书库", 22, Ink, true), Weighted(Fill));
            header.AddView(Button("＋ 添加书库", () => Pick(PickLibrary), Rose, Color.White), Dp(116), Dp(44));
            var intro = Label("选择漫画总目录，按文件夹浏览。读完一卷后继续翻页，即可打开下一卷。", 14, Muted);
            intro.SetPadding(Dp(2), Dp(8), Dp(2), Dp(18));
            body.AddView(intro, Fill, Wrap);
            var scroll = new ScrollView(this);
            var roots = Column();
            scroll.AddView(roots);
            body.AddView(scroll, Fill, Fill);
            foreach (var root in _libraries)
            {
                var tile = Row();
                tile.Background = Rounded(Mist, 18);
                tile.SetPadding(Dp(16), Dp(8), Dp(6), Dp(8));
                var icon = new ImageView(this);
                icon.SetImageResource(Resource.Drawable.folder);
                tile.AddView(icon, Dp(30), Dp(38));
                var name = Label(root.Path[0].Title, 16, Ink, true);
                name.SetPadding(Dp(12), 0, Dp(8), 0);
                name.SetMaxLines(2);
                name.Ellipsize = TextUtils.TruncateAt.End;
                tile.AddView(name, Weighted(Fill));
                tile.Focusable = true;
                tile.Click += (_, _) => ShowLibraries(root);
                tile.AddView(Button("移除", () => RemoveLibrary(root), Mist, Rose), Dp(62), Dp(46));
                roots.AddView(tile, new RowParams(Fill, Dp(80)) { BottomMargin = Dp(12) });
            }
            if (_libraries.Count == 0)
            {
                var empty = Column();
                empty.Background = Rounded(Blush, 22);
                empty.SetPadding(Dp(22), Dp(24), Dp(22), Dp(24));
                empty.AddView(Label("把整套漫画放进书库", 19, Ink, true), Fill, Dp(40));
                empty.AddView(Label("PDF、CBZ、ZIP、7Z 各自成卷。同一层的散图合成一本，按文件名自然排序。", 14, Ink));
                empty.AddView(Button("选择文件夹", () => Pick(PickLibrary), Color.White, Rose),
                    new RowParams(Dp(124), Dp(46)) { TopMargin = Dp(20) });
                roots.AddView(empty);
            }
            return;
        }

        header.AddView(Button("‹ 上级", LibraryBack, Mist, Rose), Dp(68), Dp(42));
        var crumbs = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        var path = Row();
        crumbs.AddView(path);
        for (int i = 0; i < route.Path.Length; i++)
        {
            int length = i + 1;
            var segment = Button((i == 0 ? "" : " ›  ") + route.Path[i].Title,
                () => ShowLibraries(route with { Path = route.Path[..length] }), Paper, Ink);
            segment.SetPadding(Dp(8), 0, Dp(6), 0);
            segment.SetSingleLine();
            path.AddView(segment, Wrap, Dp(46));
        }
        header.AddView(crumbs, Weighted(Fill));
        crumbs.Post(() => crumbs.ScrollTo(path.Width, 0));
        header.AddView(Button("刷新", () => ShowLibraries(route), Paper, Rose), Dp(54), Dp(44));
        var tools = Row();
        var query = new EditText(this)
        {
            Hint = "在当前目录中查找", TextSize = 14, Background = Rounded(Mist, 14),
            Text = _filter, ImeOptions = Android.Views.InputMethods.ImeAction.Done
        };
        query.SetSingleLine();
        query.SetTextColor(Ink);
        query.SetHintTextColor(Muted);
        query.SetPadding(Dp(14), 0, Dp(10), 0);
        tools.AddView(query, Weighted(Dp(44)));
        tools.AddView(new Space(this), Dp(10), 1);
        var sort = Button(SortNames[(int)_sort] + " ▾", () =>
            new AlertDialog.Builder(this).SetTitle("排序与筛选")!.SetItems(SortNames, (_, e) =>
            {
                _sort = (LibrarySort)e.Which;
                _preferences.Edit()!.PutInt("sort", e.Which)!.Apply();
                ShowLibraries(route);
            })!.Show(), Blush, Rose);
        tools.AddView(sort, Dp(110), Dp(44));
        body.AddView(tools, Fill, Dp(54));
        var status = Label("正在读取目录…", 13, Muted);
        body.AddView(status, Fill, Dp(40));
        var list = _listing = new ListView(this) { Divider = null, VerticalScrollBarEnabled = false };
        body.AddView(list, Fill, Fill);
        var adapter = new VolumeAdapter(this);
        list.Adapter = adapter;
        list.ItemClick += (_, e) =>
        {
            if (e.Position >= adapter.Count) return;
            var volume = adapter[e.Position];
            if (volume.Location!.ImagesOnly && volume.Id != route.Path[^1].Address)
                EnterDirectory(volume);
            else OpenVolume(volume, false);
        };
        query.TextChanged += (_, _) =>
        {
            _filter = query.Text ?? "";
            Refresh();
        };
        _ = ScanAsync();

        async Task ScanAsync()
        {
            using var scan = _scan = new CancellationTokenSource();
            try
            {
                var resolver = ContentResolver!;
                var directory = await Task.Run(() => Documents.List(resolver, route, scan.Token), scan.Token);
                if (scan.IsCancellationRequested) return;
                _directory = directory;
                Refresh();
                list.SetSelection(selection);
            }
            catch (Exception)
            {
                if (!scan.IsCancellationRequested) status.Text = "无法读取目录，请重新添加书库以授权。";
            }
            finally { if (_scan == scan) _scan = null; }
        }

        void Refresh()
        {
            if (_directory == null || _listing != list) return;
            var all = _directory.Volumes(route);
            adapter.Items = LibraryIndex.Filter(all, _shelf.Books, _filter, _sort);
            status.Text = all.Length == 0 ? "此目录没有支持的漫画。" :
                adapter.Count == 0 ? "没有匹配项" : $"共 {adapter.Count} 项   ·   点击文件夹进入下一级";
            adapter.NotifyDataSetChanged();
            list.SetSelection(0);
        }
    }

    private static LibraryLocation Inside(BookEntry volume) => volume.Location! with
    {
        Path = [.. volume.Location!.Path, new FolderLink(volume.Id, volume.Title)], ImagesOnly = false
    };

    private async void EnterDirectory(BookEntry volume)
    {
        var route = Inside(volume);
        if (route.Path.Length > 64 || route.Path[..^1].Any(p => p.Address == volume.Id))
        {
            Error("子目录过深或存在循环。");
            return;
        }
        _scan?.Cancel();
        using var scan = _scan = new CancellationTokenSource();
        try
        {
            var resolver = ContentResolver!;
            var index = await Task.Run(() => Documents.List(resolver, route, scan.Token), scan.Token);
            if (scan.IsCancellationRequested) return;
            if (index.Entries.Length == 0 && index.ImageCount > 0) OpenVolume(volume, false);
            else ShowLibraries(route);
        }
        catch (Exception) { if (!scan.IsCancellationRequested) Error("无法读取子目录，请重新授权。"); }
        finally { if (_scan == scan) _scan = null; }
    }

    private void OpenVolume(BookEntry volume, bool restart)
    {
        _scan?.Cancel();
        _ = OpenLocalAsync(volume.Id, location: volume.Location, restart: restart, folderName: volume.Title);
    }

    private void RemoveLibrary(LibraryLocation root)
    {
        var count = _shelf.Books.Count(b => b.Location?.Root == root.Root);
        new AlertDialog.Builder(this).SetTitle("移除书库？")!
            .SetMessage($"将移除此书库及其 {count} 条阅读记录。原文件会保留。")!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("移除", (_, _) =>
            {
                _libraries.Remove(root);
                SaveLibraries();
                foreach (var book in _shelf.Books.Where(b => b.Location?.Root == root.Root).ToArray())
                    _shelf.Remove(book.Id);
                SaveShelf();
                if (_shelf.Find(root.Root) == null) ReleaseGrant(root.Root);
                ShowLibraries();
            })!.Show();
    }

    private void ReleaseGrant(string address)
    {
        try
        {
            using var uri = Uri.Parse(address);
            ContentResolver!.ReleasePersistableUriPermission(uri!, ActivityFlags.GrantReadUriPermission);
        }
        catch (Java.Lang.SecurityException) { }
    }

    private sealed class VolumeAdapter(MainActivity owner) : BaseAdapter<BookEntry>
    {
        public BookEntry[] Items { get; set; } = [];
        public override int Count => Items.Length;
        public override BookEntry this[int position] => Items[position];
        public override long GetItemId(int position) => position;

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var book = this[position];
            var images = book.Location!.ImagesOnly && book.Id == book.Location.Path[^1].Address;
            var folder = book.Location.ImagesOnly && !images;
            var row = owner.Row();
            row.SetPadding(0, owner.Dp(6), 0, owner.Dp(6));
            if (folder)
            {
                var icon = new ImageView(owner) { Background = owner.Rounded(Blush, 14) };
                icon.SetImageResource(Resource.Drawable.folder);
                icon.SetPadding(owner.Dp(14), 0, owner.Dp(14), 0);
                row.AddView(icon, owner.Dp(56), owner.Dp(64));
            }
            else row.AddView(owner.Cover(book), owner.Dp(56), owner.Dp(76));
            var labels = owner.Column();
            labels.SetPadding(owner.Dp(14), 0, 0, 0);
            var title = owner.Label(images ? $"本层图片 · {owner._directory!.ImageCount} 页" : book.Title, 16, Ink, true);
            title.SetMaxLines(2);
            title.Ellipsize = TextUtils.TruncateAt.End;
            labels.AddView(title);
            var hint = owner._shelf.Find(book.Id) is { } saved ? ProgressText(saved) :
                folder ? "文件夹" : images ? "按自然顺序阅读" : "尚未阅读";
            labels.AddView(owner.Label(hint, 13, Muted), Fill, owner.Dp(26));
            row.AddView(labels, owner.Weighted(Wrap));
            row.AddView(owner.Label(" › ", 22, Rose));
            return row;
        }
    }
}
