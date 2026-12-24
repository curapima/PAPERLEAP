using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;

namespace Paperleap.Mobile;

// Editorial cover view mirroring desktop PAPERLEAP: crisp 6dp corners, subtle left book-spine
// shadow + highlight crease, hairline border, embedded bottom progress bar, and muted gallery
// dust-jacket fallback when no cover artwork is available yet.
internal class PosterView(Context context) : ImageView(context)
{
    private static readonly (Color Paper, Color Circle, Color Mountain, Color Ink)[] Palettes =
    [
        (Color.ParseColor("#C4D1CA"), Color.ParseColor("#E7ECE8"), Color.ParseColor("#8F9E96"), Color.ParseColor("#FFFFFF")),
        (Color.ParseColor("#D5C6B3"), Color.ParseColor("#EEE6DB"), Color.ParseColor("#9C9388"), Color.ParseColor("#FFFFFF")),
        (Color.ParseColor("#C1C8D5"), Color.ParseColor("#E4E8EF"), Color.ParseColor("#8A94A3"), Color.ParseColor("#FFFFFF")),
        (Color.ParseColor("#D3C3C7"), Color.ParseColor("#ECE4E6"), Color.ParseColor("#998E92"), Color.ParseColor("#FFFFFF")),
        (Color.ParseColor("#D2CEB6"), Color.ParseColor("#ECEAE0"), Color.ParseColor("#989685"), Color.ParseColor("#FFFFFF"))
    ];

    private readonly Paint _paint = new(PaintFlags.AntiAlias);
    private readonly Paint _strokePaint = new(PaintFlags.AntiAlias) { StrokeWidth = 2f };
    private readonly TextPaint _type = new() { AntiAlias = true, FakeBoldText = true };
    private readonly TextPaint _brand = new() { AntiAlias = true };
    private readonly Android.Graphics.Path _mountain = new();
    private LinearGradient? _spineShader;
    private float _spineWidth;
    private StaticLayout? _caption;
    private uint _seed;
    private float _progress = -1f;
    private string? _badge;

    public void BindTitle(string title, float progress = -1f, string? badge = null)
    {
        // A recycled grid cell should never show a previous work while waiting.
        SetImageDrawable(null);
        _progress = progress;
        _badge = badge;
        _seed = 0;
        foreach (var c in title) _seed = unchecked(_seed * 31 + c);
        var palette = Palettes[_seed % Palettes.Length];
        _type.Color = palette.Ink;
        _type.TextSize = title.Length <= 5 ? 116 : title.Length <= 12 ? 96 : 82;
        _brand.Color = Color.Argb(220, 255, 255, 255);
        _brand.TextSize = 54;
        _brand.LetterSpacing = 0.08f;
        _caption?.Dispose();
        _caption = StaticLayout.Builder.Obtain(title, 0, title.Length, _type, 760)!
            .SetMaxLines(3)!.SetIncludePad(false)!.SetEllipsize(TextUtils.TruncateAt.End)!.Build();
        Invalidate();
    }

    public void SetMetadata(float progress, string? badge = null)
    {
        _progress = progress;
        _badge = badge;
        Invalidate();
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        var width = MeasureSpec.GetSize(widthMeasureSpec);
        SetMeasuredDimension(width, MeasureSpec.GetMode(heightMeasureSpec) == MeasureSpecMode.Exactly
            ? MeasureSpec.GetSize(heightMeasureSpec) : width * 7 / 5);
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        var density = Resources!.DisplayMetrics!.Density;
        _spineWidth = Math.Max(4f, 6f * density);
        _spineShader = new LinearGradient(0, 0, _spineWidth, 0,
            Color.Argb(38, 0, 0, 0), Color.Transparent, Shader.TileMode.Clamp!);
        _strokePaint.SetStyle(Paint.Style.Stroke);
        _strokePaint.StrokeWidth = Math.Max(1f, density);
    }

    protected override void OnDraw(Canvas canvas)
    {
        if (Drawable != null)
        {
            base.OnDraw(canvas);
        }
        else
        {
            DrawEditorialPlaceholder(canvas);
        }

        DrawBookDetails(canvas);
    }

    private void DrawEditorialPlaceholder(Canvas canvas)
    {
        var (paper, circle, mountain, _) = Palettes[_seed % Palettes.Length];
        canvas.Save();
        canvas.Scale(Width / 1000f, Height / 1400f);
        canvas.DrawColor(paper);

        // Clean geometric sun + mountain motif inspired by desktop library.png sample covers.
        _paint.SetShader(null);
        _paint.Color = circle;
        canvas.DrawCircle(730, 420, 215, _paint);

        _mountain.Reset();
        _mountain.MoveTo(0, 1180);
        _mountain.LineTo(465, 585);
        _mountain.LineTo(995, 1280);
        _mountain.LineTo(1000, 1400);
        _mountain.LineTo(0, 1400);
        _mountain.Close();
        _paint.Color = mountain;
        canvas.DrawPath(_mountain, _paint);

        canvas.DrawText("PAPERLEAP", 92, 168, _brand);
        canvas.Translate(92, 244);
        _caption?.Draw(canvas);
        canvas.Restore();
    }

    private void DrawBookDetails(Canvas canvas)
    {
        var density = Resources!.DisplayMetrics!.Density;

        // Left book-spine shadow gradient + 1dp subtle light crease (matches MainWindow.xaml).
        if (_spineShader != null)
        {
            _paint.SetShader(_spineShader);
            canvas.DrawRect(0, 0, _spineWidth, Height, _paint);
            _paint.SetShader(null);
            _paint.Color = Color.Argb(24, 255, 255, 255);
            canvas.DrawRect(_spineWidth, 0, _spineWidth + Math.Max(1f, density), Height, _paint);
        }

        // Top-left source or status pill badge when provided.
        if (!string.IsNullOrEmpty(_badge) && Width >= 72 * density)
        {
            var padH = 6f * density;
            var padV = 3f * density;
            var margin = 7f * density;
            _type.Color = PaperTheme.PrimaryText;
            _type.TextSize = 9.5f * density;
            var maxTextW = Math.Max(20f * density, Width - margin * 2 - padH * 2);
            var text = TextUtils.Ellipsize(_badge, _type, maxTextW, TextUtils.TruncateAt.End) ?? _badge;
            var textW = _type.MeasureText(text);
            var fm = _type.GetFontMetrics()!;
            var textH = fm.Descent - fm.Ascent;
            var right = Math.Min(Width - margin, margin + textW + padH * 2);
            var bottom = margin + textH + padV * 2;
            var r = 4.5f * density;
            _paint.Color = Color.Argb(236, 255, 255, 255);
            canvas.DrawRoundRect(margin, margin, right, bottom, r, r, _paint);
            canvas.DrawText(text, margin + padH, margin + padV - fm.Ascent, _type);
        }

        // Embedded bottom reading progress bar (matches desktop CoverProgressBar).
        if (_progress > 0f)
        {
            var barH = Math.Max(2.5f, 3f * density);
            _paint.Color = Color.Argb(76, 255, 255, 255);
            canvas.DrawRect(0, Height - barH, Width, Height, _paint);
            _paint.Color = PaperTheme.Ink;
            canvas.DrawRect(0, Height - barH, Width * Math.Clamp(_progress, 0f, 1f), Height, _paint);
        }

        // Hairline 1dp border framing the cover.
        var radius = 6f * density;
        var half = _strokePaint.StrokeWidth / 2f;
        _strokePaint.Color = PaperTheme.CoverBorder;
        canvas.DrawRoundRect(half, half, Width - half, Height - half, radius, radius, _strokePaint);
    }
}
