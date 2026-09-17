using System.Windows;
using System.Diagnostics;

namespace PAPERLEAP.Online;

public partial class SourceSettingsWindow : Window
{
    private readonly IConfigurableComicSource _source;
    private readonly SourceSettingsStore _store;
    private readonly CancellationTokenSource _cancellation = new();
    private bool _busy;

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
        if (source.Id is "baozimh" or "manhuagui" or "mangabz" or "manhuaren" or "dm5" or "manhuadui")
        {
            ApiHint.Text = source.Id == "manhuadui"
                ? "旧域名当前未返回漫画书库，此入口待恢复；建议选择其他漫画源。"
                : "填写此漫画站的 HTTPS 地址。原站需要浏览器验证时，可能暂时无法读取。";
            TokenHint.Text = "此源读取公开网页，通常留空即可。浏览器登录状态不会自动导入。";
        }
        if (source.Id == "creativecomic")
            TokenHint.Text = "游客可读公开章节；账号章节可填写自己的原站 Bearer 令牌，权限以原站为准。";
        if (source is IAccountComicSource)
        {
            AccountPanel.Visibility = Visibility.Visible;
            ApiBox.IsReadOnly = true;
            ApiHint.Text = "登录信息只发送到这个原站。切换地区请在漫画源下拉框选择另一条 Komiic 线路。";
            TokenHint.Text = "也可导入浏览器中此站的 komiic-access-token 值。凭据过期时重新登录；不同地区的登录状态分开保存。";
            QuotaText.Text = "游客与账号额度以原站实时返回为准，下载也会消耗图片额度。";
        }
        Closed += (_, _) => { _cancellation.Cancel(); AccountPasswordBox.Clear(); TokenBox.Clear(); };
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        ApiBox.Text = _source.DefaultSettings.ApiBaseUrl;
        TokenBox.Clear();
        ErrorText.Text = "保存后将恢复默认线路和游客模式。";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var settings = new SourceConnectionSettings(ApiBox.Text, TokenBox.Password).Validate();
            var previous = _source.Settings;
            _source.Configure(settings);
            try { _store.Save(_source.Id, _source.Settings); }
            catch { _source.Configure(previous); throw; }
            DialogResult = true;
        }
        catch (Exception exception) { ErrorText.Text = "未能保存：" + exception.Message; }
    }

    private async void Login_Click(object sender, RoutedEventArgs e) => await AccountActionAsync(true);
    private async void Quota_Click(object sender, RoutedEventArgs e) => await AccountActionAsync(false);

    private async Task AccountActionAsync(bool login)
    {
        if (_busy || _source is not IAccountComicSource account) return;
        _busy = true;
        LoginButton.IsEnabled = QuotaButton.IsEnabled = SaveButton.IsEnabled = false;
        ErrorText.Text = "";
        try
        {
            var settings = new SourceConnectionSettings(ApiBox.Text, TokenBox.Password).Validate();
            if (login)
            {
                QuotaText.Text = "正在登录…";
                settings = await account.LoginAsync(EmailBox.Text, AccountPasswordBox.Password, _cancellation.Token);
                _cancellation.Token.ThrowIfCancellationRequested();
                TokenBox.Password = settings.Authorization;
                QuotaText.Text = "已取得登录凭据，正在查询额度；点击保存启用。";
            }
            var quota = await account.GetQuotaAsync(settings, _cancellation.Token);
            _cancellation.Token.ThrowIfCancellationRequested();
            var reset = TimeSpan.FromSeconds(Math.Max(0, quota.ResetInSeconds));
            var resetText = quota.ResetInSeconds > 0 ? $"约 {reset.TotalHours:F1} 小时后重置" : "原站未给出重置倒计时";
            QuotaText.Text = $"原站返回：已用 {quota.Usage} / {quota.Limit} 张，剩余 {Math.Max(0, quota.Limit - quota.Usage)} 张；{resetText}。";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ErrorText.Text = OnlineImageCache.DescribeError(exception); }
        finally
        {
            AccountPasswordBox.Clear();
            _busy = false;
            LoginButton.IsEnabled = QuotaButton.IsEnabled = SaveButton.IsEnabled = true;
        }
    }

    private void Website_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_source.Website.AbsoluteUri) { UseShellExecute = true });
}
