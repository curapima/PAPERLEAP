using PAPERLEAP.Online;

public class TestSource : IComicSource
{
    public virtual string Id => "adapter-demo";
    public string Name => "测试漫画源";
    public Uri Website => new("https://example.invalid/");
    public void Dispose() { }
    public Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        Console.WriteLine("Legacy diagnostic");
        return Task.FromResult(new ComicSearchResult([new(Id, $"{keyword}-{offset}-{limit}")], true));
    }
    public Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<OnlineChapter>>([new(comicId + "-1", "第一话", "连载")]);
    public Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<OnlinePage>>([new OnlinePage("1", new Uri(Website, $"{comicId}/{chapterId}.jpg"),
            600, 800, new Dictionary<string,string> { ["Referer"] = Website.AbsoluteUri }) { OfflineKey = "internal" }]);
}

public sealed class OtherSource : TestSource
{
    public override string Id => "adapter-second";
}
