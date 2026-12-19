using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace PAPERLEAP.Rendering;

internal sealed class LumaUpscaler(string resourceName)
{
    // The embedded graph accepts one Gray8 tile with a 24-pixel context on
    // every edge. It crops the context after denoising, before readback.
    private const int Tile = 384;
    private const int Border = 24;
    private const int Input = Tile + Border * 2;
    private const int Output = Tile * 2;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private InferenceSession? _session;
    private volatile bool _unavailable;

    internal bool Unavailable => _unavailable;

    internal byte[]? Run(byte[] gray, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_unavailable) return null;
        Gate.Wait(token);
        try
        {
            if (_unavailable) return null;
            var session = _session ??= CreateSession();
            var result = GC.AllocateUninitializedArray<byte>(width * height * 4);
            var input = new byte[Input * Input];
            var output = new byte[Output * Output];
            using var source = OrtValue.CreateTensorValueFromMemory(input, [1, 1, Input, Input]);
            using var target = OrtValue.CreateTensorValueFromMemory(output, [1, 1, Output, Output]);
            using var options = new RunOptions();
            for (var y = 0; y < height; y += Tile)
            {
                for (var x = 0; x < width; x += Tile)
                {
                    token.ThrowIfCancellationRequested();
                    FillTile(gray, width, height, x, y, input);
                    session.Run(options, session.InputNames, [source], session.OutputNames, [target]);
                    var columns = Math.Min(Output, (width - x) * 2);
                    var rows = Math.Min(Output, (height - y) * 2);
                    for (var row = 0; row < rows; row++)
                    {
                        output.AsSpan(row * Output, columns).CopyTo(result.AsSpan((y * 2 + row) * width * 2 + x * 2));
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning("{0} disabled: {1}", resourceName, ex);
            _unavailable = true;
            _session?.Dispose();
            _session = null;
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private InferenceSession CreateSession()
    {
        using var stream = typeof(LumaUpscaler).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing {resourceName} resource.");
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
