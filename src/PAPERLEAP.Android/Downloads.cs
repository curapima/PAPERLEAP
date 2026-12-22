using Android.Content;
using Android.Content.PM;
using Android.OS;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

internal static class Downloads
{
    internal static readonly OfflineLibrary Store = new(Path.Combine(Application.Context.FilesDir!.AbsolutePath, "downloads"));
    internal static readonly Task Ready = Task.WhenAll(SourceProfiles.Ready, Task.Run(Store.Load));
    private static readonly Queue<OfflineChapter> Pending = new();
    private static readonly HashSet<string> Active = [];
    private static readonly Dictionary<string, string> Errors = [];
    private static readonly HashSet<string> Removing = [];
    private static OfflineChapter? _current;
    private static CancellationTokenSource? _cancel;
    public static event Action? Changed;

    public static IComicSource? Source(string id) => OnlineBook.Sources.FirstOrDefault(s => s.Id == id);
    public static bool Matches(OfflineChapter info) => Source(info.Source) is { } source &&
        info.Scope == AccountSettings.CacheScope(source);
    public static bool Busy(string key) => Active.Contains(key) || Removing.Contains(key);
    public static string? Error(string key) => Errors.GetValueOrDefault(key);
    public static DownloadState? Find(IComicSource source, string comic, string chapter) =>
        Store.Find(OfflineChapter.KeyFor(AccountSettings.CacheScope(source), comic, chapter));

    // Queue and events belong to the main thread. Disk and network work never do.
    public static async Task EnqueueAsync(Context context, IEnumerable<OfflineChapter> chapters)
    {
        await Ready;
        var additions = chapters.Where(c => Matches(c) && !Busy(c.Key) && Store.Find(c.Key)?.Complete != true)
            .DistinctBy(c => c.Key).ToArray();
        if (additions.Length == 0) return;
        foreach (var c in additions) Active.Add(c.Key);
        try
        {
            await Task.Run(() =>
            {
                foreach (var c in additions)
                    if (Store.Find(c.Key) == null) Store.Prepare(c);
            });
            using var intent = new Intent(context, typeof(DownloadService));
            context.StartForegroundService(intent);
            foreach (var c in additions)
            {
                if (!Active.Contains(c.Key)) continue;
                Errors.Remove(c.Key);
                Pending.Enqueue(c);
            }
        }
        catch
        {
            foreach (var c in additions) Active.Remove(c.Key);
            throw;
        }
        finally { Changed?.Invoke(); }
    }

    public static void Pause(string? key = null, string? source = null, string? bookId = null)
    {
        bool Match(OfflineChapter c) => (key == null || c.Key == key) && (source == null || c.Source == source)
            && (bookId == null || c.BookId == bookId);
        if (_current != null && Match(_current)) _cancel?.Cancel();
        for (int i = Pending.Count; i > 0; i--)
        {
            var c = Pending.Dequeue();
            if (Match(c)) Active.Remove(c.Key);
            else Pending.Enqueue(c);
        }
        Changed?.Invoke();
    }

    public static async Task RemoveAsync(OfflineChapter chapter)
    {
        if (Busy(chapter.Key)) return;
        Removing.Add(chapter.Key);
        try
        {
            await Task.Run(() => Store.Remove(chapter));
            Errors.Remove(chapter.Key);
        }
        finally
        {
            Removing.Remove(chapter.Key);
            Changed?.Invoke();
        }
    }

    public static async Task ProcessAsync(Action<DownloadState> notify)
    {
        if (_current != null) return;
        while (Pending.TryDequeue(out var c))
        {
            _current = c;
            using var cancel = _cancel = new CancellationTokenSource();
            var token = cancel.Token;
            try
            {
                var source = Source(c.Source);
                if (source == null || !Matches(c)) continue;
                var progress = new Progress<DownloadState>(state =>
                {
                    if (_current != c) return;
                    notify(state);
                    Changed?.Invoke();
                });
                await Task.Run(async () =>
                {
                    var pages = await source.GetPagesAsync(c.Comic, c.Chapter.Id, token).ConfigureAwait(false);
                    if (!Matches(c)) return;
                    await Store.DownloadAsync(c, pages, (page, ct) => OnlineBook.DownloadAsync(c.Scope, page, ct),
                        ((IProgress<DownloadState>)progress).Report, token).ConfigureAwait(false);
                }, token);
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Errors[c.Key] = ex switch
                {
                    IOException => "请检查可用空间后重试",
                    InvalidDataException => "章节或图片不可用",
                    _ => "连接失败，请检查网络与账号权限"
                };
                // Do not hammer a source after a quota, authorization or connectivity error.
                Pause(source: c.Source);
            }
            finally
            {
                _current = null;
                _cancel = null;
                Active.Remove(c.Key);
                Changed?.Invoke();
            }
        }
    }
}

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class DownloadService : Service
{
    private const string Channel = "offline";
    private const int NotificationId = 21;
    private bool _running;
    private long _lastUpdate;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!_running)
        {
            using var channel = new NotificationChannel(Channel, "离线下载", NotificationImportance.Low);
            Manager.CreateNotificationChannel(channel);
            StartForeground(NotificationId, NotificationFor(null));
            Run();
        }
        return StartCommandResult.NotSticky;
    }

    private NotificationManager Manager => (NotificationManager)GetSystemService(NotificationService)!;

    private Notification NotificationFor(DownloadState? state)
    {
        using var open = new Intent(this, typeof(MainActivity));
        open.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var pending = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable);
        return new Notification.Builder(this, Channel)
            .SetContentTitle("PAPERLEAP · 离线下载")!
            .SetSmallIcon(Resource.Drawable.books)!
            .SetContentIntent(pending)!
            .SetOnlyAlertOnce(true)!
            .SetOngoing(true)!
            .SetContentText(state == null ? "正在准备章节…" : $"已下载 {state.Saved} / {state.Info.Pages.Length} 页")!
            .SetProgress(state?.Info.Pages.Length ?? 0, state?.Saved ?? 0, state == null)!
            .Build();
    }

    private async void Run()
    {
        _running = true;
        try
        {
            await Downloads.ProcessAsync(state =>
            {
                if (SystemClock.ElapsedRealtime() - _lastUpdate < 600) return;
                _lastUpdate = SystemClock.ElapsedRealtime();
                Manager.Notify(NotificationId, NotificationFor(state));
            });
        }
        finally
        {
            _running = false;
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
        }
    }

    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        Downloads.Pause();
        StopSelf();
    }
}

internal sealed class OfflineBook(OfflineChapter chapter) : IBook
{
    public int Count => chapter.Pages.Length;
    public void Dispose() { }

    public async Task<Android.Graphics.Bitmap> RenderAsync(int index, int width, int height, CancellationToken token)
    {
        if (!Downloads.Matches(chapter)) throw new InvalidDataException("请切换到下载所用的账号。");
        try
        {
            var data = await Downloads.Store.ReadAsync(chapter, index, token).ConfigureAwait(false);
            var bitmap = LocalBook.Decode(data, width, height);
            bitmap.PrepareToDraw();
            return bitmap;
        }
        catch (InvalidDataException)
        {
            Downloads.Store.Invalidate(chapter, index);
            throw;
        }
    }
}
