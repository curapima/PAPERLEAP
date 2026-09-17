using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public static class WebSources
{
    public static IReadOnlyList<IComicSource> Create() =>
        [new BaoziSource(), new ManhuaguiSource(), new MangaBzSource(), new ManhuarenSource(),
         new Dm5Source(), new ManhuaduiSource(), new CreativeComicSource(), new MangaDexSource()];
}
