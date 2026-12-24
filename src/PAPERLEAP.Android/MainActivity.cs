using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Window;
using Uri = Android.Net.Uri;
using Path = System.IO.Path;

namespace Paperleap.Mobile;

[Activity(Name = "com.paperleap.android.MainActivity", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize,
    WindowSoftInputMode = SoftInput.AdjustResize)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault], DataScheme = "content",
    DataMimeTypes = ["application/pdf", "application/zip", "application/x-zip-compressed",
        "application/vnd.comicbook+zip", "application/x-cbz", "application/x-7z-compressed",
        "image/jpeg", "image/png", "image/webp", "image/bmp", "image/gif", "image/tiff"])]
public sealed partial class MainActivity : Activity
{
    private const int PickFile = 1, PickFolder = 2, PickLibrary = 3;
    private FrameLayout _root = null!, _content = null!, _homeStage = null!;
    private VinylBackdropView _backdrop = null!;
    private LinearLayout _home = null!;
    private Bookshelf _shelf = null!;
    private ISharedPreferences _preferences = null!;
    private ReaderView? _reader;
    private OnlineBrowser? _online;
    private BookEntry? _reading, _pendingProgress;
    private bool _paused, _switchingChapter;
    private CancellationTokenSource? _opening;
    private CancellationTokenSource? _covers;
    private View? _loading;
    private TextView? _chapterStatus;
    private BackHandler? _back;
    private int _shelfPage;
    private const int PageSize = 24;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        // Warm source credentials, offline index, and online disk cache in the background on launch.
        _ = SourceProfiles.Ready;
        _ = Downloads.Ready;
        OnlineBook.WarmCache();
        _preferences = GetSharedPreferences("library", FileCreationMode.Private)!;
        _shelf = Bookshelf.Load(_preferences.GetString("books", null));
        LoadLibraries();
        _root = new FrameLayout(this);
        if (OperatingSystem.IsAndroidVersionAtLeast(35))
            _root.SetOnApplyWindowInsetsListener(new SafeInsets(this));
        SetContentView(_root);
        BuildHome();
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            _back = new BackHandler(Back);
            OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, _back);
        }
        ShowShelf();
        if (state == null && Intent?.Action != Intent.ActionView && AutoCheckUpdates) CheckForUpdate();
        if (state == null && Intent?.Action == Intent.ActionView) OpenIntent(Intent);
        else if (state?.GetString("reading") is string id && _shelf.Find(id) is { } saved)
            OpenEntry(saved);
        else if (state?.GetBoolean("online") == true) ShowOnline();
        else if (state?.GetBoolean("local") == true)
        {
            var path = state.GetString("directory");
            ShowLibraries(path == null ? null : System.Text.Json.JsonSerializer.Deserialize<LibraryLocation>(path),
                state.GetInt("selection"));
        }
    }

    internal void ShowBackdrop(string key, Bitmap? bitmap)
    {
        if (IsDestroyed || _reader != null) return;
        _backdrop.Show(key, bitmap);
    }

    internal void ClearBackdrop()
    {
        if (!IsDestroyed) _backdrop.Clear();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.Action == Intent.ActionView) OpenIntent(intent);
    }

    private void OpenIntent(Intent intent)
    {
        if (intent.Data is not { Scheme: "content" } uri) return;
        _downloads?.Dismiss();
        CloseReader();
        ShowShelf();
        _ = OpenLocalAsync(uri.ToString()!, true);
    }

    private sealed class SafeInsets(MainActivity activity) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View? view, WindowInsets? insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                var gap = insets!.GetInsets(WindowInsets.Type.SystemBars() |
                    WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                var portraitReader = activity._reader != null &&
                    activity.Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Portrait;
                var (left, right) = ReaderGeometry.SafeSides(portraitReader, gap.Left, gap.Right);
                view!.SetPadding(left, gap.Top, right, gap.Bottom);
            }
            return insets!;
        }
    }

    private sealed class BackHandler(Action back) : Java.Lang.Object, IOnBackInvokedCallback
    {
        public void OnBackInvoked() => back();
    }

    public override void OnBackPressed() => Back();

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (_reader != null && e != null && _reader.HandleKey(e)) return true;
        if (e is { KeyCode: Keycode.ButtonB })
        {
            if (e.Action == KeyEventActions.Down && e.RepeatCount == 0) Back();
            return true;
        }
        return base.DispatchKeyEvent(e);
    }

    public override bool OnGenericMotionEvent(MotionEvent? e)
    {
        if (_reader != null && e != null && _reader.HandleMotion(e)) return true;
        return base.OnGenericMotionEvent(e);
    }

    private void Back()
    {
        if (_opening != null) CancelOpening();
        else if (_switchingChapter)
        {
            _online?.CancelPendingRequest();
            EndChapterSwitch();
        }
        else if (_reader != null) CloseReader();
        else if (_online is not null)
        {
            if (!_online.Back()) ShowShelf();
        }
        else if (_localTab) LibraryBack();
        else MoveTaskToBack(true);
    }

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.UiHidden || level == TrimMemory.RunningLow)
        {
            OnlineBook.TrimMemory();
            if (level >= TrimMemory.UiHidden) _backdrop.Clear();
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        _paused = false;
    }

    protected override void OnPause()
    {
        _paused = true;
        FlushProgress();
        base.OnPause();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        FlushProgress();
        outState.PutString("reading", _reading?.Id);
        outState.PutBoolean("online", _online != null);
        outState.PutBoolean("local", _localTab);
        if (_localTab && _route != null)
        {
            outState.PutString("directory", System.Text.Json.JsonSerializer.Serialize(_route));
            outState.PutInt("selection", _listing?.FirstVisiblePosition ?? 0);
        }
        base.OnSaveInstanceState(outState);
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        AdjustNavigation();
        if (_reader == null && _online == null && !_localTab) ShowShelf();
    }

    protected override void OnDestroy()
    {
        FlushProgress();
        CancelOpening();
        _updateRequest?.Cancel();
        _updateDialog?.Dismiss();
        LeaveLibrary();
        _covers?.Cancel();
        _covers?.Dispose();
        _online?.Close();
        _downloads?.Dismiss();
        _reader?.Close();
        _backdrop.Clear();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && _back != null)
            OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_back);
        base.OnDestroy();
    }

    private void SetImmersive(bool reading)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(35)) _root.RequestApplyInsets();
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (Window?.InsetsController is not { } controller) return;
            controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            if (reading) controller.Hide(WindowInsets.Type.SystemBars());
            else controller.Show(WindowInsets.Type.SystemBars());
        }
        else
        {
#pragma warning disable CS0618 // Required before Android 11.
            Window!.DecorView.SystemUiVisibility = reading
                ? (StatusBarVisibility)(SystemUiFlags.ImmersiveSticky | SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation)
                : (StatusBarVisibility)(SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar);
#pragma warning restore CS0618
        }
    }

    private void ShowOnline(BookEntry? entry = null, bool resume = false)
    {
        if (_online == null)
        {
            LeaveLibrary();
            _covers?.Cancel();
            _content.RemoveAllViews();
            _online = new OnlineBrowser(this, Read, Favorite, _shelf.Find);
            if (entry != null) _online.Open(entry, resume);
            _content.AddView(_online, Fill, Fill);
            SelectTab(true);
        }
        else if (entry != null) _online.Open(entry, resume);
    }

    private void SaveShelf(string? json = null)
    {
        _pendingProgress = null;
        _preferences.Edit()!.PutString("books", json ?? _shelf.Save())!.Apply();
    }

    private void FlushProgress()
    {
        if (_pendingProgress != null) SaveShelf();
    }

    private async Task SaveProgressAsync(BookEntry progress)
    {
        // A page can finish loading after OnPause, when no further lifecycle callback is guaranteed.
        if (_paused)
        {
            SaveShelf();
            return;
        }

        // Each displayed page creates a new immutable entry. A newer page or an immediate
        // shelf save supersedes this snapshot, even if the reader returns to the same page.
        _pendingProgress = progress;
        await Task.Delay(350);
        if (!ReferenceEquals(_pendingProgress, progress)) return;
        var books = _shelf.Books.ToArray();
        var json = await Task.Run(() => System.Text.Json.JsonSerializer.Serialize(books));
        if (ReferenceEquals(_pendingProgress, progress)) SaveShelf(json);
    }

    private void Favorite(BookEntry entry)
    {
        _shelf.Remember(entry);
        SaveShelf();
        Toast.MakeText(this, "已加入书架", ToastLength.Short)?.Show();
    }

    private void OpenEntry(BookEntry entry)
    {
        if (entry.Source != null) ResumeOnline(entry);
        else if (entry.Id == BookEntry.GuideId) Read(entry, new GuideBook(), null);
        else _ = OpenLocalAsync(entry.Id, location: entry.Location);
    }

    private void Pick(int request)
    {
        var intent = new Intent(request == PickFile ? Intent.ActionOpenDocument : Intent.ActionOpenDocumentTree);
        if (request == PickFile)
        {
            intent.SetType("*/*"); // Many providers report CBZ as application/octet-stream.
            intent.AddCategory(Intent.CategoryOpenable);
        }
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        try { StartActivityForResult(intent, request); }
        catch (ActivityNotFoundException) { Error("此设备缺少系统文件选择器。"); }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == AllowUpdateInstall)
        {
            if (_updateReady && PackageManager!.CanRequestPackageInstalls()) InstallUpdate();
            else ShowUpdates();
            return;
        }
        if (resultCode != Result.Ok || requestCode is not (PickFile or PickFolder or PickLibrary) || data?.Data is not { } uri) return;
        if (uri.Scheme == "content") _ = OpenLocalAsync(uri.ToString()!, true, library: requestCode == PickLibrary);
        else Error("请通过系统文件选择器授权访问文件。");
    }

    private void CancelOpening()
    {
        _opening?.Cancel();
        _opening = null;
        if (_loading != null) _root.RemoveView(_loading);
        _loading = null;
    }

    private async Task OpenLocalAsync(string address, bool picked = false, bool library = false,
        LibraryLocation? location = null, bool restart = false, string? folderName = null)
    {
        CancelOpening();
        using var request = _opening = new CancellationTokenSource();
        var token = request.Token;
        var overlay = new FrameLayout(this);
        overlay.SetBackgroundColor(Color.Argb(226, 248, 248, 248));
        var card = Column();
        card.Background = PaperTheme.Shape(this, PaperTheme.AppBackground, 14f, PaperTheme.SubtleBorder);
        card.SetPadding(Dp(28), Dp(20), Dp(28), Dp(20));
        card.Elevation = Dp(8);
        var heading = Label("正在打开…", 15, PaperTheme.PrimaryText, true);
        heading.Gravity = GravityFlags.Center;
        card.AddView(heading, Wrap, Wrap);
        var hint = Label("轻触任意处取消", 12, PaperTheme.SecondaryText);
        hint.Gravity = GravityFlags.Center;
        hint.SetPadding(0, Dp(6), 0, 0);
        card.AddView(hint, Wrap, Wrap);
        overlay.AddView(card, new FrameLayout.LayoutParams(Wrap, Wrap, GravityFlags.Center));
        overlay.Click += (_, _) => CancelOpening();
        _loading = overlay;
        _root.AddView(overlay, Fill, Fill);
        IBook? book = null;
        try
        {
            using var uri = Uri.Parse(address)!;
            location ??= _shelf.Find(address)?.Location;
            if (library)
            {
                var resolver = ContentResolver!;
                var route = await Task.Run(() => Documents.Root(resolver, uri, token), token);
                token.ThrowIfCancellationRequested();
                resolver.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission);
                _libraries.RemoveAll(l => l.Root == address);
                _libraries.Insert(0, route);
                SaveLibraries();
                ShowLibraries(route);
                return;
            }
            var cover = CoverPath(address);
            var local = await Task.Run(() => LocalBook.Open(ApplicationContext!, uri, token,
                location?.ImagesOnly == true), token);
            book = local;
            token.ThrowIfCancellationRequested();
            if (picked && location == null)
            {
                try { ContentResolver!.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission); }
                catch (Java.Lang.SecurityException)
                {
                    Toast.MakeText(this, "文件提供方仅授予临时访问，下次可能需要重新选择。", ToastLength.Long)?.Show();
                }
            }
            if (picked || !File.Exists(cover))
                await Task.Run(() => SaveCoverAsync(local, cover, token), token);
            token.ThrowIfCancellationRequested();
            var entry = new BookEntry(address, local.Title, Page: restart ? 0 : _shelf.Find(address)?.Page ?? 0,
                Location: location);
            ReadingOrder? order = null;
            if (location != null)
            {
                var directory = _route?.Path.Last().Address == location.Path[^1].Address ? _directory : null;
                var resolver = ContentResolver!;
                if (directory == null)
                {
                    try { directory = await Task.Run(() => Documents.List(resolver, location, token), token); }
                    catch (Exception) when (!token.IsCancellationRequested) { directory = new LibraryIndex([], 0); }
                }
                token.ThrowIfCancellationRequested();
                var volumes = directory.Volumes(location with { ImagesOnly = false })
                    .Where(v => v.Location!.ImagesOnly == location.ImagesOnly).ToArray();
                var index = Array.FindIndex(volumes, v => v.Id == address);
                if (index >= 0 && volumes.Length > 1)
                    order = new ReadingOrder("卷", volumes.Select(v => v.Title).ToArray(), index,
                        i => OpenVolume(volumes[i], true));
            }
            Read(entry, book, order);
            book = null;
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && location is { ImagesOnly: true } &&
                address != location.Path[^1].Address && error is InvalidDataException && book == null)
                ShowLibraries(Inside(new BookEntry(address, folderName ?? _shelf.Find(address)?.Title ?? "子目录",
                    Location: location)));
            else if (!token.IsCancellationRequested)
                Error(error is InvalidDataException ? error.Message : "无法读取文件。请检查格式、密码或访问权限，再从系统文件选择器重新打开。");
        }
        finally
        {
            if (book != null) _ = Task.Run(book.Dispose);
            if (_opening == request) CancelOpening();
            if (_reader == null && _switchingChapter) EndChapterSwitch();
        }
    }

    private string CoverPath(string id) => Path.Combine(CacheDir!.AbsolutePath,
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id))) + ".jpg");

    private static async Task SaveCoverAsync(IBook book, string path, CancellationToken token)
    {
        try
        {
            using var bitmap = await book.RenderAsync(0, 240, 340, token);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = File.Create(temp))
                    if (!bitmap.Compress(Bitmap.CompressFormat.Jpeg!, 85, output)) return;
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception) { /* A missing cover must not prevent opening the book. */ }
    }

    private void Read(BookEntry entry, IBook book, ReadingOrder? order)
    {
        if (_reader != null || IsDestroyed)
        {
            _ = Task.Run(book.Dispose);
            return;
        }
        ClearChapterSwitchOverlay();
        var wasSwitching = _switchingChapter;
        _switchingChapter = false;
        var current = entry with { Count = book.Count, Page = entry.ResumeIndex(book.Count) };
        var title = current.ChapterTitle == null ? current.Title : $"{current.Title} · {current.ChapterTitle}";
        var initialWidth = Math.Max(0, _root.Width - _root.PaddingLeft - _root.PaddingRight);
        var initialHeight = Math.Max(0, _root.Height - _root.PaddingTop - _root.PaddingBottom);
        _reader = new ReaderView(this, book, title, current.Page, page =>
        {
            _reading = current with { Page = page };
            _shelf.Remember(_reading);
            _shelfPage = 0;
            _ = SaveProgressAsync(_reading);
        }, CloseReader, order == null ? null : order with
        {
            Open = i => { BeginChapterSwitch(); order.Open(i); },
            OpenPrevious = order.OpenPrevious is { } previous ? () => { BeginChapterSwitch(); previous(); } : null
        }, initialWidth, initialHeight);
        _reading = current;
        _homeStage.Visibility = ViewStates.Gone;
        _root.SetBackgroundColor(PaperTheme.ReaderPalettes[0].Canvas);
        _root.AddView(_reader, Fill, Fill);
        if (!wasSwitching) SetImmersive(true);
    }

    private void ClearChapterSwitchOverlay()
    {
        if (_chapterStatus == null) return;
        _root.RemoveView(_chapterStatus);
        _chapterStatus = null;
    }

    // Keep the dark immersive stage while moving directly to an adjacent chapter so
    // the screen never flashes white or drops out of fullscreen mid-read.
    private void BeginChapterSwitch()
    {
        if (_reader == null) return;
        FlushProgress();
        _reader.Close();
        _root.RemoveView(_reader);
        _reader = null;
        _reading = null;
        _switchingChapter = true;
        var dark = PaperTheme.ReaderPalettes[0];
        _root.SetBackgroundColor(dark.Canvas);
        _homeStage.Visibility = ViewStates.Gone;
        var label = _chapterStatus = Label("正在切换章节…", 13, dark.Primary);
        label.Gravity = GravityFlags.Center;
        label.Visibility = ViewStates.Invisible;
        _root.AddView(label, Fill, Fill);
        // Only show text if fetching the next chapter's page list isn't already instant.
        _root.PostDelayed(() =>
        {
            if (_switchingChapter && _chapterStatus == label) label.Visibility = ViewStates.Visible;
        }, 160);
    }

    internal void EndChapterSwitch()
    {
        if (!_switchingChapter) return;
        _switchingChapter = false;
        ClearChapterSwitchOverlay();
        if (_reader != null) return;
        _root.SetBackgroundColor(PaperTheme.BackdropPaper);
        _homeStage.Visibility = ViewStates.Visible;
        SetImmersive(false);
        if (_localTab) ShowLibraries(_route, _listing?.FirstVisiblePosition ?? 0);
        else if (_online == null) ShowShelf();
    }

    private void CloseReader()
    {
        _online?.CancelChapterPrefetch();
        ClearChapterSwitchOverlay();
        _switchingChapter = false;
        DetachReader();
        LocalBook.TrimDecodeBuffers();
    }

    // During a chapter change the browser hands any matching transfer to the new reader.
    private void DetachReader()
    {
        if (_reader == null) return;
        FlushProgress();
        _reader.Close();
        _root.RemoveView(_reader);
        _reader = null;
        _reading = null;
        _root.SetBackgroundColor(PaperTheme.BackdropPaper);
        _homeStage.Visibility = ViewStates.Visible;
        SetImmersive(false);
        if (_localTab) ShowLibraries(_route, _listing?.FirstVisiblePosition ?? 0);
        else if (_online == null) ShowShelf();
    }

    private void Error(string message) =>
        new AlertDialog.Builder(this).SetTitle("打开失败")!.SetMessage(message)!.SetPositiveButton("知道了", (_, _) => { })!.Show();
}
