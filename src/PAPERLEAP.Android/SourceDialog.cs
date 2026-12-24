using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using PAPERLEAP.Online;
using Orientation = Android.Widget.Orientation;

namespace Paperleap.Mobile;

internal sealed partial class OnlineBrowser
{
    private AlertDialog? _accountDialog;

    public async void ShowAccount()
    {
        await SourceProfiles.Ready;
        if (_closed || _accountDialog != null) return;
        var current = _detailBook == null ? _source :
            OnlineBook.Sources.FirstOrDefault(s => s.Id == _detailBook.Source);
        if (current is RemoteSource remote) { ManageRemote(remote); return; }
        if (current is not IConfigurableComicSource source) return;
        var account = source as IAccountComicSource;
        var configured = source.Settings.Authorization.Length != 0;

        var view = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        view.SetPadding(Dp(20), Dp(18), Dp(20), Dp(18));

        var header = Row();
        header.AddView(Label(source.Name, 18, PaperTheme.PrimaryText, true), Flexible(42));
        var close = Outlined("关闭", () => _accountDialog?.Dismiss());
        header.AddView(close, Wrap, Dp(36));
        view.AddView(header, Fill, Wrap);

        var needsReset = SourceProfiles.NeedsReset(source);
        var status = Label(needsReset ? "无法读取凭据，请恢复默认后重新设置。" :
            configured ? "已保存凭据，留空保留原令牌" : "游客模式",
            12.5f, needsReset ? PaperTheme.Danger : PaperTheme.SecondaryText);
        status.SetPadding(0, Dp(6), 0, Dp(12));
        view.AddView(status, Fill, Wrap);
        view.AddView(PaperTheme.Hairline(_activity), new LayoutParams(Fill, Math.Max(1, Dp(1))) { BottomMargin = Dp(10) });

        var scroll = new ScrollView(_activity) { VerticalScrollBarEnabled = false };
        var fields = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        scroll.AddView(fields, Fill, Wrap);
        view.AddView(scroll, new LayoutParams(Fill, Wrap, 1));

        var controls = new List<View>();
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        var busy = false;
        var dialog = _accountDialog = new AlertDialog.Builder(_activity).SetView(view)!.Create()!;
        EditText secret = null!;
        TextView logout = null!;
        EditText? email = null, password = null, endpoint = null;

        if (account != null)
        {
            Heading("登录账号");
            Description($"邮箱登录仅发送到 {source.Website.Host}，不同地区的凭据分开保存。");
            email = Field("邮箱", InputTypes.TextVariationEmailAddress);
            password = Field("密码", InputTypes.TextVariationPassword);
            Pair(("登录并保存", Operation.Login), ("查询额度", Operation.Quota), primaryFirst: true, dangerFirst: false);
            fields.AddView(PaperTheme.Hairline(_activity), new LayoutParams(Fill, Math.Max(1, Dp(1))) { TopMargin = Dp(14), BottomMargin = Dp(6) });
            Heading("或使用令牌");
        }
        else
        {
            Heading("接口地址");
            endpoint = Field("HTTPS 地址", InputTypes.TextVariationUri);
            endpoint.Text = source.Settings.ApiBaseUrl;
            Description("修改地址会清除原令牌。请仅向信任的地址提供新令牌。");
            fields.AddView(PaperTheme.Hairline(_activity), new LayoutParams(Fill, Math.Max(1, Dp(1))) { TopMargin = Dp(8), BottomMargin = Dp(6) });
            Heading("访问令牌");
        }

        Description(AccountSettings.TokenHint(source));
        secret = Field(configured ? "输入新令牌以替换" : "粘贴令牌（选填）", InputTypes.TextVariationPassword);
        var save = Primary("保存设置", () => _ = ApplyAsync(Operation.Save));
        fields.AddView(save, new LayoutParams(Fill, Dp(42)) { TopMargin = Dp(6), BottomMargin = Dp(8) });
        controls.Add(save);
        Description("本机加密保存凭据，不保存登录密码。");
        logout = Pair(("退出账号", Operation.Logout), ("恢复默认", Operation.Reset), primaryFirst: false, dangerFirst: true);
        logout.Enabled = configured;
        if (!configured) logout.Alpha = .45f;

        dialog.Window?.AddFlags(WindowManagerFlags.Secure);
        dialog.Window?.SetSoftInputMode(SoftInput.AdjustResize);
        dialog.DismissEvent += (_, _) =>
        {
            cancel.Cancel();
            cancel.Dispose();
            if (password != null) password.Text = "";
            if (email != null) email.Text = "";
            secret.Text = "";
            _accountDialog = null;
        };
        dialog.Show();

        void Heading(string title)
        {
            var label = Label(title, 14, PaperTheme.PrimaryText, true);
            label.SetPadding(0, Dp(8), 0, Dp(6));
            fields.AddView(label);
        }

        void Description(string text)
        {
            var label = Label(text, 12, PaperTheme.SecondaryText);
            label.SetPadding(0, 0, 0, Dp(8));
            fields.AddView(label);
        }

        EditText Field(string hint, InputTypes variation)
        {
            var input = new EditText(_activity)
            {
                Background = PaperTheme.InputBackground(_activity, 8f),
                TextSize = 14,
                Hint = hint,
                SaveEnabled = false,
                ImportantForAutofill = ImportantForAutofill.No,
                ImeOptions = ImeAction.Done | (ImeAction)ImeFlags.NoPersonalizedLearning
            };
            input.SetSingleLine();
            input.InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions | variation;
            input.SetPadding(Dp(12), 0, Dp(12), 0);
            input.SetTextColor(PaperTheme.PrimaryText);
            input.SetHintTextColor(PaperTheme.MutedText);
            fields.AddView(input, new LayoutParams(Fill, Dp(42)) { BottomMargin = Dp(8) });
            controls.Add(input);
            return input;
        }

        TextView Pair((string Text, Operation Op) first, (string Text, Operation Op) second,
            bool primaryFirst, bool dangerFirst)
        {
            var row = Row();
            var a = primaryFirst
                ? Primary(first.Text, () => _ = ApplyAsync(first.Op))
                : Outlined(first.Text, () => _ = ApplyAsync(first.Op), dangerFirst ? PaperTheme.Danger : null);
            var b = Outlined(second.Text, () => _ = ApplyAsync(second.Op));
            row.AddView(a, Flexible(40));
            row.AddView(b, Flexible(40, 0));
            fields.AddView(row, Fill, Wrap);
            controls.Add(a);
            controls.Add(b);
            return a;
        }

        async Task ApplyAsync(Operation op)
        {
            if (busy || token.IsCancellationRequested) return;
            busy = true;
            if (_activity.GetSystemService(Context.InputMethodService) is InputMethodManager keyboard)
                keyboard.HideSoftInputFromWindow(view.WindowToken, 0);
            foreach (var control in controls) control.Enabled = false;
            var saving = false;
            try
            {
                SourceConnectionSettings settings;
                status.SetTextColor(PaperTheme.SecondaryText);
                if (op == Operation.Login)
                {
                    status.Text = "正在登录…";
                    var login = account!.LoginAsync(email!.Text ?? "", password!.Text ?? "", token);
                    password.Text = "";
                    settings = await login;
                }
                else if (op == Operation.Logout) settings = AccountSettings.Logout(source);
                else if (op == Operation.Reset) settings = source.DefaultSettings;
                else
                {
                    settings = AccountSettings.Prepare(source, endpoint?.Text ?? source.Settings.ApiBaseUrl, secret.Text ?? "");
                    if (op == Operation.Quota)
                    {
                        status.Text = "正在查询图片额度…";
                        var result = await account!.GetQuotaAsync(settings, token);
                        token.ThrowIfCancellationRequested();
                        var reset = result.ResetInSeconds > 0 ? $"，约 {result.ResetInSeconds / 3600d:F1} 小时后重置" : "";
                        status.SetTextColor(PaperTheme.PrimaryText);
                        status.Text = $"已用 {result.Usage} / {result.Limit} 张，剩余 {Math.Max(0, result.Limit - result.Usage)} 张{reset}";
                        return;
                    }
                }

                token.ThrowIfCancellationRequested();
                saving = true;
                dialog.SetCancelable(false);
                close.Enabled = false;
                status.Text = "正在保存…";
                Downloads.Pause(source: source.Id);
                await SourceProfiles.SaveAsync(source, settings);
                if (_closed) return;
                dialog.Dismiss();
                Toast.MakeText(_activity, op switch
                {
                    Operation.Login => "登录成功",
                    Operation.Logout => "已退出当前图源账号",
                    Operation.Reset => "已恢复默认线路和游客模式",
                    _ => "已保存图源设置"
                }, ToastLength.Short)?.Show();
                if (_detailBook is { } entry)
                {
                    _searched = false;
                    Open(_lookup(entry.Id) ?? entry, false);
                }
                else Search();
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                status.SetTextColor(PaperTheme.Danger);
                status.Text = saving ? "无法保存到本机，请检查设备存储或恢复默认设置。" :
                    error is ArgumentException ? error.Message :
                    op == Operation.Login ? "登录失败，请检查邮箱、密码和网络连接。" : "额度查询失败，请检查网络或重新登录。";
            }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    if (password != null) password.Text = "";
                    foreach (var control in controls) control.Enabled = true;
                    logout.Enabled = configured;
                    close.Enabled = true;
                    dialog.SetCancelable(true);
                }
                busy = false;
            }
        }
    }

    private enum Operation { Login, Quota, Save, Logout, Reset }
}
