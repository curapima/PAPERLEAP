using System.Text.Json;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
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
        var width = Resources!.Configuration!.ScreenWidthDp;
        var edge = Dp(Math.Max(16, (width - 840) / 2));
        body.SetPadding(edge, Dp(12), edge, 0);
        _content.AddView(body, Fill, Fill);

        var header = Row();
        body.AddView(header, Fill, Wrap);
        if (route == null)
        {
            if (_libraries.Count == 0) ClearBackdrop();
            var titleGroup = Row();
            titleGroup.AddView(Label("本地书库", 22, PaperTheme.PrimaryText, true), Wrap, Wrap);
            if (_libraries.Count > 0)
            {
                var badge = PaperTheme.CountBadge(this, $"{_libraries.Count} 个目录");
                titleGroup.AddView(badge, new RowParams(Wrap, Wrap) { LeftMargin = Dp(8) });
            }
            header.AddView(titleGroup, Weighted(Wrap));
            var addBtn = PrimaryButton("＋ 添加书库", () => Pick(PickLibrary), size: 13f);
            addBtn.SetPadding(Dp(14), 0, Dp(14), 0);
            header.AddView(addBtn, Wrap, Dp(38));

            var intro = Label("选择漫画总目录，按文件夹逐层浏览。读完一卷后继续翻页即可进入下一卷。", 12.5f, PaperTheme.LibrarySubtext);
            intro.SetPadding(0, Dp(8), 0, Dp(14));
            body.AddView(intro, Fill, Wrap);
            body.AddView(PaperTheme.Hairline(this, PaperTheme.HairlineOverlay),
                new RowParams(Fill, Math.Max(1, Dp(1))) { BottomMargin = Dp(16) });

            var scroll = new ScrollView(this) { VerticalScrollBarEnabled = false };
            var roots = Column();
            roots.SetPadding(0, 0, 0, Dp(24));
            scroll.AddView(roots, Fill, Wrap);
            body.AddView(scroll, Fill, Fill);

            foreach (var root in _libraries)
            {
                var tile = Row();
                tile.Background = PaperTheme.RippleSurface(this, PaperTheme.CardFrosted, 10f, PaperTheme.HairlineOverlay);
                tile.SetPadding(Dp(14), Dp(12), Dp(10), Dp(12));
                tile.AddView(PaperTheme.FolderStack(this, 18), Dp(46), Dp(54));

                var textCol = Column();
                textCol.SetPadding(Dp(14), 0, Dp(8), 0);
                var name = Label(root.Path[0].Title, 15, PaperTheme.PrimaryText, true);
                name.SetMaxLines(2);
                name.Ellipsize = TextUtils.TruncateAt.End;
                textCol.AddView(name, Fill, Wrap);
                var count = _shelf.Books.Count(b => b.Location?.Root == root.Root);
                var sub = Label(count > 0 ? $"已有 {count} 条阅读记录" : "点击浏览书卷与子目录", 12, PaperTheme.SecondaryText);
                sub.SetPadding(0, Dp(3), 0, 0);
                textCol.AddView(sub, Fill, Wrap);
                tile.AddView(textCol, Weighted(Wrap));

                tile.Focusable = true;
                tile.Click += (_, _) => ShowLibraries(root);
                var remove = GhostButton("移除", () => RemoveLibrary(root), size: 12.5f, color: PaperTheme.Danger);
                remove.SetPadding(Dp(10), 0, Dp(10), 0);
                tile.AddView(remove, Wrap, Dp(38));
                roots.AddView(tile, new RowParams(Fill, Wrap) { BottomMargin = Dp(10) });
            }

            if (_libraries.Count == 0)
            {
                // Desktop LibraryEmptyState aesthetic: centered clean gallery card.
                var empty = Column();
                empty.SetGravity(GravityFlags.CenterHorizontal);
                empty.Background = PaperTheme.Shape(this, PaperTheme.CardFrosted, 14f, PaperTheme.HairlineOverlay);
                empty.SetPadding(Dp(24), Dp(28), Dp(24), Dp(28));

                var iconBadge = new FrameLayout(this)
                {
                    Background = PaperTheme.Shape(this, PaperTheme.ControlBackground, 14f)
                };
                var folderIcon = new ImageView(this);
                folderIcon.SetImageResource(Resource.Drawable.folder);
                folderIcon.ImageTintList = ColorStateList.ValueOf(PaperTheme.SecondaryText);
                iconBadge.AddView(folderIcon, new FrameLayout.LayoutParams(Dp(24), Dp(24), GravityFlags.Center));
                empty.AddView(iconBadge, Dp(54), Dp(54));

                var emptyTitle = Label("还没有书库", 17, PaperTheme.PrimaryText, true);
                emptyTitle.Gravity = GravityFlags.Center;
                emptyTitle.SetPadding(0, Dp(16), 0, 0);
                empty.AddView(emptyTitle, Fill, Wrap);

                var emptyDesc = Label("PDF、CBZ、ZIP、7Z 各自成卷。同一层的散图合成一本，按文件名自然排序。", 13, PaperTheme.SecondaryText);
                emptyDesc.Gravity = GravityFlags.Center;
                emptyDesc.SetPadding(0, Dp(8), 0, 0);
                empty.AddView(emptyDesc, Fill, Wrap);

                var pickBtn = PrimaryButton("＋ 添加书库", () => Pick(PickLibrary), size: 13.5f);
                pickBtn.SetPadding(Dp(20), 0, Dp(20), 0);
                empty.AddView(pickBtn, new RowParams(Wrap, Dp(42)) { TopMargin = Dp(20) });
                roots.AddView(empty, new RowParams(Fill, Wrap) { TopMargin = Dp(8) });
            }
            return;
        }

        // Folder header: outlined back button + clickable breadcrumbs + refresh ghost action.
        var backBtn = new ImageButton(this)
        {
            ContentDescription = "返回上级",
            Background = PaperTheme.RippleSurface(this, PaperTheme.AppBackground, 8f, PaperTheme.StrongBorder)
        };
        backBtn.SetImageResource(Resource.Drawable.arrow_left);
        backBtn.ImageTintList = ColorStateList.ValueOf(PaperTheme.PrimaryText);
        backBtn.SetScaleType(ImageView.ScaleType.CenterInside);
        backBtn.SetPadding(Dp(9), Dp(9), Dp(9), Dp(9));
        backBtn.Click += (_, _) => LibraryBack();
        header.AddView(backBtn, new RowParams(Dp(38), Dp(36)) { RightMargin = Dp(10) });

        var crumbs = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        var path = Row();
        crumbs.AddView(path);
        for (int i = 0; i < route.Path.Length; i++)
        {
            int length = i + 1;
            bool current = i == route.Path.Length - 1;
            if (i > 0)
            {
                var sep = Label("›", 13, PaperTheme.MutedText);
                sep.SetPadding(Dp(2), 0, Dp(2), 0);
                path.AddView(sep, Wrap, Wrap);
            }
            var segment = GhostButton(route.Path[i].Title,
                () => ShowLibraries(route with { Path = route.Path[..length] }),
                size: 13.5f,
                color: current ? PaperTheme.PrimaryText : PaperTheme.LibrarySubtext,
                bold: current);
            segment.SetPadding(Dp(6), 0, Dp(6), 0);
            segment.Enabled = !current;
            path.AddView(segment, Wrap, Dp(36));
        }
        header.AddView(crumbs, Weighted(Dp(36)));
        crumbs.Post(() => crumbs.ScrollTo(path.Width, 0));

        var refresh = GhostButton("刷新", () => ShowLibraries(route), size: 12.5f, color: PaperTheme.SecondaryText);
        refresh.SetPadding(Dp(10), 0, Dp(6), 0);
        header.AddView(refresh, Wrap, Dp(36));

        var tools = Row();
        tools.SetPadding(0, Dp(12), 0, Dp(10));
        var query = PaperTheme.SearchInput(this, "筛选当前目录…", _filter);
        query.ImeOptions = Android.Views.InputMethods.ImeAction.Done;
        tools.AddView(query, Weighted(Dp(40)));
        tools.AddView(new Space(this), Dp(8), 1);
        var sort = OutlinedButton(SortNames[(int)_sort] + " ▾", () =>
            new AlertDialog.Builder(this).SetTitle("排序与筛选")!.SetItems(SortNames, (_, e) =>
            {
                _sort = (LibrarySort)e.Which;
                _preferences.Edit()!.PutInt("sort", e.Which)!.Apply();
                ShowLibraries(route);
            })!.Show(), size: 12.5f);
        sort.SetPadding(Dp(12), 0, Dp(12), 0);
        tools.AddView(sort, Wrap, Dp(40));
        body.AddView(tools, Fill, Wrap);

        var status = Label("正在读取目录…", 12, PaperTheme.SecondaryText);
        status.SetPadding(Dp(2), 0, Dp(2), Dp(8));
        body.AddView(status, Fill, Wrap);
        body.AddView(PaperTheme.Hairline(this, PaperTheme.HairlineOverlay),
            new RowParams(Fill, Math.Max(1, Dp(1))));

        var list = _listing = new ListView(this)
        {
            Divider = new ColorDrawable(PaperTheme.SubtleBorder),
            DividerHeight = Math.Max(1, Dp(1)),
            VerticalScrollBarEnabled = false
        };
        list.SetClipToPadding(false);
        list.SetPadding(0, 0, 0, Dp(18));
        list.Selector = new ColorDrawable(Color.Transparent);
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
                adapter.Count == 0 ? "没有匹配项" : $"共 {adapter.Count} 项 · 点击文件夹进入下一级";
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
            row.Background = PaperTheme.GhostRipple(owner, 8f);
            row.SetPadding(owner.Dp(2), owner.Dp(10), owner.Dp(4), owner.Dp(10));
            if (folder)
            {
                row.AddView(PaperTheme.FolderStack(owner, 20), owner.Dp(56), owner.Dp(72));
            }
            else
            {
                var savedEntry = owner._shelf.Find(book.Id);
                row.AddView(owner.Cover(savedEntry ?? book, feedBackdrop: position == 0), owner.Dp(56), owner.Dp(76));
            }
            var labels = owner.Column();
            labels.SetPadding(owner.Dp(14), 0, owner.Dp(8), 0);
            var title = owner.Label(images ? $"本层图片 · {owner._directory!.ImageCount} 页" : book.Title, 15, PaperTheme.PrimaryText, true);
            title.SetMaxLines(2);
            title.Ellipsize = TextUtils.TruncateAt.End;
            labels.AddView(title);
            var hint = owner._shelf.Find(book.Id) is { } saved ? ProgressText(saved) :
                folder ? "文件夹" : images ? "按自然顺序阅读" : "尚未阅读";
            var sub = owner.Label(hint, 12.5f, PaperTheme.SecondaryText);
            sub.SetPadding(0, owner.Dp(4), 0, 0);
            labels.AddView(sub, Fill, Wrap);
            row.AddView(labels, owner.Weighted(Wrap));
            row.AddView(owner.Label("›", 20, PaperTheme.MutedText));
            return row;
        }
    }
}
