using Android.Graphics;
using Microsoft.ML.OnnxRuntime;

namespace Paperleap.Mobile;

// Both models use Gray8 with a reflected border. The original is immediately
// visible while a single inference worker processes just the current spread.
internal static class PageEnhancer
{
    private static readonly SemaphoreSlim Lane = new(1, 1);
    private static InferenceSession? _session;
    private static Quality _loaded;

    public static async Task<Bitmap?> EnhanceAsync(Bitmap page, Quality mode, CancellationToken token)
    {
        await Lane.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => Enhance(page, mode, token), token).ConfigureAwait(false); }
        finally { Lane.Release(); }
    }

    public static void Trim()
    {
        if (!Lane.Wait(0)) return;
        _ = Task.Run(() =>
        {
            try
            {
                _session?.Dispose();
                _session = null;
            }
            finally { Lane.Release(); }
        });
    }

    private static InferenceSession Session(Quality mode)
    {
        if (_session != null && _loaded == mode) return _session;
        _session?.Dispose();
        _session = null;
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
            EnableCpuMemArena = false,
            EnableMemoryPattern = false
        };
        using var stream = Application.Context.Assets!.Open(mode == Quality.ComicHD
            ? "models/comic-hd.onnx" : "models/spanv2-denoise.onnx");
        using var data = new MemoryStream();
        stream.CopyTo(data);
        _loaded = mode;
        return _session = new InferenceSession(data.ToArray(), options);
    }

    private static Bitmap? Enhance(Bitmap page, Quality mode, CancellationToken token)
    {
        int width = page.Width, height = page.Height;
        // Bound the number of model invocations and the output raster. Do not
        // replace a high resolution original with a lower resolution AI image.
        double factor = mode == Quality.Sharpen ? 1 : Math.Min(1,
            Math.Min(1152d / Math.Max(width, height), 768d / Math.Min(width, height)));
        int w = Math.Max(1, (int)Math.Round(width * factor));
        int h = Math.Max(1, (int)Math.Round(height * factor));
        using var reduced = w == width && h == height ? null : Bitmap.CreateScaledBitmap(page, w, h, true);
        int[] input = new int[w * h];
        (reduced ?? page).GetPixels(input, 0, w, 0, 0, w, h);
        var gray = Luminance.Extract(input, mode != Quality.ComicHD, token);
        if (gray == null) return null;
        if (mode == Quality.Sharpen)
        {
            Luminance.Sharpen(input, gray, w, h, token);
            return Bitmap.CreateBitmap(input, w, h, Bitmap.Config.Argb8888!);
        }

        var session = Session(mode);
        const int size = Luminance.Input;
        var tile = new byte[size * size];
        using var tensor = OrtValue.CreateTensorValueFromMemory(tile, [1, 1, size, size]);
        using var options = new RunOptions();
        var result = new byte[4 * w * h];
        for (int y = 0; y < h; y += Luminance.Tile)
        for (int x = 0; x < w; x += Luminance.Tile)
        {
            token.ThrowIfCancellationRequested();
            Luminance.Fill(gray, w, h, x, y, tile);
            using var output = session.Run(options, ["pixels"], [tensor], ["enhanced"]);
            var values = output.First().GetTensorDataAsSpan<byte>();
            int cols = Math.Min(Luminance.Output, 2 * (w - x)), rows = Math.Min(Luminance.Output, 2 * (h - y));
            for (int r = 0; r < rows; r++)
                values.Slice(r * Luminance.Output, cols).CopyTo(result.AsSpan((2 * y + r) * 2 * w + 2 * x, cols));
        }
        token.ThrowIfCancellationRequested();
        int dw = Math.Max(2 * w, width), dh = Math.Max(2 * h, height);
        using var scaled = dw == width && dh == height ? null : Bitmap.CreateScaledBitmap(page, dw, dh, true);
        int[] pixels = new int[dw * dh];
        (scaled ?? page).GetPixels(pixels, 0, dw, 0, 0, dw, dh);
        for (int y = 0; y < dh; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y * (2 * h) / dh * (2 * w);
            for (int x = 0; x < dw; x++)
            {
                int offset = y * dw + x;
                pixels[offset] = Luminance.Adjust(pixels[offset], result[row + x * (2 * w) / dw], mode == Quality.ComicHD);
            }
        }
        return Bitmap.CreateBitmap(pixels, dw, dh, Bitmap.Config.Argb8888!);
    }
}
