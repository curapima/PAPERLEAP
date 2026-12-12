using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public static class WebSources
{
    public static IReadOnlyList<IComicSource> Create() =>
        [new BaoziSource(), new GodaSource(), new MkzhanSource(), new DongmanmanhuaSource(),
         new ManhuaguiSource(), new MangaBzSource(), new ManhuarenSource(), new Dm5Source(),
         new CreativeComicSource(), new MangaDexSource(), new WeebCentralSource(), new RawkumaSource()];
}
