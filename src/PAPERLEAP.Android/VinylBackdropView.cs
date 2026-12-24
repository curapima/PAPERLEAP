using System.Buffers;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.Animations;

namespace Paperleap.Mobile;

// Android port of desktop CoverVinyl + LibraryBackdrop: concentric groove print carved
// from the active book cover on #F8F8F8 paper with soft reading-surface vignettes.
internal sealed class VinylBackdropView : View
{
    private const int Paper = 248;
    private const double GrooveSpacing = 3.0;
    private const double MinLineWidth = 0.95;
    private const double MaxLineWidth = 1.48;
    private const double InkStrength = 0.42;

    private readonly Paint _bitmapPaint = new(PaintFlags.FilterBitmap);
    private readonly Paint _vignettePaint = new();
    private readonly Rect _dst = new();
    private LinearGradient? _verticalWash, _horizontalWash;
    private Bitmap? _previous, _current;
    private string? _key;
    private (string Key, int[] Pixels, int Width, int Height)? _pendingSource;
    private CancellationTokenSource? _work;
    private long _fadeStart;
    private bool _fading;
    private const long FadeMs = 320;

    public VinylBackdropView(Context context) : base(context)
    {
        SetBackgroundColor(PaperTheme.BackdropPaper);
    }

    public void Clear()
    {
        CancelWork();
        _key = null;
        _pendingSource = null;
        Recycle(ref _previous);
        Recycle(ref _current);
        _fading = false;
        Invalidate();
    }

    public void Show(string key, Bitmap? source)
    {
        if (source == null || source.IsRecycled) return;
        if (_key == key && (_current != null || _work != null)) return;

        // Snapshot pixels immediately on the UI thread so caller Bitmap disposal never races.
        int srcW = Math.Min(256, source.Width);
        int srcH = Math.Min(2 * srcW, source.Height);
        if (srcW <= 0 || srcH <= 0) return;
        int cropX = Math.Max(0, (source.Width - srcW) / 2);
        int cropY = Math.Max(0, (source.Height - srcH) / 5);
        srcW = Math.Min(srcW, source.Width - cropX);
        srcH = Math.Min(srcH, source.Height - cropY);
        var argb = new int[srcW * srcH];
        try
        {
            source.GetPixels(argb, 0, srcW, cropX, cropY, srcW, srcH);
        }
        catch (Exception) { return; }

        _key = key;
        if (Width <= 0 || Height <= 0)
        {
            _pendingSource = (key, argb, srcW, srcH);
            return;
        }
        _pendingSource = null;
        RenderSnapshot(key, argb, srcW, srcH);
    }

    private void RenderSnapshot(string key, int[] argb, int srcW, int srcH)
    {
        CancelWork();
        if (Width <= 0 || Height <= 0) return;

        var density = Resources!.DisplayMetrics!.Density;
        var scale = Math.Min(1.0, 680.0 / Math.Max(1, Math.Min(Width, Height)));
        var outW = Math.Clamp((int)Math.Round(Width * scale), 64, 900);
        var outH = Math.Clamp((int)Math.Round(Height * scale), 64, 1600);
        var grooveScale = Math.Max(0.75, density * scale);

        var cts = _work = new CancellationTokenSource();
        var token = cts.Token;
        _ = Task.Run(() => GeneratePrint(argb, srcW, srcH, outW, outH, grooveScale, token), token)
            .ContinueWith(task =>
            {
                if (task.IsCanceled || task.IsFaulted || task.Result == null) return;
                var result = task.Result;
                Post(() =>
                {
                    if (_work != cts || _key != key)
                    {
                        result.Recycle();
                        return;
                    }
                    _work = null;
                    cts.Dispose();
                    Recycle(ref _previous);
                    _previous = _current;
                    _current = result;
                    _fadeStart = AnimationUtils.CurrentAnimationTimeMillis();
                    _fading = true;
                    Invalidate();
                });
            }, TaskScheduler.Default);
    }

    private static Bitmap? GeneratePrint(int[] argb, int srcW, int srcH, int width, int height,
        double pixelScale, CancellationToken token)
    {
        var src = ArrayPool<byte>.Shared.Rent(srcW * srcH * 4);
        var output = ArrayPool<int>.Shared.Rent(width * height);
        try
        {
            for (var i = 0; i < argb.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var px = argb[i];
                var a = (px >> 24) & 0xFF;
                var r = (px >> 16) & 0xFF;
                var g = (px >> 8) & 0xFF;
                var b = px & 0xFF;
                var pr = (r * a + 127) / 255;
                var pg = (g * a + 127) / 255;
                var pb = (b * a + 127) / 255;
                var luma = (77 * pr + 150 * pg + 29 * pb + 128) >> 8;
                var paper = (Paper * (255 - a) + 127) / 255;
                var p = i * 4;
                src[p] = (byte)Math.Min(255, pb + paper);
                src[p + 1] = (byte)Math.Min(255, pg + paper);
                src[p + 2] = (byte)Math.Min(255, pr + paper);
                src[p + 3] = (byte)Math.Max(0, a - luma);
            }

            var ratio = Math.Min((double)srcW / width, (double)srcH / height);
            var left = (srcW - width * ratio) / 2.0;
            var top = (srcH - height * ratio) * 0.15;
            var centerX = width * 0.375;
            var centerY = height * 1.375;
            var pitch = GrooveSpacing * pixelScale;
            var minHalfWidth = MinLineWidth * pixelScale / 2.0;
            var halfWidthPerTone = (MaxLineWidth - MinLineWidth) * pixelScale / (2.0 * 255.0);
            var srcStride = srcW * 4;
            var paperColor = unchecked((int)0xFFF8F8F8);

            var colStart = new int[width];
            var colEnd = new int[width];
            var colWeight = new int[width];
            for (var x = 0; x < width; x++)
            {
                var pos = Math.Clamp(left + (x + 0.5) * ratio - 0.5, 0, srcW - 1);
                var s = (int)pos;
                colStart[x] = s * 4;
                colEnd[x] = Math.Min(s + 1, srcW - 1) * 4;
                colWeight[x] = (int)((pos - s) * 256);
            }

            for (var y = 0; y < height; y++)
            {
                if ((y & 15) == 0) token.ThrowIfCancellationRequested();
                var rPos = Math.Clamp(top + (y + 0.5) * ratio - 0.5, 0, srcH - 1);
                var rs = (int)rPos;
                var rowStart = rs * srcStride;
                var rowEnd = Math.Min(rs + 1, srcH - 1) * srcStride;
                var rowWeight = (int)((rPos - rs) * 256);
                var invRow = 256 - rowWeight;
                var dy = y - centerY;
                var rowOut = y * width;

                for (var x = 0; x < width; x++)
                {
                    var cs = colStart[x];
                    var ce = colEnd[x];
                    var cw = colWeight[x];
                    var invCol = 256 - cw;

                    var tUpper = src[rowStart + cs + 3] * invCol + src[rowStart + ce + 3] * cw;
                    var tLower = src[rowEnd + cs + 3] * invCol + src[rowEnd + ce + 3] * cw;
                    var tone = (tUpper * invRow + tLower * rowWeight) >> 16;

                    if (tone <= 8)
                    {
                        output[rowOut + x] = paperColor;
                        continue;
                    }

                    var dx = x - centerX;
                    var turns = Math.Sqrt(dx * dx + dy * dy) / pitch;
                    var distance = Math.Abs(turns - Math.Round(turns)) * pitch;
                    var halfWidth = minHalfWidth + tone * halfWidthPerTone;
                    var coverage = Math.Clamp(halfWidth + 0.5 - distance, 0.0, 1.0) * InkStrength;
                    if (coverage <= 0.0)
                    {
                        output[rowOut + x] = paperColor;
                        continue;
                    }

                    var b = ((src[rowStart + cs] * invCol + src[rowStart + ce] * cw) * invRow +
                             (src[rowEnd + cs] * invCol + src[rowEnd + ce] * cw) * rowWeight) >> 16;
                    var g = ((src[rowStart + cs + 1] * invCol + src[rowStart + ce + 1] * cw) * invRow +
                             (src[rowEnd + cs + 1] * invCol + src[rowEnd + ce + 1] * cw) * rowWeight) >> 16;
                    var r = ((src[rowStart + cs + 2] * invCol + src[rowStart + ce + 2] * cw) * invRow +
                             (src[rowEnd + cs + 2] * invCol + src[rowEnd + ce + 2] * cw) * rowWeight) >> 16;

                    var rr = (int)Math.Round(Paper + (r - Paper) * coverage);
                    var gg = (int)Math.Round(Paper + (g - Paper) * coverage);
                    var bb = (int)Math.Round(Paper + (b - Paper) * coverage);
                    output[rowOut + x] = unchecked((int)0xFF000000) | (rr << 16) | (gg << 8) | bb;
                }
            }

            token.ThrowIfCancellationRequested();
            var bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!)!;
            bitmap.SetPixels(output, 0, width, 0, 0, width, height);
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(src);
            ArrayPool<int>.Shared.Return(output);
        }
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        if (w <= 0 || h <= 0) return;
        _verticalWash = new LinearGradient(0, 0, 0, h,
            [Color.ParseColor("#B8F8F8F8"), Color.ParseColor("#42F8F8F8"),
             Color.ParseColor("#B0F8F8F8"), Color.ParseColor("#96F8F8F8")],
            [0f, 0.28f, 0.64f, 1f], Shader.TileMode.Clamp!);
        _horizontalWash = new LinearGradient(0, 0, w, 0,
            [Color.ParseColor("#9CF8F8F8"), Color.ParseColor("#36F8F8F8"),
             Color.ParseColor("#1AF8F8F8")],
            [0f, 0.42f, 1f], Shader.TileMode.Clamp!);

        if (_pendingSource is { } pending)
        {
            _pendingSource = null;
            RenderSnapshot(pending.Key, pending.Pixels, pending.Width, pending.Height);
        }
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        _dst.Set(0, 0, Width, Height);
        if (_fading)
        {
            var elapsed = AnimationUtils.CurrentAnimationTimeMillis() - _fadeStart;
            var t = Math.Clamp(elapsed / (float)FadeMs, 0f, 1f);
            if (_previous is { IsRecycled: false })
            {
                _bitmapPaint.Alpha = 255;
                canvas.DrawBitmap(_previous, null, _dst, _bitmapPaint);
            }
            if (_current is { IsRecycled: false })
            {
                _bitmapPaint.Alpha = (int)Math.Round(t * 255f);
                canvas.DrawBitmap(_current, null, _dst, _bitmapPaint);
            }
            if (t < 1f) PostInvalidateOnAnimation();
            else
            {
                _fading = false;
                Recycle(ref _previous);
            }
        }
        else if (_current is { IsRecycled: false })
        {
            _bitmapPaint.Alpha = 255;
            canvas.DrawBitmap(_current, null, _dst, _bitmapPaint);
        }

        if (_verticalWash != null)
        {
            _vignettePaint.SetShader(_verticalWash);
            canvas.DrawRect(0, 0, Width, Height, _vignettePaint);
        }
        if (_horizontalWash != null)
        {
            _vignettePaint.SetShader(_horizontalWash);
            canvas.DrawRect(0, 0, Width, Height, _vignettePaint);
        }
    }

    protected override void OnDetachedFromWindow()
    {
        CancelWork();
        base.OnDetachedFromWindow();
    }

    private void CancelWork()
    {
        _work?.Cancel();
        _work?.Dispose();
        _work = null;
    }

    private static void Recycle(ref Bitmap? bitmap)
    {
        if (bitmap == null) return;
        if (!bitmap.IsRecycled) bitmap.Recycle();
        bitmap = null;
    }
}
