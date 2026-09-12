namespace PAPERLEAP.Sources.Komiic;

// A separate discoverable source keeps both regions available in the source picker.
public sealed class KomiicChinaSource : KomiicSource
{
    public KomiicChinaSource() : this(new HttpClient()) { }
    public KomiicChinaSource(HttpClient client)
        : base(client, "komiic-cn", "Komiic（中国区）", new Uri("https://komiic.cc/")) { }
}
