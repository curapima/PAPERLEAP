using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;

namespace Paperleap.Mobile;

// Centralized visual language mirrored from the desktop PAPERLEAP monochrome editorial theme.
internal static class PaperTheme
{
    // Core monochrome palette (src/PAPERLEAP/App.xaml)
    public static readonly Color AppBackground = Color.ParseColor("#FFFFFF");
    public static readonly Color BackdropPaper = Color.ParseColor("#F8F8F8");
    public static readonly Color PanelBackground = Color.ParseColor("#FAFAFA");
    public static readonly Color HeaderFrosted = Color.ParseColor("#E0FAFAFA");
    public static readonly Color CardFrosted = Color.ParseColor("#EBFDFDFD");
    public static readonly Color ControlBackground = Color.ParseColor("#F5F5F5");
    public static readonly Color ControlHover = Color.ParseColor("#EFEFEF");
    public static readonly Color ControlPressed = Color.ParseColor("#E6E6E6");
    public static readonly Color SubtleBorder = Color.ParseColor("#ECECEC");
    public static readonly Color StrongBorder = Color.ParseColor("#DCDCDC");
    public static readonly Color HairlineOverlay = Color.ParseColor("#1A000000");
    public static readonly Color CoverBorder = Color.ParseColor("#16000000");

    public static readonly Color PrimaryText = Color.ParseColor("#111111");
    public static readonly Color Ink = Color.ParseColor("#161616");
    public static readonly Color LibrarySubtext = Color.ParseColor("#393939");
    public static readonly Color SecondaryText = Color.ParseColor("#6E6E6E");
    public static readonly Color MutedText = Color.ParseColor("#A8A8A8");
    public static readonly Color IconStroke = Color.ParseColor("#3D3D3D");
    public static readonly Color AccentSoft = Color.ParseColor("#F0F0F0");
    public static readonly Color Danger = Color.ParseColor("#B42318");

    public static readonly Color DarkRipple = Color.Argb(24, 0, 0, 0);
    public static readonly Color LightRipple = Color.Argb(40, 255, 255, 255);

    // Reader theme palettes (src/PAPERLEAP/MainWindow.Interaction.cs)
    public readonly record struct ReaderPalette(
        Color Canvas,
        Color BarBackground,
        Color BarBorder,
        Color Primary,
        Color Secondary,
        Color Accent,
        Color PillBackground,
        Color PillBorder,
        Color TrackBackground,
        Color ThumbFill,
        Color ToastBackground,
        Color ToastForeground,
        Color Ripple);

    public static readonly ReaderPalette[] ReaderPalettes =
    [
        // 0: 暗夜 (Dark)
        new(
            Canvas: Color.ParseColor("#18181A"),
            BarBackground: Color.ParseColor("#F21E1E21"),
            BarBorder: Color.ParseColor("#26FFFFFF"),
            Primary: Color.ParseColor("#F4F4F6"),
            Secondary: Color.ParseColor("#A8A8B2"),
            Accent: Color.ParseColor("#FFFFFF"),
            PillBackground: Color.ParseColor("#2A2A2E"),
            PillBorder: Color.ParseColor("#33FFFFFF"),
            TrackBackground: Color.ParseColor("#3D3D43"),
            ThumbFill: Color.ParseColor("#18181A"),
            ToastBackground: Color.ParseColor("#EB232326"),
            ToastForeground: Color.ParseColor("#F4F4F6"),
            Ripple: Color.Argb(44, 255, 255, 255)),
        // 1: 纸白 (Light)
        new(
            Canvas: Color.ParseColor("#FFFFFF"),
            BarBackground: Color.ParseColor("#F5FFFFFF"),
            BarBorder: Color.ParseColor("#ECECEC"),
            Primary: Color.ParseColor("#111111"),
            Secondary: Color.ParseColor("#6E6E6E"),
            Accent: Color.ParseColor("#161616"),
            PillBackground: Color.ParseColor("#FFFFFF"),
            PillBorder: Color.ParseColor("#DCDCDC"),
            TrackBackground: Color.ParseColor("#E7E7E7"),
            ThumbFill: Color.ParseColor("#FFFFFF"),
            ToastBackground: Color.ParseColor("#E6161616"),
            ToastForeground: Color.ParseColor("#FFFFFF"),
            Ripple: Color.Argb(24, 0, 0, 0)),
        // 2: 暖纸 (Sepia)
        new(
            Canvas: Color.ParseColor("#F4EFE6"),
            BarBackground: Color.ParseColor("#F5FBF8F2"),
            BarBorder: Color.ParseColor("#264A3E2A"),
            Primary: Color.ParseColor("#2D261E"),
            Secondary: Color.ParseColor("#857662"),
            Accent: Color.ParseColor("#2D261E"),
            PillBackground: Color.ParseColor("#FBF8F2"),
            PillBorder: Color.ParseColor("#304A3E2A"),
            TrackBackground: Color.ParseColor("#DED5C6"),
            ThumbFill: Color.ParseColor("#FBF8F2"),
            ToastBackground: Color.ParseColor("#E62D261E"),
            ToastForeground: Color.ParseColor("#FFFBF5"),
            Ripple: Color.Argb(26, 45, 38, 30))
    ];

    public static int Dp(Context context, float value) =>
        (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);

    public static GradientDrawable Shape(Context context, Color fill, float radiusDp,
        Color? stroke = null, float strokeDp = 1f)
    {
        var shape = new GradientDrawable();
        shape.SetCornerRadius(Dp(context, radiusDp));
        shape.SetColor(fill);
        if (stroke is { } border)
            shape.SetStroke(Math.Max(1, Dp(context, strokeDp)), border);
        return shape;
    }

    public static Drawable RippleSurface(Context context, Color fill, float radiusDp,
        Color? stroke = null, Color? ripple = null)
    {
        var content = Shape(context, fill, radiusDp, stroke);
        var mask = Shape(context, Color.White, radiusDp);
        return new RippleDrawable(ColorStateList.ValueOf(ripple ?? DarkRipple)!, content, mask);
    }

    public static Drawable GhostRipple(Context context, float radiusDp = 8f, Color? ripple = null) =>
        new RippleDrawable(ColorStateList.ValueOf(ripple ?? DarkRipple)!, null, Shape(context, Color.White, radiusDp));

    public static Drawable InputBackground(Context context, float radiusDp = 8f)
    {
        var states = new StateListDrawable();
        states.AddState([Android.Resource.Attribute.StateFocused],
            Shape(context, AppBackground, radiusDp, Ink, 1.25f));
        states.AddState([], Shape(context, AppBackground, radiusDp, StrongBorder, 1f));
        return states;
    }

    public static Drawable BarBackground(Context context, Color fill, Color border, bool bottomEdge)
    {
        var stroke = Math.Max(1, Dp(context, 1f));
        var layers = new LayerDrawable([new ColorDrawable(border), new ColorDrawable(fill)]);
        layers.SetLayerInset(1, 0, bottomEdge ? 0 : stroke, 0, bottomEdge ? stroke : 0);
        return layers;
    }

    public static View Hairline(Context context, Color? color = null)
    {
        var line = new View(context);
        line.SetBackgroundColor(color ?? SubtleBorder);
        return line;
    }

    public static TextView Label(Context context, string text, float sizeSp, Color color, bool bold = false)
    {
        var label = new TextView(context)
        {
            Text = text,
            TextSize = sizeSp,
            Gravity = GravityFlags.CenterVertical
        };
        label.SetTextColor(color);
        if (bold) label.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        return label;
    }

    public static TextView PrimaryButton(Context context, string text, Action? click = null,
        int icon = 0, float sizeSp = 13.5f)
    {
        var button = CreateButton(context, text, click, Ink, Color.White, null, LightRipple, icon, sizeSp, true);
        return button;
    }

    public static TextView OutlinedButton(Context context, string text, Action? click = null,
        int icon = 0, float sizeSp = 13.5f, Color? textColor = null)
    {
        return CreateButton(context, text, click, AppBackground, textColor ?? PrimaryText, StrongBorder,
            DarkRipple, icon, sizeSp, false);
    }

    public static TextView GhostButton(Context context, string text, Action? click = null,
        int icon = 0, float sizeSp = 13.5f, Color? textColor = null, bool bold = false)
    {
        var button = Label(context, text, sizeSp, textColor ?? PrimaryText, bold);
        button.Gravity = GravityFlags.Center;
        button.Focusable = true;
        button.SetSingleLine();
        button.SetPadding(Dp(context, 10), 0, Dp(context, 10), 0);
        button.Background = GhostRipple(context, 8f);
        ApplyLeadingIcon(context, button, icon, textColor ?? IconStroke, text);
        if (click != null) button.Click += (_, _) => click();
        return button;
    }

    private static TextView CreateButton(Context context, string text, Action? click,
        Color fill, Color foreground, Color? stroke, Color ripple, int icon, float sizeSp, bool bold)
    {
        var button = Label(context, text, sizeSp, foreground, bold);
        button.Gravity = GravityFlags.Center;
        button.Focusable = true;
        button.SetSingleLine();
        button.SetPadding(Dp(context, 14), 0, Dp(context, 14), 0);
        button.Background = RippleSurface(context, fill, 8f, stroke, ripple);
        ApplyLeadingIcon(context, button, icon, foreground, text);
        if (click != null) button.Click += (_, _) => click();
        return button;
    }

    public static void ApplyLeadingIcon(Context context, TextView button, int icon, Color tint, string text, int iconDp = 16)
    {
        if (icon == 0) return;
        var drawable = context.GetDrawable(icon)?.Mutate();
        if (drawable == null) return;
        var size = Dp(context, iconDp);
        drawable.SetBounds(0, 0, size, size);
        drawable.SetTint(tint);
        button.SetCompoundDrawables(drawable, null, null, null);
        button.CompoundDrawablePadding = Dp(context, 7);
        button.LayoutChange += (_, e) =>
        {
            var width = e.Right - e.Left;
            if (width <= 0) return;
            var content = size + button.CompoundDrawablePadding + (int)Math.Ceiling(button.Paint!.MeasureText(text));
            var padding = Math.Max(Dp(context, 8), (width - content) / 2);
            if (button.PaddingLeft != padding) button.SetPadding(padding, 0, padding, 0);
        };
    }

    public static EditText SearchInput(Context context, string hint, string? text = null)
    {
        var input = new EditText(context)
        {
            Hint = hint,
            Text = text ?? "",
            TextSize = 14,
            Background = InputBackground(context, 8f)
        };
        input.SetSingleLine();
        input.SetTextColor(PrimaryText);
        input.SetHintTextColor(MutedText);
        var search = context.GetDrawable(Resource.Drawable.search)?.Mutate();
        if (search != null)
        {
            var size = Dp(context, 15);
            search.SetBounds(0, 0, size, size);
            search.SetTint(MutedText);
            input.SetCompoundDrawables(search, null, null, null);
            input.CompoundDrawablePadding = Dp(context, 8);
        }
        input.SetPadding(Dp(context, 12), 0, Dp(context, 12), 0);
        return input;
    }

    public static View BrandMark(Context context)
    {
        var mark = new TextView(context)
        {
            Text = "PL",
            TextSize = 11.5f,
            Gravity = GravityFlags.Center,
            Background = Shape(context, Ink, 6f)
        };
        mark.SetTextColor(Color.White);
        mark.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        return mark;
    }

    public static TextView CountBadge(Context context, string text)
    {
        var badge = Label(context, text, 11.5f, SecondaryText);
        badge.Gravity = GravityFlags.Center;
        badge.SetSingleLine();
        badge.Background = Shape(context, AppBackground, 7f, SubtleBorder);
        badge.SetPadding(Dp(context, 8), Dp(context, 2), Dp(context, 8), Dp(context, 2));
        return badge;
    }

    // Desktop-style slim 3dp monochrome horizontal progress bar.
    public static ProgressBar SlimProgress(Context context, Color? fill = null, Color? track = null)
    {
        var bar = new ProgressBar(context, null, Android.Resource.Attribute.ProgressBarStyleHorizontal);
        bar.ProgressDrawable = CreateProgressDrawable(context, fill ?? Ink, track ?? ControlHover, 2f);
        return bar;
    }

    public static LayerDrawable CreateProgressDrawable(Context context, Color fill, Color track, float radiusDp)
    {
        var bg = Shape(context, track, radiusDp);
        var fg = new ClipDrawable(Shape(context, fill, radiusDp), GravityFlags.Left, ClipDrawableOrientation.Horizontal);
        var layers = new LayerDrawable([bg, fg]);
        layers.SetId(0, Android.Resource.Id.Background);
        layers.SetId(1, Android.Resource.Id.Progress);
        return layers;
    }

    // Desktop-style Slider: 4dp thin rounded track + white-centered ink-bordered circular thumb.
    public static void StyleSeekBar(Context context, SeekBar seek, Color track, Color progress, Color thumbFill, Color thumbStroke)
    {
        var height = Math.Max(2, Dp(context, 4f));
        var bg = Shape(context, track, 2f);
        bg.SetSize(-1, height);
        var fgShape = Shape(context, progress, 2f);
        fgShape.SetSize(-1, height);
        var fg = new ClipDrawable(fgShape, GravityFlags.Left, ClipDrawableOrientation.Horizontal);
        var layers = new LayerDrawable([bg, fg]);
        layers.SetId(0, Android.Resource.Id.Background);
        layers.SetId(1, Android.Resource.Id.Progress);
        layers.SetLayerGravity(0, GravityFlags.CenterVertical);
        layers.SetLayerGravity(1, GravityFlags.CenterVertical);
        layers.SetLayerHeight(0, height);
        layers.SetLayerHeight(1, height);
        seek.ProgressDrawable = layers;

        var thumbSize = Dp(context, 16f);
        var thumb = new GradientDrawable();
        thumb.SetShape(ShapeType.Oval);
        thumb.SetSize(thumbSize, thumbSize);
        thumb.SetColor(thumbFill);
        thumb.SetStroke(Math.Max(2, Dp(context, 2f)), thumbStroke);
        seek.SetThumb(thumb);
        seek.ThumbOffset = thumbSize / 2;
        seek.SplitTrack = false;
    }

    public static void StyleSwitch(Switch control)
    {
        var thumbStates = new ColorStateList(
            [[Android.Resource.Attribute.StateChecked], []],
            [Ink, Color.White]);
        var trackStates = new ColorStateList(
            [[Android.Resource.Attribute.StateChecked], []],
            [Color.ParseColor("#B8B8B8"), Color.ParseColor("#DCDCDC")]);
        control.ThumbTintList = thumbStates;
        control.TrackTintList = trackStates;
    }

    // Stacked white paper sheets representing a folder, mirroring desktop MainWindow.xaml FolderCovers.
    public static View FolderStack(Context context, int iconDp = 22)
    {
        var host = new FrameLayout(context);
        var sheetBack = new View(context) { Background = Shape(context, AppBackground, 6f, StrongBorder) };
        var pBack = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        pBack.SetMargins(Dp(context, 6), Dp(context, 4), 0, Dp(context, 4));
        host.AddView(sheetBack, pBack);

        var sheetMid = new View(context) { Background = Shape(context, AppBackground, 6f, Color.ParseColor("#E2E2E2")) };
        var pMid = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        pMid.SetMargins(Dp(context, 3), Dp(context, 2), Dp(context, 3), Dp(context, 2));
        host.AddView(sheetMid, pMid);

        var front = new FrameLayout(context) { Background = Shape(context, PanelBackground, 6f, Color.ParseColor("#E4E4E4")) };
        var pFront = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        pFront.SetMargins(0, 0, Dp(context, 6), 0);
        var icon = new ImageView(context);
        icon.SetImageResource(Resource.Drawable.folder);
        icon.ImageTintList = ColorStateList.ValueOf(IconStroke);
        var pIcon = new FrameLayout.LayoutParams(Dp(context, iconDp), Dp(context, iconDp), GravityFlags.Center);
        front.AddView(icon, pIcon);
        host.AddView(front, pFront);
        return host;
    }
}
