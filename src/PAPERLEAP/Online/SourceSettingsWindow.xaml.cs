using System.Windows;

namespace PAPERLEAP.Online;

public partial class SourceSettingsWindow : Window
{
    private readonly IConfigurableComicSource _source;
    private readonly SourceSettingsStore _store;

    public SourceSettingsWindow(IConfigurableComicSource source, SourceSettingsStore store)
    {
        InitializeComponent();
        _source = source;
        _store = store;
        Title = source.Name + " — 源设置";
        Heading.Text = source.Name;
        ApiBox.Text = source.Settings.ApiBaseUrl;
        TokenBox.Password = source.Settings.Authorization;
        TokenHint.Text = $"填写原站 Authorization 请求头（{source.AuthorizationScheme} …），也可以只粘贴令牌部分。";
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        ApiBox.Text = _source.DefaultSettings.ApiBaseUrl;
        TokenBox.Clear();
        ErrorText.Text = "保存后将恢复默认线路和游客模式。";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = new SourceConnectionSettings(ApiBox.Text, TokenBox.Password).Validate();
            _store.Save(_source.Id, settings);
            _source.Configure(settings);
            DialogResult = true;
        }
        catch (Exception exception) { ErrorText.Text = "未能保存：" + exception.Message; }
    }
}
