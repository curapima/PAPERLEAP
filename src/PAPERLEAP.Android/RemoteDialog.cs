using System.Text.Json;
using Android.Content;
using Android.Text;
using Android.Views;

namespace Paperleap.Mobile;

internal sealed partial class OnlineBrowser
{
    private static ISharedPreferences Custom => Application.Context.GetSharedPreferences("sources", FileCreationMode.Private)!;
    internal static IEnumerable<RemoteSource> LoadCustom()
    {
        Dictionary<string, string>? saved;
        try { saved = JsonSerializer.Deserialize<Dictionary<string, string>>(Custom.GetString("custom", "{}")!); }
        catch (JsonException) { yield break; }
        if (saved == null) yield break;
        foreach (var pair in saved)
        {
            RemoteSource source;
            try { source = new RemoteSource(pair.Value, pair.Key); }
            catch (ArgumentException) { continue; }
            yield return source;
        }
    }

    private static void SaveCustom()
    {
        var custom = OnlineBook.Sources.OfType<RemoteSource>().ToDictionary(c => c.Website.AbsoluteUri, c => c.Name);
        Custom.Edit()!.PutString("custom", JsonSerializer.Serialize(custom))!.Apply();
    }

    private void SelectSource(PAPERLEAP.Online.IComicSource source)
    {
        if (_closed) return;
        _source = source;
        _sourcePicker.Text = source.Name + " ▾";
        _activity.GetPreferences(FileCreationMode.Private)?.Edit()?.PutString("source", source.Id)?.Apply();
        Search();
    }

    private void AddRemote()
    {
        var view = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        view.SetPadding(Dp(20), Dp(12), Dp(20), Dp(8));
        var hint = Label("仅添加可信的 PAPERLEAP v1 JSON 服务。搜索词、作品和章节编号会发送到这个接口。", 12.5f, PaperTheme.SecondaryText);
        hint.SetPadding(0, 0, 0, Dp(12));
        view.AddView(hint);

        var name = new EditText(_activity)
        {
            Hint = "图源名称",
            TextSize = 14,
            Background = PaperTheme.InputBackground(_activity, 8f)
        };
        var address = new EditText(_activity)
        {
            Hint = "https://…",
            TextSize = 14,
            Background = PaperTheme.InputBackground(_activity, 8f)
        };
        foreach (var field in new[] { name, address })
        {
            field.SetSingleLine();
            field.SetTextColor(PaperTheme.PrimaryText);
            field.SetHintTextColor(PaperTheme.MutedText);
            field.SetPadding(Dp(12), 0, Dp(12), 0);
        }
        address.InputType = InputTypes.ClassText | InputTypes.TextVariationUri;
        view.AddView(name, new LayoutParams(Fill, Dp(42)) { BottomMargin = Dp(10) });
        view.AddView(address, new LayoutParams(Fill, Dp(42)));
        var scroll = new ScrollView(_activity);
        scroll.AddView(view);
        var dialog = new AlertDialog.Builder(_activity).SetTitle("添加自定义图源")!.SetView(scroll)!
            .SetNegativeButton("取消", (_, _) => { })!.SetPositiveButton("添加", (_, _) => { })!.Create()!;
        dialog.Show();
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            try
            {
                var source = new RemoteSource(name.Text ?? "", address.Text ?? "");
                if (OnlineBook.Sources.Any(s => s.Id == source.Id || s.Name == source.Name))
                {
                    source.Dispose();
                    address.Error = "同名图源或接口已存在。";
                    return;
                }
                OnlineBook.Sources = [.. OnlineBook.Sources, source];
                SaveCustom();
                dialog.Dismiss();
                SelectSource(source);
            }
            catch (ArgumentException error) { address.Error = error.Message; }
        };
    }

    private void ManageRemote(RemoteSource source)
    {
        new AlertDialog.Builder(_activity).SetTitle(source.Name)!
            .SetMessage($"自定义图源\n{source.Website.AbsoluteUri}\n\n移除后将停止该源下载。阅读记录和离线文件保留，重新添加同一地址后可用。")!
            .SetNegativeButton("移除图源", (_, _) =>
            {
                Downloads.Pause(source: source.Id);
                OnlineBook.Sources = OnlineBook.Sources.Where(s => s != source).ToArray();
                SaveCustom();
                source.Dispose();
                if (_detail != null) Back();
                SelectSource(OnlineBook.Sources[0]);
            })!.SetPositiveButton("关闭", (_, _) => { })!.Show();
    }
}
