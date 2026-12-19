using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;

namespace PAPERLEAP.Rendering;

internal static class SpanDenoiser
{
    // The embedded graph accepts one Gray8 tile with a 24-pixel context on
    // every edge. It crops the context after denoising, before readback.
    private const int Tile = 384;
    private const int Border = 24;
    private const int Input = Tile + Border * 2;
    private const int Output = Tile * 2;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static InferenceSession? _session;
    private static volatile bool _unavailable;

    internal static bool Unavailable => _unavailable;

    internal static RenderedPage Apply(RenderedPage page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_unavailable || page.Width < 2 || page.Height < 2 ||
            page.Width > 8192 || page.Height > 8192 || (long)page.Width * page.Height > 4_194_304)
        {
            return page;
        }

        Gate.Wait(token);
        try
        {
            if (_unavailable) return page;
            var gray = ToGray(page, token);
            if (gray is null) return page;

            var session = _session ??= CreateSession();
            var width = page.Width * 2;
            var height = page.Height * 2;
            var result = GC.AllocateUninitializedArray<byte>(width * height);
            var input = new byte[Input * Input];
            var output = new byte[Output * Output];
            using var source = OrtValue.CreateTensorValueFromMemory(input, [1, 1, Input, Input]);
            using var target = OrtValue.CreateTensorValueFromMemory(output, [1, 1, Output, Output]);
            using var options = new RunOptions();
            for (var y = 0; y < page.Height; y += Tile)
            {
                for (var x = 0; x < page.Width; x += Tile)
                {
                    token.ThrowIfCancellationRequested();
                    FillTile(gray, page.Width, page.Height, x, y, input);
                    session.Run(options, session.InputNames, [source], session.OutputNames, [target]);
                    var columns = Math.Min(Output, width - x * 2);
                    var rows = Math.Min(Output, height - y * 2);
                    for (var row = 0; row < rows; row++)
                    {
                        output.AsSpan(row * Output, columns).CopyTo(result.AsSpan((y * 2 + row) * width + x * 2));
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, result, width);
            bitmap.Freeze();
            return RenderedPage.FromNative(width, height, width * 4, bitmap, () =>
            {
                var bgra = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
                var bytes = new byte[width * height * 4];
                bgra.CopyPixels(bytes, width * 4, 0);
                return bytes;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning("SPANV2 disabled: {0}", ex);
            _unavailable = true;
            _session?.Dispose();
            _session = null;
            return page;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static InferenceSession CreateSession()
    {
        using var stream = typeof(SpanDenoiser).Assembly.GetManifestResourceStream("spanv2-denoise.onnx")
            ?? throw new InvalidOperationException("Missing SPANV2 resource.");
        var model = new byte[stream.Length];
        stream.ReadExactly(model);
        using var options = new SessionOptions
        {
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        options.AppendExecutionProvider_DML(0);
        options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
        return new InferenceSession(model, options);
    }

    private static byte[]? ToGray(RenderedPage page, CancellationToken token)
    {
        var gray = GC.AllocateUninitializedArray<byte>(page.Width * page.Height);
        if (page.NativeHandle is BitmapSource native && native.Format == PixelFormats.Gray8)
        {
            native.CopyPixels(gray, page.Width, 0);
            return gray;
        }

        var pixels = page.Pixels;
        for (var y = 0; y < page.Height; y++)
        {
            if ((y & 63) == 0) token.ThrowIfCancellationRequested();
            for (var x = 0; x < page.Width; x++)
            {
                var i = y * page.Stride + x * 4;
                var g = pixels[i + 1];
                if (pixels[i + 3] != 255 || Math.Abs(pixels[i] - g) > 10 || Math.Abs(pixels[i + 2] - g) > 10)
                    return null;
                gray[y * page.Width + x] = g;
            }
        }

        return gray;
    }

    private static void FillTile(byte[] pixels, int width, int height, int x, int y, byte[] input)
    {
        Span<int> columns = stackalloc int[Input];
        for (var i = 0; i < Input; i++) columns[i] = Reflect(x + i - Border, width);
        for (var row = 0; row < Input; row++)
        {
            var offset = Reflect(y + row - Border, height) * width;
            for (var i = 0; i < Input; i++) input[row * Input + i] = pixels[offset + columns[i]];
        }
    }

    private static int Reflect(int position, int length)
    {
        var period = 2 * (length - 1);
        var index = Math.Abs(position) % period;
        return Math.Min(index, period - index);
    }
}
