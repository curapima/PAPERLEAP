using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Pdf;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Java.Nio;
using Microsoft.Win32.SafeHandles;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering.Images;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Zip;
using Document = Android.Provider.DocumentsContract.Document;
using Path = System.IO.Path;
using Uri = Android.Net.Uri;

namespace Paperleap.Mobile;

// ReaderBuffer serializes access to the renderer and the archive. Only the
// current page is decompressed. Archive entry names never become file paths.
internal sealed class LocalBook : IBook
{
    private sealed record ImagePage(string[] PathParts, Func<Stream> Open, long Size);
    private readonly List<ImagePage> _pages = [];
    private PdfRenderer? _pdf;
    private IArchive? _archive;
    private FileStream? _archiveStream;

    public string Title { get; }
    public int Count => _pdf?.PageCount ?? _pages.Count;

    private LocalBook(string title) => Title = title;

    public static LocalBook Open(Context context, Uri uri, CancellationToken token, bool imagesOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (uri.Scheme != "content") throw new InvalidDataException("请使用系统文件选择器打开漫画。");
        var resolver = context.ContentResolver ?? throw new IOException("无法访问本机文件。");
        using var signal = new CancellationSignal();
        using var registration = token.Register(signal.Cancel);
        var treeId = DocumentsContract.IsTreeUri(uri) && uri.PathSegments?.Count == 2
            ? DocumentsContract.GetTreeDocumentId(uri) : null;
        using var root = treeId == null ? null : DocumentsContract.BuildDocumentUriUsingTree(uri, treeId);
        string name = DisplayName(resolver, root ?? uri, signal);
        bool image = PageLimits.IsImage(name);
        bool pdf = ComicFileTypes.IsPdf(name);
        bool archive = ComicFileTypes.IsArchive(name);
        string title = treeId == null && !imagesOnly && (pdf || archive || image) ? Path.GetFileNameWithoutExtension(name) : name;
        var book = new LocalBook(string.IsNullOrWhiteSpace(title) ? "本地漫画" : title);
        try
        {
            if (imagesOnly)
            {
                foreach (var item in Documents.Children(resolver, uri, token))
                    if (!item.Folder && PageLimits.IsImage(item.Name))
                        book.AddImage(resolver, item.Address, [item.Name]);
            }
            else if (treeId != null)
            {
                book.IndexFolder(resolver, root!, token);
            }
            else
            {
                // Some document providers omit extensions in DISPLAY_NAME.
                string? mime = image || pdf || archive ? null : resolver.GetType(uri);
                if (image || mime?.StartsWith("image/", StringComparison.Ordinal) == true)
                {
                    book.AddImage(resolver, uri.ToString()!, [name]);
                }
                else if (pdf || archive || mime is "application/pdf" or "application/zip" or
                         "application/x-zip-compressed" or "application/x-cbz" or
                         "application/vnd.comicbook+zip" or "application/x-7z-compressed")
                {
                    using var descriptor = OpenSeekable(context, resolver, uri, signal, token);
                    if (pdf || mime == "application/pdf")
                    {
                        // On success the renderer takes ownership of the descriptor.
                        try { book._pdf = new PdfRenderer(descriptor); }
                        catch { descriptor.Close(); throw; }
                    }
                    else
                    {
                        book._archiveStream = TakeStream(descriptor);
                        book.IndexArchive(ComicFileTypes.IsSevenZip(name) || mime == "application/x-7z-compressed", token);
                    }
                }
                else
                {
                    throw new InvalidDataException("请选择 PDF、ZIP、CBZ、7Z 或图片。");
                }
            }
            token.ThrowIfCancellationRequested();
            if (book.Count == 0) throw new InvalidDataException("没有找到可阅读的漫画页。");
            book._pages.Sort((a, b) => PageLimits.ComparePath(a.PathParts, b.PathParts));
            return book;
        }
        catch
        {
            book.Dispose();
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    internal static string DisplayName(ContentResolver resolver, Uri uri, CancellationSignal signal)
    {
        using var cursor = resolver.Query(uri, [Document.ColumnDisplayName], null, null, null, signal);
        try
        {
            if (cursor != null && cursor.MoveToFirst() && cursor.GetString(0) is { Length: > 0 } name)
                return name;
            return Path.GetFileName(uri.LastPathSegment) ?? "本地漫画";
        }
        finally { cursor?.Close(); }
    }

    private void AddImage(ContentResolver resolver, string address, string[] path)
    {
        if (_pages.Count >= PageLimits.MaxPages) throw new InvalidDataException("文件夹内的图片过多。");
        _pages.Add(new ImagePage(path, () =>
        {
            using var uri = Uri.Parse(address);
            return resolver.OpenInputStream(uri!) ?? throw new IOException("无法读取图片，请重新选择文件。");
        }, 0));
    }

    private void IndexFolder(ContentResolver resolver, Uri root, CancellationToken token)
    {
        var queue = new Queue<(string Address, string[] Path)>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.ToString()! };
        queue.Enqueue((root.ToString()!, []));
        while (queue.TryDequeue(out var folder))
        {
            using var uri = Uri.Parse(folder.Address)!;
            foreach (var item in Documents.Children(resolver, uri, token))
            {
                if (item.Folder)
                {
                    if (!visited.Add(item.Address)) continue;
                    if (visited.Count > 4096 || folder.Path.Length >= 32)
                        throw new InvalidDataException("子目录过多，请选择更具体的漫画文件夹。");
                    queue.Enqueue((item.Address, [.. folder.Path, item.Name]));
                }
                else if (PageLimits.IsImage(item.Name))
                    AddImage(resolver, item.Address, [.. folder.Path, item.Name]);
            }
        }
    }

    private static FileStream TakeStream(ParcelFileDescriptor descriptor)
    {
        var handle = new SafeFileHandle((IntPtr)descriptor.DetachFd(), ownsHandle: true);
        try { return new FileStream(handle, FileAccess.Read, 64 * 1024); }
        catch { handle.Dispose(); throw; }
    }

    private static ParcelFileDescriptor OpenSeekable(Context context, ContentResolver resolver, Uri uri,
        CancellationSignal signal, CancellationToken token)
    {
        var file = resolver.OpenFileDescriptor(uri, "r", signal) ?? throw new IOException("无法打开漫画文件。");
        if (file.StatSize >= 0) return file;
        // A cloud provider may return a pipe. Only those need a private disk
        // copy. Unlink it immediately after opening so even process death cleans it up.
        using (file)
        using (var input = TakeStream(file))
        {
            string path = Path.Combine(context.CacheDir!.AbsolutePath, Path.GetRandomFileName());
            using var local = new Java.IO.File(path);
            try
            {
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                    CopyBounded(input, output, 2L * 1024 * 1024 * 1024, token);
                return ParcelFileDescriptor.Open(local, ParcelFileMode.ReadOnly)
                    ?? throw new IOException("无法读取漫画副本。");
            }
            finally { File.Delete(path); }
        }
    }

    private void IndexArchive(bool sevenZip, CancellationToken token)
    {
        _archive = sevenZip ? SevenZipArchive.OpenArchive(_archiveStream!) : ZipArchive.OpenArchive(_archiveStream!);
        foreach (var entry in _archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.IsDirectory || entry.Key is not { } name || PageLimits.ArchivePath(name) is not { } parts)
                continue;
            if (_pages.Count >= PageLimits.MaxPages) throw new InvalidDataException("压缩包内的图片过多。");
            if (entry.IsEncrypted) throw new InvalidDataException("暂不支持加密的漫画包。");
            _pages.Add(new ImagePage(parts, entry.OpenEntryStream, entry.Size));
        }
    }

    private const int MaxPooledDirectBufferBytes = 4 * 1024 * 1024;
    private const int MaxPooledDirectBuffers = 4;
    private static readonly ConcurrentBag<ByteBuffer> DirectBuffers = [];

    internal static void TrimDecodeBuffers()
    {
        while (DirectBuffers.TryTake(out var buffer)) buffer.Dispose();
    }

    public Task<Bitmap> RenderAsync(int index, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_pdf != null) return Task.FromResult(RenderPdf(_pdf, index, width, height));

        var page = _pages[index];
        if (page.Size is < 0 or > PageLimits.MaxImageBytes) throw new InvalidDataException("单张图片超过 32 MB。");
        using var input = page.Open();
        using var bytes = new MemoryStream((int)page.Size);
        CopyBounded(input, bytes, PageLimits.MaxImageBytes, token);
        var raw = bytes.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
            ? seg.Array
            : bytes.ToArray();
        var bitmap = Decode(raw, width, height);
        bitmap.PrepareToDraw();
        return Task.FromResult(bitmap);
    }

    private static void CopyBounded(Stream input, Stream output, long limit, CancellationToken token)
    {
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = input.Read(buffer);
            if (read == 0) return;
            limit -= read;
            if (limit < 0) throw new InvalidDataException("文件过大，无法在此设备上读取。");
            output.Write(buffer, 0, read);
        }
    }

    internal static Bitmap Decode(byte[] bytes, int width, int height)
    {
        if (bytes.Length >= 4 &&
            (bytes.AsSpan(0, 4).SequenceEqual("II*\0"u8) || bytes.AsSpan(0, 4).SequenceEqual("MM\0*"u8)))
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = TiffPage.Read(stream, width, height);
            return Bitmap.CreateBitmap(image.Pixels, image.Width, image.Height, Bitmap.Config.Argb8888!)!;
        }

        // On Android 9+ decode directly from a pooled native DirectByteBuffer via ImageDecoder
        // to avoid Java heap byte[] churn and InputStreamAdapter JNI callbacks.
        if (OperatingSystem.IsAndroidVersionAtLeast(28) && bytes.Length is > 0 and <= MaxPooledDirectBufferBytes)
        {
            if (TryDecodeWithImageDecoder(bytes, width, height) is { } decoded)
                return decoded;
        }

        return DecodeWithBitmapFactory(bytes, width, height);
    }

    private static Bitmap? TryDecodeWithImageDecoder(byte[] bytes, int width, int height)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28)) return null;
        var buffer = RentDirectBuffer(bytes.Length);
        if (buffer == null) return null;
        try
        {
            var ptr = JNIEnv.GetDirectBufferAddress(buffer.Handle);
            if (ptr == IntPtr.Zero) return null;
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            buffer.Clear();
            buffer.Limit(bytes.Length);
            using var source = ImageDecoder.CreateSource(buffer);
            using var listener = new HeaderListener(width, height);
            return ImageDecoder.DecodeBitmap(source, listener);
        }
        catch (Java.Lang.Exception)
        {
            // Fall back to BitmapFactory for non-standard/legacy streams before failing.
            return null;
        }
        finally
        {
            ReturnDirectBuffer(buffer);
        }
    }

    private static ByteBuffer? RentDirectBuffer(int minLength)
    {
        ByteBuffer? chosen = null;
        List<ByteBuffer>? returned = null;
        while (DirectBuffers.TryTake(out var candidate))
        {
            if (chosen == null && candidate.Capacity() >= minLength)
            {
                chosen = candidate;
                break;
            }
            (returned ??= []).Add(candidate);
        }
        if (returned != null)
        {
            foreach (var item in returned)
            {
                if (DirectBuffers.Count < MaxPooledDirectBuffers) DirectBuffers.Add(item);
                else item.Dispose();
            }
        }
        if (chosen != null) return chosen;
        var capacity = Math.Min(MaxPooledDirectBufferBytes, Math.Max(512 * 1024, RoundUpBuffer(minLength)));
        try { return ByteBuffer.AllocateDirect(capacity); }
        catch (Java.Lang.OutOfMemoryError) { return null; }
    }

    private static int RoundUpBuffer(int size)
    {
        const int block = 256 * 1024;
        return ((size + block - 1) / block) * block;
    }

    private static void ReturnDirectBuffer(ByteBuffer buffer)
    {
        if (DirectBuffers.Count < MaxPooledDirectBuffers) DirectBuffers.Add(buffer);
        else buffer.Dispose();
    }

    private sealed class HeaderListener(int targetWidth, int targetHeight)
        : Java.Lang.Object, ImageDecoder.IOnHeaderDecodedListener
    {
        public void OnHeaderDecoded(ImageDecoder decoder, ImageDecoder.ImageInfo info, ImageDecoder.Source source)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(28)) return;
            decoder.Allocator = ImageDecoderAllocator.Software;
            var size = info.Size;
            var sample = PageLimits.SampleSize(size.Width, size.Height, targetWidth, targetHeight);
            if (sample > 1) decoder.SetTargetSampleSize(sample);
        }
    }

    private static Bitmap DecodeWithBitmapFactory(byte[] bytes, int width, int height)
    {
        using var options = new BitmapFactory.Options
        {
            InPreferredConfig = Bitmap.Config.Argb8888,
            InScaled = false
        };
        if (FastImageHeaderReader.TryReadDimensions(bytes, out var parsed))
        {
            options.InSampleSize = PageLimits.SampleSize((int)parsed.Width, (int)parsed.Height, width, height);
        }
        else
        {
            options.InJustDecodeBounds = true;
            BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options)?.Dispose();
            options.InSampleSize = PageLimits.SampleSize(options.OutWidth, options.OutHeight, width, height);
            options.InJustDecodeBounds = false;
        }
        return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options)
            ?? throw new InvalidDataException("图片格式不支持或已损坏。");
    }

    private static Bitmap RenderPdf(PdfRenderer pdf, int index, int width, int height)
    {
        using var page = pdf.OpenPage(index) ?? throw new InvalidDataException("无法打开 PDF 页。");
        try
        {
            var size = PageLimits.PdfSize(page.Width, page.Height, width, height);
            var bitmap = Bitmap.CreateBitmap(size.Width, size.Height, Bitmap.Config.Argb8888!)!;
            try
            {
                bitmap.EraseColor(Color.White);
                page.Render(bitmap, null, null, PdfRenderMode.ForDisplay);
                return bitmap;
            }
            catch { bitmap.Dispose(); throw; }
        }
        finally { page.Close(); }
    }

    public void Dispose()
    {
        if (_pdf is { } pdf)
        {
            _pdf = null;
            using (pdf) pdf.Close();
        }
        try { _archive?.Dispose(); }
        finally { _archiveStream?.Dispose(); }
        _archive = null;
        _archiveStream = null;
        _pages.Clear();
    }
}
