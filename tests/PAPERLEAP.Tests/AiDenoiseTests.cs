using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;

namespace PAPERLEAP.Tests;

public sealed class AiDenoiseTests
{
    [Fact]
    public async Task AiCache_IsSharedWithPrefetchButNotOriginalOrSharpenedPages()
    {
        var calls = 0;
        using var service = new PageRenderService(new SampleDocument(), aiProcessor: (page, request, token) =>
        {
            calls++;
            return new RenderedPage(page.Width * 2, 2, page.Width * 8, new byte[page.Width * 16]);
        });
        var layout = new PageLayoutSettings(800, 1000, FitMode.FitPage, 1, 1, AiDenoise: true);
        var request = RenderRequest.ForReader(0, 512, 640, layout, RenderPriority.Prefetch);
        Assert.True(request.AiDenoise);
        Assert.False(request.EnhanceMonochrome);
        var ai = await service.GetAsync(request, default);
        Assert.Equal(1024, ai.Page.Width);
        Assert.True((await service.GetAsync(request with { Priority = RenderPriority.Immediate }, default)).CacheHit);
        var original = await service.GetAsync(RenderRequest.FullPage(0, 512), default);
        Assert.False(original.CacheHit);
        Assert.Equal(512, original.Page.Width);
        var traditional = request with { Flags = RenderFlags.EnhanceMonochrome | RenderFlags.Annotations };
        Assert.False((await service.GetAsync(traditional, default)).CacheHit);
        Assert.False((await service.GetAsync(request with { Purpose = RenderPurpose.Thumbnail }, default)).Request.AiDenoise);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ColorAndOversizePages_BypassInferenceAndCancellationIsRespected()
    {
        var pixels = new byte[16 * 16 * 4];
        Array.Fill(pixels, (byte)255);
        for (var i = 0; i < pixels.Length; i += 4) pixels[i] = 0;
        var color = new RenderedPage(16, 16, 64, pixels);
        var request = RenderRequest.FullPage(0, 16) with { Flags = RenderFlags.AiDenoise };
        Assert.Same(color, ComicPageProcessor.Apply(color, request, default));
        var large = RenderedPage.FromNative(4096, 4096, 16384, new object(), () => throw new InvalidOperationException());
        Assert.Same(large, ComicPageProcessor.Apply(large, request, default));
        Assert.Throws<OperationCanceledException>(() => ComicPageProcessor.Apply(color, request, new CancellationToken(true)));
    }

    [Fact]
    public void ModelIsEmbeddedAndPreferenceRoundTrips()
    {
        using var model = typeof(ComicPageProcessor).Assembly.GetManifestResourceStream("spanv2-denoise.onnx");
        Assert.NotNull(model);
        Assert.True(model.Length > 0);
        var serialized = System.Text.Json.JsonSerializer.Serialize(new UserPreferences { AiDenoise = true });
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<UserPreferences>(serialized)!.Sanitize().AiDenoise);
        Assert.False(new UserPreferences().AiDenoise);
    }

    private sealed class SampleDocument : IPagedDocument
    {
        public string FilePath => "fixture";
        public DocumentSnapshot Snapshot { get; } = new("fixture", 0, default, [new(0, new(512, 640))]);
        public Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken)
        {
            var width = request.TargetPixelWidth;
            return Task.FromResult(new RenderedPage(width, 1, width * 4, new byte[width * 4]));
        }

        public void Dispose() { }
    }
}
