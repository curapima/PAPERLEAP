using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using RowParams = Android.Widget.LinearLayout.LayoutParams;

namespace Paperleap.Mobile;

internal sealed partial class ReaderView
{
    private static readonly Color[] Themes = [Color.Rgb(13, 11, 17), Color.White, Color.Rgb(245, 233, 205)];
    private static readonly string[] Qualities = ["原图", "黑白增强", "漫画高清", "AI 降噪"];
    private TextView _settings = null!;
    private int _theme, _margin, _portraitMargin;
    private bool _volumeKeys, _warned, _vertical, _balanceEdges, _settingsBusy;
    private Quality _quality;

    private void LoadOptions()
    {
        _theme = Math.Clamp(_prefs.GetInt("theme", 0), 0, Themes.Length - 1);
        _margin = Math.Clamp(_prefs.GetInt("margin", 0), 0, 30);
        _portraitMargin = Math.Clamp(_prefs.GetInt("portraitMargin", 0), 0, 30);
        _balanceEdges = _prefs.GetBoolean("balanceEdges", true);
        ApplyMargins();
        _quality = (Quality)Math.Clamp(_prefs.GetInt("quality", 0), 0, 3);
        _volumeKeys = _prefs.GetBoolean("volume", false);
        _vertical = _prefs.GetBoolean("vertical", false);
        _surface.VerticalTurns = _vertical;
        SetBackgroundColor(Themes[_theme]);
    }

    private void ApplyMargins() => _surface.SetMargins(_margin / 200f, _portraitMargin / 200f, _balanceEdges);

    private void SetSettingsBusy(bool busy)
    {
        if (_settingsBusy == busy) return;
        _settingsBusy = busy;
        _settings.Text = busy ? "处理中" : "设置";
    }

    private Task? ResetSettingsLabel()
    {
        SetSettingsBusy(false);
        return null;
    }

    private async Task EnhanceAsync(CancellationToken token)
    {
        SetSettingsBusy(false);
        if (_quality == Quality.Original) return;
        try
        {
            await Task.Delay(220, token);
            SetSettingsBusy(true);
            await _surface.EnhanceAsync(_quality, token);
            if (!token.IsCancellationRequested) SetSettingsBusy(false);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            SetSettingsBusy(false);
            if (!_warned) Toast.MakeText(Context, "当前设备无法增强此页，已显示原图。", ToastLength.Short)?.Show();
            _warned = true;
        }
    }

    private void SetQuality(Quality mode)
    {
        if (_quality == mode) return;
        _quality = mode;
        _prefs.Edit()!.PutInt("quality", (int)mode)!.Apply();
        Show(_page);
    }

    private void Jump()
    {
        var input = new EditText(Context)
        {
            InputType = InputTypes.ClassNumber, Hint = $"1 – {_count}", Text = (_page + 1).ToString(),
            ImeOptions = ImeAction.Go
        };
        input.SetSingleLine();
        input.SelectAll();
        var wrap = new FrameLayout(Context!);
        wrap.SetPadding(Dp(20), Dp(10), Dp(20), 0);
        wrap.AddView(input);
        var dialog = new AlertDialog.Builder(Context!).SetTitle("跳转到第几页？")!.SetView(wrap)!
            .SetPositiveButton("跳转", (_, _) => { })!.SetNegativeButton("取消", (_, _) => { })!.Create()!;
        dialog.Window?.SetSoftInputMode(SoftInput.StateAlwaysVisible);
        dialog.Show();
        input.RequestFocus();
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) => Go();
        input.EditorAction += (_, e) => { if (e.ActionId == ImeAction.Go) { e.Handled = true; Go(); } };

        void Go()
        {
            if (!int.TryParse(input.Text, out int page) || page < 1 || page > _count)
            {
                input.Error = $"请输入 1 到 {_count} 之间的页码";
                return;
            }
            dialog.Dismiss();
            Show(page - 1);
        }
    }

    private void Settings()
    {
        var scroll = new ScrollView(Context);
        var body = new LinearLayout(Context) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(18), Dp(4), Dp(18), Dp(8));
        scroll.AddView(body);
        var ink = Color.Rgb(54, 40, 65);
        var rose = Color.Rgb(170, 45, 85);
        var faint = Color.Rgb(246, 236, 240);
        Section("阅读背景");
        Choices(["暗夜", "纸白", "暖纸"], _theme, i =>
        {
            _theme = i;
            SetBackgroundColor(Themes[i]);
            _prefs.Edit()!.PutInt("theme", i)!.Apply();
        });
        Section("画质");
        Choices(Qualities, (int)_quality, i => SetQuality((Quality)i), 2);
        var note = Label("高清与 AI 降噪在本机计算，较耗电。黑白增强和降噪会跳过彩页。", 12, Color.Rgb(114, 98, 119));
        note.Gravity = GravityFlags.Left;
        note.SetPadding(0, Dp(6), 0, 0);
        body.AddView(note, Fill, Wrap);
        MarginSlider("竖屏左右留白", "portraitMargin", _portraitMargin, value => _portraitMargin = value);
        Toggle("竖屏单页自动去除单侧白边", _balanceEdges, enabled =>
        {
            _balanceEdges = enabled;
            ApplyMargins();
            _prefs.Edit()!.PutBoolean("balanceEdges", enabled)!.Apply();
        });
        MarginSlider("横屏整页留白", "margin", _margin, value => _margin = value);
        Toggle("音量键翻页", _volumeKeys, enabled =>
        {
            _volumeKeys = enabled;
            _prefs.Edit()!.PutBoolean("volume", enabled)!.Apply();
        });
        Toggle("上下轻扫翻页", _vertical, enabled =>
        {
            _surface.VerticalTurns = _vertical = enabled;
            _prefs.Edit()!.PutBoolean("vertical", enabled)!.Apply();
        });
        new AlertDialog.Builder(Context!).SetTitle("阅读设置")!.SetView(scroll)!
            .SetPositiveButton("完成", (_, _) => { })!.Show();

        void MarginSlider(string title, string key, int value, Action<int> changed)
        {
            string Caption(int progress) => $"{title}    每侧 {progress * .5f:0.#}%";
            var label = Section(Caption(value));
            var seek = new SeekBar(Context) { Max = 30, Progress = value, ContentDescription = title };
            seek.ProgressChanged += (_, args) =>
            {
                if (!args.FromUser) return;
                changed(args.Progress);
                label.Text = Caption(args.Progress);
                ApplyMargins();
                _prefs.Edit()!.PutInt(key, args.Progress)!.Apply();
            };
            body.AddView(seek, Fill, Dp(44));
        }

        TextView Section(string title)
        {
            var label = Label(title, 15, ink);
            label.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
            label.Gravity = GravityFlags.CenterVertical;
            body.AddView(label, Fill, Dp(40));
            return label;
        }

        void Toggle(string title, bool value, Action<bool> changed)
        {
            var option = new Switch(Context) { Text = title, Checked = value, TextSize = 15 };
            option.SetTextColor(ink);
            option.CheckedChange += (_, e) => changed(e.IsChecked);
            body.AddView(option, Fill, Dp(48));
        }

        void Choices(string[] names, int selected, Action<int> apply, int columns = 3)
        {
            var buttons = new List<TextView>();
            LinearLayout line = null!;
            for (int i = 0; i < names.Length; i++)
            {
                if (i % columns == 0)
                {
                    line = new LinearLayout(Context);
                    body.AddView(line, Fill, Dp(48));
                }
                var index = i;
                var button = Label(names[i], 14, ink);
                button.Focusable = true;
                button.Click += (_, _) => { Select(index); apply(index); };
                buttons.Add(button);
                line.AddView(button, new RowParams(0, Dp(43), 1) { RightMargin = Dp(4) });
            }
            Select(selected);

            void Select(int index)
            {
                for (int j = 0; j < buttons.Count; j++)
                {
                    buttons[j].Selected = index == j;
                    buttons[j].SetTextColor(index == j ? Color.White : ink);
                    buttons[j].Background = Rounded(index == j ? rose : faint, 14);
                }
            }
        }
    }

    public bool HandleKey(KeyEvent e)
    {
        if (_closed) return false;
        var key = e.KeyCode;
        bool down = e.Action == KeyEventActions.Down;
        bool once = down && e.RepeatCount == 0;
        switch (key)
        {
            case Keycode.VolumeDown when _volumeKeys:
            case Keycode.PageDown: case Keycode.ButtonR1: case Keycode.ButtonA: case Keycode.Space:
                if (once) Turn(e.IsShiftPressed ? _rtl : !_rtl);
                break;
            case Keycode.VolumeUp when _volumeKeys:
            case Keycode.PageUp: case Keycode.ButtonL1:
                if (once) Turn(_rtl);
                break;
            case Keycode.DpadLeft: case Keycode.DpadRight:
                if (down)
                {
                    bool right = key == Keycode.DpadRight;
                    if (!_surface.Pan(right ? -Dp(76) : Dp(76), 0) && once) Turn(right);
                }
                break;
            case Keycode.DpadDown: case Keycode.DpadUp:
                if (down)
                {
                    bool next = key == Keycode.DpadDown;
                    if (!_surface.Pan(0, next ? -Dp(100) : Dp(100)) && once) Turn(next != _rtl);
                }
                break;
            case Keycode.ButtonL2: case Keycode.Minus: if (down) _surface.Zoom(.8f); break;
            case Keycode.ButtonR2: case Keycode.Equals: if (down) _surface.Zoom(1.25f); break;
            case Keycode.ButtonStart: case Keycode.DpadCenter: if (once) ShowControls(); break;
            case Keycode.ButtonX: case Keycode.B: if (once) DirectoryDialog(); break;
            case Keycode.ButtonY: if (once) Settings(); break;
            case Keycode.G: if (once) Jump(); break;
            case Keycode.H: if (once) SetQuality(_quality == Quality.ComicHD ? Quality.Original : Quality.ComicHD); break;
            case Keycode.MoveHome: if (once) Show(0); break;
            case Keycode.MoveEnd: if (once) Show(_count - 1); break;
            default: return false;
        }
        return true;
    }

    public bool HandleMotion(MotionEvent e)
    {
        if (e.Action == MotionEventActions.Scroll)
        {
            var wheel = e.GetAxisValue(Axis.Vscroll);
            if (wheel == 0) return false;
            if (!_surface.Pan(0, wheel * Dp(96))) Turn((wheel < 0) != _rtl);
            return true;
        }
        if (!e.IsFromSource(InputSourceType.Joystick)) return false;
        float AxisValue(Axis axis)
        {
            var value = e.GetAxisValue(axis);
            return Math.Abs(value) < .16f ? 0 : value;
        }
        _surface.Pan(-Dp(16) * (AxisValue(Axis.X) + AxisValue(Axis.Z)),
            -Dp(16) * (AxisValue(Axis.Y) + AxisValue(Axis.Rz)));
        float zoom = AxisValue(Axis.Rtrigger) - AxisValue(Axis.Ltrigger);
        if (zoom != 0) _surface.Zoom(1 + .05f * zoom);
        return true;
    }
}
