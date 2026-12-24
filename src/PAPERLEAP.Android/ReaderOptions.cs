using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using RowParams = Android.Widget.LinearLayout.LayoutParams;

namespace Paperleap.Mobile;

internal sealed partial class ReaderView
{
    private static readonly string[] Qualities = ["原图", "黑白增强", "漫画高清", "AI 降噪"];
    private TextView _settings = null!;
    private int _theme, _margin, _portraitMargin;
    private bool _volumeKeys, _warned, _vertical, _balanceEdges, _settingsBusy;
    private Quality _quality;

    private void LoadOptions()
    {
        _theme = Math.Clamp(_prefs.GetInt("theme", 0), 0, PaperTheme.ReaderPalettes.Length - 1);
        _margin = Math.Clamp(_prefs.GetInt("margin", 0), 0, 30);
        _portraitMargin = Math.Clamp(_prefs.GetInt("portraitMargin", 0), 0, 30);
        _balanceEdges = _prefs.GetBoolean("balanceEdges", true);
        ApplyMargins();
        _quality = (Quality)Math.Clamp(_prefs.GetInt("quality", 0), 0, 3);
        _volumeKeys = _prefs.GetBoolean("volume", false);
        _vertical = _prefs.GetBoolean("vertical", false);
        _surface.VerticalTurns = _vertical;
        ApplyReaderTheme();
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
            InputType = InputTypes.ClassNumber,
            Hint = $"1 – {_count}",
            Text = (_page + 1).ToString(),
            ImeOptions = ImeAction.Go,
            TextSize = 15,
            Background = PaperTheme.InputBackground(Context!, 8f)
        };
        input.SetTextColor(PaperTheme.PrimaryText);
        input.SetHintTextColor(PaperTheme.MutedText);
        input.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        input.SetSingleLine();
        input.SelectAll();
        var wrap = new FrameLayout(Context!);
        wrap.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));
        wrap.AddView(input, Fill, Dp(44));
        var dialog = new AlertDialog.Builder(Context!).SetTitle("跳转到指定页")!.SetView(wrap)!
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
        var scroll = new ScrollView(Context) { VerticalScrollBarEnabled = false };
        var body = new LinearLayout(Context) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(20), Dp(16), Dp(20), Dp(14));
        scroll.AddView(body);

        var header = new LinearLayout(Context);
        header.SetGravity(GravityFlags.CenterVertical);
        var heading = PaperTheme.Label(Context!, "阅读设置", 17, PaperTheme.PrimaryText, bold: true);
        header.AddView(heading, new RowParams(0, Wrap, 1));
        AlertDialog? dialog = null;
        var done = PaperTheme.PrimaryButton(Context!, "完成", () => dialog?.Dismiss(), sizeSp: 12.5f);
        done.SetPadding(Dp(14), 0, Dp(14), 0);
        header.AddView(done, Wrap, Dp(34));
        body.AddView(header, new RowParams(Fill, Wrap) { BottomMargin = Dp(14) });

        // Desktop Segmented Control for Reader Background (暗夜 / 纸白 / 暖纸).
        Section("阅读背景");
        Segmented(["暗夜", "纸白", "暖纸"], _theme, i =>
        {
            _theme = i;
            ApplyReaderTheme();
            _prefs.Edit()!.PutInt("theme", i)!.Apply();
        });

        Section("画质", topMargin: 16);
        OptionChips(Qualities, (int)_quality, i => SetQuality((Quality)i), 2);
        var note = PaperTheme.Label(Context!, "高清与 AI 降噪在本机计算，较耗电。黑白增强和降噪会跳过彩页。", 11.5f, PaperTheme.SecondaryText);
        note.SetPadding(0, Dp(6), 0, 0);
        body.AddView(note, Fill, Wrap);

        body.AddView(PaperTheme.Hairline(Context!), new RowParams(Fill, Math.Max(1, Dp(1))) { TopMargin = Dp(14), BottomMargin = Dp(6) });

        MarginSlider("竖屏左右留白", "portraitMargin", _portraitMargin, value => _portraitMargin = value);
        Toggle("竖屏单页自动去除单侧白边", _balanceEdges, enabled =>
        {
            _balanceEdges = enabled;
            ApplyMargins();
            _prefs.Edit()!.PutBoolean("balanceEdges", enabled)!.Apply();
        });
        MarginSlider("横屏整页留白", "margin", _margin, value => _margin = value);

        body.AddView(PaperTheme.Hairline(Context!), new RowParams(Fill, Math.Max(1, Dp(1))) { TopMargin = Dp(10), BottomMargin = Dp(6) });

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

        dialog = new AlertDialog.Builder(Context!).SetView(scroll)!.Create()!;
        dialog.Show();

        void MarginSlider(string title, string key, int value, Action<int> changed)
        {
            var row = new LinearLayout(Context);
            row.SetGravity(GravityFlags.CenterVertical);
            var left = PaperTheme.Label(Context!, title, 13, PaperTheme.SecondaryText);
            var right = PaperTheme.Label(Context!, $"每侧 {value * .5f:0.#}%", 13, PaperTheme.PrimaryText, bold: true);
            row.AddView(left, new RowParams(0, Wrap, 1));
            row.AddView(right, Wrap, Wrap);
            body.AddView(row, new RowParams(Fill, Wrap) { TopMargin = Dp(10), BottomMargin = Dp(4) });

            var seek = new SeekBar(Context) { Max = 30, Progress = value, ContentDescription = title };
            PaperTheme.StyleSeekBar(Context!, seek, Color.ParseColor("#E7E7E7"), PaperTheme.Ink, Color.White, PaperTheme.Ink);
            seek.ProgressChanged += (_, args) =>
            {
                if (!args.FromUser) return;
                changed(args.Progress);
                right.Text = $"每侧 {args.Progress * .5f:0.#}%";
                ApplyMargins();
                _prefs.Edit()!.PutInt(key, args.Progress)!.Apply();
            };
            body.AddView(seek, Fill, Dp(36));
        }

        void Section(string title, int topMargin = 0)
        {
            var label = PaperTheme.Label(Context!, title, 13, PaperTheme.SecondaryText, bold: true);
            body.AddView(label, new RowParams(Fill, Wrap) { TopMargin = Dp(topMargin), BottomMargin = Dp(8) });
        }

        void Toggle(string title, bool value, Action<bool> changed)
        {
            var option = new Switch(Context) { Text = title, Checked = value, TextSize = 13.5f };
            option.SetTextColor(PaperTheme.PrimaryText);
            PaperTheme.StyleSwitch(option);
            option.CheckedChange += (_, e) => changed(e.IsChecked);
            body.AddView(option, Fill, Dp(44));
        }

        void Segmented(string[] names, int selected, Action<int> apply)
        {
            var track = new LinearLayout(Context)
            {
                Background = PaperTheme.Shape(Context!, PaperTheme.ControlHover, 9f)
            };
            track.SetPadding(Dp(3), Dp(3), Dp(3), Dp(3));
            var buttons = new List<TextView>();
            for (int i = 0; i < names.Length; i++)
            {
                var index = i;
                var button = Label(names[i], 13f, PaperTheme.SecondaryText);
                button.Focusable = true;
                button.Click += (_, _) => { Select(index); apply(index); };
                buttons.Add(button);
                track.AddView(button, new RowParams(0, Dp(36), 1));
            }
            body.AddView(track, Fill, Wrap);
            Select(selected);

            void Select(int index)
            {
                for (int j = 0; j < buttons.Count; j++)
                {
                    var active = index == j;
                    buttons[j].Selected = active;
                    buttons[j].SetTextColor(active ? PaperTheme.PrimaryText : PaperTheme.SecondaryText);
                    buttons[j].SetTypeface(Typeface.Default, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
                    buttons[j].Background = active
                        ? PaperTheme.Shape(Context!, PaperTheme.AppBackground, 7f, PaperTheme.StrongBorder)
                        : null;
                }
            }
        }

        void OptionChips(string[] names, int selected, Action<int> apply, int columns)
        {
            var buttons = new List<TextView>();
            LinearLayout line = null!;
            for (int i = 0; i < names.Length; i++)
            {
                if (i % columns == 0)
                {
                    line = new LinearLayout(Context);
                    body.AddView(line, new RowParams(Fill, Wrap) { BottomMargin = Dp(6) });
                }
                var index = i;
                var button = Label(names[i], 13f, PaperTheme.PrimaryText);
                button.Focusable = true;
                button.Click += (_, _) => { Select(index); apply(index); };
                buttons.Add(button);
                line.AddView(button, new RowParams(0, Dp(38), 1)
                {
                    RightMargin = i % columns == columns - 1 ? 0 : Dp(6)
                });
            }
            Select(selected);

            void Select(int index)
            {
                for (int j = 0; j < buttons.Count; j++)
                {
                    var active = index == j;
                    buttons[j].Selected = active;
                    buttons[j].SetTextColor(active ? Color.White : PaperTheme.PrimaryText);
                    buttons[j].SetTypeface(Typeface.Default, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
                    buttons[j].Background = active
                        ? PaperTheme.Shape(Context!, PaperTheme.Ink, 8f)
                        : PaperTheme.Shape(Context!, PaperTheme.AppBackground, 8f, PaperTheme.StrongBorder);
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
