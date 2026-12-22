using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PAPERLEAP.Online;

public enum OnlineImagePriority
{
    Standard,
    Prefetch,
    Visible
}

/// <summary>
/// Shared disk + hot-RAM cache. Per-image locks coalesce foreground/prefetch downloads
/// without retaining keys; an O(1) in-memory disk index avoids O(N) directory scans on every write.
/// </summary>
public sealed class OnlineImageCache : IDisposable
{
    public const int MaxImageBytes = 32 * 1024 * 1024;
    private const long MaxHotMemoryBytes = 48L * 1024 * 1024;
    private static readonly long TimestampTouchIntervalTicks = TimeSpan.FromSeconds(60).Ticks;

    private readonly string _directory;
    private readonly long _budget;
    private readonly long _memoryBudget;
    private readonly bool _writeThrough;
    private readonly HttpClient _client;
    private readonly Dictionary<string, ImageGate> _locks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloads;
    private readonly SemaphoreSlim _backgroundSlots;
    private readonly SemaphoreSlim _diskWriters = new(2, 2);
    private readonly RequestPacer _standardPacer = new(TimeSpan.FromMilliseconds(350));
    private readonly RequestPacer _prefetchPacer;
    private readonly RequestPacer _throttledPrefetchPacer = new(TimeSpan.FromMilliseconds(250));
    private readonly object _indexGate = new();
    private readonly object _memoryGate = new();
    private readonly object _writeGate = new();
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new();
    private readonly Dictionary<string, long> _throttledHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DiskEntry> _diskIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingWrite> _pendingWrites = new(StringComparer.Ordinal);
    private readonly LinkedList<MemoryEntry> _memoryLru = new();
    private readonly Dictionary<string, LinkedListNode<MemoryEntry>> _memoryMap = new(StringComparer.Ordinal);
    private long _trackedDiskBytes;
    private bool _diskIndexInitialized;
    private long _memoryUsedBytes;
    private bool _disposed;

    public string DirectoryPath => _directory;

    private sealed class DiskEntry(long length, long lastWriteTicks)
    {
        public long Length { get; set; } = length;
        public long LastWriteTicks { get; set; } = lastWriteTicks;
    }

    private sealed class PendingWrite(CancellationTokenSource cancel)
    {
        public CancellationTokenSource Cancel { get; } = cancel;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private sealed record MemoryEntry(string Key, byte[] Data);

    private string? OfflinePath(OnlinePage page) => page.OfflineKey is { Length: 64 } key && key.All(Uri.IsHexDigit)
        ? Path.Combine(_directory, "offline", key + ".image")
        : null;

    public bool IsDownloaded(OnlinePage page)
    {
        if (OfflinePath(page) is not { } path) return false;
        var info = new FileInfo(path);
        return info.Exists && info.Length is > 0 and <= MaxImageBytes;
    }

    public async Task SaveOfflineAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var path = OfflinePath(page) ?? throw new ArgumentException("章节索引缺失，无法保存离线页。");
        var bytes = await GetAsync(sourceId, page, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public void RemoveOffline(IEnumerable<OnlinePage> pages)
    {
        foreach (var page in pages)
        {
            if (OfflinePath(page) is { } path && File.Exists(path))
            {
                File.Delete(path);
            }
        }

        // Offline pages may have been cached in hot RAM under their request hash; clear hot RAM conservatively.
        lock (_memoryGate)
        {
            _memoryMap.Clear();
            _memoryLru.Clear();
            _memoryUsedBytes = 0;
        }
    }

    public OnlineImageCache(
        string directory,
        HttpMessageHandler? handler = null,
        long budgetBytes = 1024L * 1024 * 1024,
        int maxDownloads = 6,
        int maxBackground = 4,
        int prefetchIntervalMs = 80,
        long hotMemoryBudgetBytes = MaxHotMemoryBytes,
        bool writeThrough = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDownloads, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBackground, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(prefetchIntervalMs);
        _directory = directory;
        _budget = budgetBytes;
        _memoryBudget = Math.Min(Math.Max(0, hotMemoryBudgetBytes), Math.Max(0, budgetBytes));
        _writeThrough = writeThrough;
        _downloads = new SemaphoreSlim(maxDownloads, maxDownloads);
        _backgroundSlots = new SemaphoreSlim(maxBackground, maxBackground);
        _prefetchPacer = new RequestPacer(TimeSpan.FromMilliseconds(prefetchIntervalMs));
        Directory.CreateDirectory(directory);
        _client = handler is null ? ComicHttpClient.Create() : new HttpClient(handler);
        _client.Timeout = Timeout.InfiniteTimeSpan;
        _ = Task.Run(EnsureDiskIndexLoaded);
    }

    public void WarmIndex() => _ = Task.Run(EnsureDiskIndexLoaded);

    public void TrimMemory()
    {
        lock (_memoryGate)
        {
            _memoryMap.Clear();
            _memoryLru.Clear();
            _memoryUsedBytes = 0;
        }
    }

    public Task<byte[]> GetAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken) =>
        GetAsync(sourceId, page, OnlineImagePriority.Standard, cancellationToken);

    public Task<byte[]> GetAsync(
        string sourceId, OnlinePage page, OnlineImagePriority priority, CancellationToken cancellationToken) =>
        GetAsync(sourceId, page, priority, cancellationToken, default);

    // A reader may promote a pending prefetch. Only background admission and pacing
    // observe this signal. Disk reads, the per-image lock and HTTP keep their lifetime.
    public async Task<byte[]> GetAsync(string sourceId, OnlinePage page, OnlineImagePriority priority,
        CancellationToken cancellationToken, CancellationToken promotion)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (page.Url.Scheme is not ("https" or "http")) throw new InvalidDataException("图片地址必须是 HTTP 或 HTTPS。");
        var hex = Convert.ToHexString(CacheHash(sourceId, page));

        // Fast O(1) hot-memory cache hit for repeated renders (zoom, resize, rapid page flips).
        if (TryGetFromMemory(hex, out var hotBytes))
        {
            return hotBytes!;
        }

        // Local offline/disk cache hits never need to wait behind slow background network slots.
        var fileName = hex + ".image";
        if (OfflinePath(page) is { } offlinePath)
        {
            var offlineHit = SynchronizationContext.Current is not null
                ? await Task.Run(() => TryReadLocalFileAsync(offlinePath, null, hex, cancellationToken), cancellationToken).ConfigureAwait(false)
                : await TryReadLocalFileAsync(offlinePath, null, hex, cancellationToken).ConfigureAwait(false);
            if (offlineHit is not null) return offlineHit;
        }
        else if (IsKnownOnDisk(fileName))
        {
            var diskPath = Path.Combine(_directory, fileName);
            var diskHit = SynchronizationContext.Current is not null
                ? await Task.Run(() => TryReadLocalFileAsync(diskPath, fileName, hex, cancellationToken), cancellationToken).ConfigureAwait(false)
                : await TryReadLocalFileAsync(diskPath, fileName, hex, cancellationToken).ConfigureAwait(false);
            if (diskHit is not null) return diskHit;
        }

        // Queue speculative work before taking the image lock. A jump to a queued page can
        // start immediately, while a page already being downloaded reuses that transfer.
        using var waiting = priority == OnlineImagePriority.Prefetch && promotion.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, promotion) : null;
        var queueToken = waiting?.Token ?? cancellationToken;
        var background = priority != OnlineImagePriority.Visible;
        if (background)
        {
            try
            {
                await _backgroundSlots.WaitAsync(queueToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (promotion.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                background = false;
                priority = OnlineImagePriority.Visible;
            }
        }
        try
        {
            if (SynchronizationContext.Current is not null)
            {
                return await Task.Run(() => LoadAsync(sourceId, page, hex, priority, cancellationToken, queueToken),
                    cancellationToken).ConfigureAwait(false);
            }

            return await LoadAsync(sourceId, page, hex, priority, cancellationToken, queueToken).ConfigureAwait(false);
        }
        finally
        {
            if (background) _backgroundSlots.Release();
        }
    }

    private async Task<byte[]?> TryReadLocalFileAsync(
        string path, string? trackedFileName, string hex, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            if (length is <= 0 or > MaxImageBytes)
            {
                stream.Close();
                try { File.Delete(path); } catch (IOException) { }
                if (trackedFileName != null) RemoveDiskEntry(trackedFileName);
                return null;
            }

            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (trackedFileName != null)
            {
                var now = DateTime.UtcNow;
                if (TouchDiskEntry(trackedFileName, length, now.Ticks))
                {
                    _ = Task.Run(() => { try { File.SetLastWriteTimeUtc(path, now); } catch (IOException) { } });
                }
            }

            PutInMemory(hex, bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
        {
            if (trackedFileName != null) RemoveDiskEntry(trackedFileName);
            return null;
        }
    }

    private async Task<byte[]> LoadAsync(
        string sourceId, OnlinePage page, string hex, OnlineImagePriority priority, CancellationToken cancellationToken,
        CancellationToken queueToken)
    {
        var fileName = hex + ".image";
        var path = Path.Combine(_directory, fileName);
        var gate = await EnterImageAsync(hex, cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetFromMemory(hex, out var hotBytes))
            {
                return hotBytes!;
            }

            if (OfflinePath(page) is { } offline)
            {
                var offlineBytes = await TryReadLocalFileAsync(offline, null, hex, cancellationToken).ConfigureAwait(false);
                if (offlineBytes is not null) return offlineBytes;
            }

            if (ShouldProbeDisk(fileName))
            {
                var diskBytes = await TryReadLocalFileAsync(path, fileName, hex, cancellationToken).ConfigureAwait(false);
                if (diskBytes is not null) return diskBytes;
            }

            if (priority == OnlineImagePriority.Standard)
                await _standardPacer.WaitAsync(cancellationToken).ConfigureAwait(false);
            else if (priority == OnlineImagePriority.Prefetch)
            {
                var pacer = IsHostThrottled(page.Url.Authority) ? _throttledPrefetchPacer : _prefetchPacer;
                try { await pacer.WaitAsync(queueToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Now visible. Continue directly to download slot acquisition.
                }
            }

            await _downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
            byte[] data;
            try
            {
                data = await DownloadAsync(sourceId, page, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _downloads.Release();
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!_writeThrough && priority != OnlineImagePriority.Standard)
            {
                PutInMemory(hex, data);
                EnqueueDiskWrite(hex, fileName, path, data);
                return data;
            }

            await WriteFileAtomicAsync(fileName, path, data, cancellationToken).ConfigureAwait(false);
            PutInMemory(hex, data);
            return data;
        }
        finally
        {
            gate.Semaphore.Release();
            ReleaseReference(hex, gate);
        }
    }

    private async Task WriteFileAtomicAsync(string fileName, string path, byte[] data, CancellationToken cancellationToken)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var moved = false;
        try
        {
            await File.WriteAllBytesAsync(temp, data, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, true);
            moved = true;
            RecordWriteAndTrimIfNeeded(fileName, data.LongLength, DateTime.UtcNow.Ticks);
        }
        finally
        {
            if (!moved)
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    private void EnqueueDiskWrite(string hex, string fileName, string path, byte[] data)
    {
        PendingWrite entry;
        CancellationTokenSource? previous = null;
        lock (_writeGate)
        {
            if (_disposed) return;
            if (_pendingWrites.TryGetValue(hex, out var existing)) previous = existing.Cancel;
            entry = new PendingWrite(new CancellationTokenSource());
            _pendingWrites[hex] = entry;
        }

        previous?.Cancel();
        var token = entry.Cancel.Token;
        entry.Task = Task.Run(async () =>
        {
            try
            {
                await _diskWriters.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    await WriteFileAtomicAsync(fileName, path, data, token).ConfigureAwait(false);
                }
                finally
                {
                    _diskWriters.Release();
                }
            }
            catch (Exception) { /* Best-effort cache write; data is already live in memory. */ }
            finally
            {
                lock (_writeGate)
                {
                    if (_pendingWrites.TryGetValue(hex, out var current) && ReferenceEquals(current, entry))
                        _pendingWrites.Remove(hex);
                }
                entry.Cancel.Dispose();
            }
        });
    }

    public async Task FlushPendingWritesAsync(CancellationToken cancellationToken = default)
    {
        Task[] tasks;
        lock (_writeGate)
        {
            tasks = _pendingWrites.Values.Select(w => w.Task).ToArray();
        }
        if (tasks.Length > 0)
            await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class RequestPacer(TimeSpan interval)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private long _lastStart;

        public async Task WaitAsync(CancellationToken token)
        {
            if (interval <= TimeSpan.Zero) return;
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var delay = interval - Stopwatch.GetElapsedTime(_lastStart);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
                _lastStart = Stopwatch.GetTimestamp();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private sealed class ImageGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References;
    }

    private async Task<ImageGate> EnterImageAsync(string key, CancellationToken token)
    {
        ImageGate gate;
        lock (_locks)
        {
            if (!_locks.TryGetValue(key, out gate!)) _locks[key] = gate = new ImageGate();
            gate.References++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(token).ConfigureAwait(false);
            return gate;
        }
        catch
        {
            ReleaseReference(key, gate);
            throw;
        }
    }

    private void ReleaseReference(string key, ImageGate gate)
    {
        lock (_locks)
        {
            if (--gate.References == 0) _locks.Remove(key);
        }
    }

    public async Task InvalidateAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var hex = Convert.ToHexString(CacheHash(sourceId, page));
        var fileName = hex + ".image";
        var gate = await EnterImageAsync(hex, cancellationToken).ConfigureAwait(false);
        try
        {
            PendingWrite? pending = null;
            lock (_writeGate)
            {
                if (_pendingWrites.TryGetValue(hex, out pending)) pending.Cancel.Cancel();
            }
            if (pending != null)
            {
                try { await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }

            RemoveFromMemory(hex);
            try { File.Delete(Path.Combine(_directory, fileName)); } catch (IOException) { }
            RemoveDiskEntry(fileName);
            if (OfflinePath(page) is { } offline)
            {
                try { File.Delete(offline); } catch (IOException) { }
            }
        }
        finally
        {
            gate.Semaphore.Release();
            ReleaseReference(hex, gate);
        }
    }

    private bool TryGetFromMemory(string key, out byte[]? data)
    {
        if (_memoryBudget <= 0)
        {
            data = null;
            return false;
        }

        lock (_memoryGate)
        {
            if (_memoryMap.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(_memoryLru.First, node))
                {
                    _memoryLru.Remove(node);
                    _memoryLru.AddFirst(node);
                }

                data = node.Value.Data;
                return true;
            }
        }

        data = null;
        return false;
    }

    private void PutInMemory(string key, byte[] data)
    {
        if (_memoryBudget <= 0 || data.LongLength > _memoryBudget) return;

        lock (_memoryGate)
        {
            if (_memoryMap.Remove(key, out var existing))
            {
                _memoryLru.Remove(existing);
                _memoryUsedBytes -= existing.Value.Data.LongLength;
            }

            var node = _memoryLru.AddFirst(new MemoryEntry(key, data));
            _memoryMap[key] = node;
            _memoryUsedBytes += data.LongLength;

            while (_memoryUsedBytes > _memoryBudget && _memoryLru.Last is { } tail)
            {
                _memoryLru.RemoveLast();
                _memoryMap.Remove(tail.Value.Key);
                _memoryUsedBytes -= tail.Value.Data.LongLength;
            }
        }
    }

    private void RemoveFromMemory(string key)
    {
        lock (_memoryGate)
        {
            if (_memoryMap.Remove(key, out var existing))
            {
                _memoryLru.Remove(existing);
                _memoryUsedBytes -= existing.Value.Data.LongLength;
            }
        }
    }

    private void EnsureDiskIndexLoaded()
    {
        lock (_indexGate) EnsureDiskIndexLoadedLocked();
    }

    private bool IsKnownOnDisk(string fileName)
    {
        lock (_indexGate) return _diskIndexInitialized && _diskIndex.ContainsKey(fileName);
    }

    private bool ShouldProbeDisk(string fileName)
    {
        lock (_indexGate) return !_diskIndexInitialized || _diskIndex.ContainsKey(fileName);
    }

    private bool IsHostThrottled(string authority)
    {
        lock (_cooldowns)
        {
            if (!_throttledHosts.TryGetValue(authority, out var at)) return false;
            if (Stopwatch.GetElapsedTime(at) < TimeSpan.FromMinutes(5)) return true;
            _throttledHosts.Remove(authority);
            return false;
        }
    }

    private void EnsureDiskIndexLoadedLocked()
    {
        if (_diskIndexInitialized) return;
        _diskIndexInitialized = true;
        _diskIndex.Clear();
        _trackedDiskBytes = 0;
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.image", SearchOption.TopDirectoryOnly))
            {
                var length = file.Length;
                _diskIndex[file.Name] = new DiskEntry(length, file.LastWriteTimeUtc.Ticks);
                _trackedDiskBytes += length;
            }
        }
        catch (IOException)
        {
        }
    }

    private bool TouchDiskEntry(string fileName, long length, long nowTicks)
    {
        lock (_indexGate)
        {
            EnsureDiskIndexLoadedLocked();
            if (_diskIndex.TryGetValue(fileName, out var entry))
            {
                var shouldTouchDisk = nowTicks - entry.LastWriteTicks >= TimestampTouchIntervalTicks;
                if (shouldTouchDisk)
                {
                    entry.LastWriteTicks = nowTicks;
                }

                if (entry.Length != length)
                {
                    _trackedDiskBytes += length - entry.Length;
                    entry.Length = length;
                }

                return shouldTouchDisk;
            }

            _diskIndex[fileName] = new DiskEntry(length, nowTicks);
            _trackedDiskBytes += length;
            return true;
        }
    }

    private void RemoveDiskEntry(string fileName)
    {
        lock (_indexGate)
        {
            if (!_diskIndexInitialized) return;
            if (_diskIndex.Remove(fileName, out var removed))
            {
                _trackedDiskBytes -= removed.Length;
            }
        }
    }

    private void RecordWriteAndTrimIfNeeded(string fileName, long length, long nowTicks)
    {
        List<string>? toDelete = null;
        lock (_indexGate)
        {
            EnsureDiskIndexLoadedLocked();
            if (_diskIndex.TryGetValue(fileName, out var existing))
            {
                _trackedDiskBytes -= existing.Length;
                existing.Length = length;
                existing.LastWriteTicks = nowTicks;
                _trackedDiskBytes += length;
            }
            else
            {
                _diskIndex[fileName] = new DiskEntry(length, nowTicks);
                _trackedDiskBytes += length;
            }

            if (_trackedDiskBytes <= _budget)
            {
                return;
            }

            // Only scan the in-memory index when over budget (rare), deleting oldest entries.
            toDelete = new List<string>();
            var ordered = _diskIndex.OrderBy(pair => pair.Value.LastWriteTicks).ToArray();
            foreach (var (name, entry) in ordered)
            {
                if (_trackedDiskBytes <= _budget) break;
                _diskIndex.Remove(name);
                _trackedDiskBytes -= entry.Length;
                toDelete.Add(name);
            }
        }

        foreach (var name in toDelete)
        {
            var hex = Path.GetFileNameWithoutExtension(name);
            RemoveFromMemory(hex);
            try { File.Delete(Path.Combine(_directory, name)); }
            catch (IOException) { }
        }
    }

    private static byte[] CacheHash(string sourceId, OnlinePage page)
    {
        var sb = new StringBuilder(sourceId.Length + page.Url.OriginalString.Length + 64);
        sb.Append(sourceId).Append('\n').Append(page.Url).Append('\n');
        if (page.Headers is { Count: > 0 } headers)
        {
            if (headers.Count == 1)
            {
                foreach (var pair in headers)
                {
                    sb.Append(pair.Key).Append(':').Append(pair.Value);
                }
            }
            else
            {
                var first = true;
                foreach (var pair in headers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (!first) sb.Append('\n');
                    first = false;
                    sb.Append(pair.Key).Append(':').Append(pair.Value);
                }
            }
        }

        if (page.Encryption is { } cipher)
        {
            sb.Append('\n').Append(cipher.KeyHex).Append(':').Append(cipher.IvHex);
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private async Task<byte[]> DownloadAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var cooldownKey = sourceId + "\n" + page.Url.Authority;
        for (var attempt = 0; ; attempt++)
        {
            lock (_cooldowns)
            {
                if (_cooldowns.TryGetValue(cooldownKey, out var until) && until > DateTimeOffset.UtcNow)
                {
                    throw new HttpRequestException(
                        $"请求过于频繁，请在 {until.ToLocalTime():HH:mm:ss} 后重试；已缓存的页面仍可阅读。",
                        null,
                        HttpStatusCode.TooManyRequests);
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                var uri = page.Url;
                HttpResponseMessage? response = null;
                for (var redirects = 0; ; redirects++)
                {
                    using var request = ComicHttpClient.CreateRequest(_client, HttpMethod.Get, uri);
                    if (page.Headers is { Count: > 0 } headers)
                    {
                        var sameOrigin = uri.Scheme == page.Url.Scheme &&
                            string.Equals(uri.Authority, page.Url.Authority, StringComparison.OrdinalIgnoreCase);
                        foreach (var header in headers)
                        {
                            if (!sameOrigin && (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                                || header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)))
                            {
                                continue;
                            }
                            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }

                    response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                        .ConfigureAwait(false);
                    if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location && redirects < 4)
                    {
                        var next = new Uri(uri, location);
                        response.Dispose();
                        response = null;
                        if (next.Scheme is not ("https" or "http"))
                        {
                            throw new InvalidDataException("图片跳转地址无效。");
                        }
                        uri = next;
                        continue;
                    }
                    break;
                }

                using var finalResponse = response!;
                if (finalResponse.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var until = finalResponse.Headers.RetryAfter?.Date
                                ?? DateTimeOffset.UtcNow.Add(finalResponse.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
                    lock (_cooldowns)
                    {
                        if (!_cooldowns.TryGetValue(cooldownKey, out var current) || current < until)
                            _cooldowns[cooldownKey] = until;
                        _throttledHosts[page.Url.Authority] = Stopwatch.GetTimestamp();
                    }
                }

                ThrowForStatus(finalResponse);
                var contentLength = finalResponse.Content.Headers.ContentLength;
                if (contentLength > MaxImageBytes)
                {
                    throw new InvalidDataException("图片超过 32 MB 限制。");
                }

                var contentType = finalResponse.Content.Headers.ContentType?.MediaType;
                if (page.Encryption is null && contentType is not null
                    && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && contentType != "application/octet-stream")
                {
                    throw new InvalidDataException("漫画源返回了非图片内容，请稍后重试或在原站检查访问状态。");
                }

                await using var stream = await finalResponse.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var initialCapacity = contentLength is > 0 and <= MaxImageBytes ? (int)contentLength : 64 * 1024;
                using var buffer = new MemoryStream(initialCapacity);
                var chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    int count;
                    while ((count = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), timeout.Token).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + count > MaxImageBytes)
                        {
                            throw new InvalidDataException("图片超过 32 MB 限制。");
                        }

                        buffer.Write(chunk, 0, count);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }

                if (buffer.Length == 0)
                {
                    throw new InvalidDataException("漫画源返回了空图片。");
                }

                var raw = buffer.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
                    ? seg.Array
                    : buffer.ToArray();
                return DecodeImage(raw, page.Encryption);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= 2) throw new HttpRequestException("图片加载超时，请重试。");
            }
            catch (HttpRequestException exception) when (attempt < 2 &&
                (exception.StatusCode is null || (int)exception.StatusCode >= 500))
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
        }
    }

    private static byte[] DecodeImage(byte[] bytes, OnlineImageEncryption? encryption)
    {
        if (encryption is null) return bytes;
        try
        {
            using var aes = Aes.Create();
            aes.Key = Convert.FromHexString(encryption.KeyHex);
            var plain = aes.DecryptCbc(bytes, Convert.FromHexString(encryption.IvHex));
            var text = Encoding.UTF8.GetString(plain);
            var comma = text.IndexOf(',');
            if (comma < 0 || !text.StartsWith("data:image/", StringComparison.Ordinal) || !text[..comma].EndsWith(";base64", StringComparison.Ordinal))
            {
                throw new InvalidDataException("图片解码返回了无效格式。");
            }

            var result = Convert.FromBase64String(text[(comma + 1)..]);
            if (result.Length is 0 or > MaxImageBytes) throw new InvalidDataException("解码图片大小无效。");
            return result;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        {
            throw new InvalidDataException("图片解码失败，请刷新章节或检查原站账号权限。", e);
        }
    }

    public static void ThrowForStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "漫画源要求登录，请在原站检查账户访问权限。",
            HttpStatusCode.Forbidden => "漫画源拒绝访问，请在原站检查访问状态。",
            HttpStatusCode.PaymentRequired when response.RequestMessage?.RequestUri?.Host is "komiic.com" or "komiic.cc"
                => "Komiic 图片额度已用完。可登录账号提高额度，或等待原站额度重置；已缓存页面仍可阅读。",
            HttpStatusCode.TooManyRequests => "请求过于频繁，漫画源已限流，请稍后重试（不一定是每日额度用完）。",
            _ => $"漫画源请求失败（HTTP {(int)response.StatusCode}）。"
        };
        throw new HttpRequestException(message, null, response.StatusCode);
    }

    public static string DescribeError(Exception exception) => exception switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
            => "无法与漫画源建立安全连接，请检查代理线路或切换漫画源线路后重试。",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }
            => "无法解析漫画源地址，请检查网络或 DNS 设置后重试。",
        HttpRequestException { StatusCode: null } => "连接漫画源失败，请检查网络和代理后重试。",
        _ => exception.Message
    };

    public void Dispose()
    {
        Task[] pending;
        lock (_writeGate)
        {
            _disposed = true;
            pending = _pendingWrites.Values.Select(w => w.Task).ToArray();
        }
        if (pending.Length > 0)
        {
            try { Task.WaitAll(pending, TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
        }
        _client.Dispose();
    }
}
