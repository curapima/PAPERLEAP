using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;

namespace Paperleap.Mobile;

// An illustrated dust jacket remains visible if a document or CDN has no cover.
internal class PosterView(Context context) : ImageView(context)
{
    private static readonly (Color Sky, Color Sun, Color Ridge, Color Ink)[] Palettes =
    [
        (Color.Rgb(255, 220, 208), Color.Rgb(255, 250, 207), Color.Rgb(219, 131, 134), Color.Rgb(102, 46, 76)),
        (Color.Rgb(219, 231, 238), Color.Rgb(255, 218, 174), Color.Rgb(121, 165, 182), Color.Rgb(56, 64, 96)),
        (Color.Rgb(241, 218, 230), Color.Rgb(255, 240, 191), Color.Rgb(172, 133, 171), Color.Rgb(78, 50, 92)),
        (Color.Rgb(252, 232, 194), Color.Rgb(255, 251, 224), Color.Rgb(225, 151, 108), Color.Rgb(113, 56, 60)),
        (Color.Rgb(216, 231, 216), Color.Rgb(255, 245, 200), Color.Rgb(115, 164, 151), Color.Rgb(41, 79, 83))
    ];

    private readonly Paint _paint = new(PaintFlags.AntiAlias);
    private readonly TextPaint _type = new() { AntiAlias = true, FakeBoldText = true };
    private StaticLayout? _caption;
    private uint _seed;

    public void BindTitle(string title)
    {
        // A recycled grid cell should never show a previous work while waiting.
        SetImageDrawable(null);
        _seed = 0;
        foreach (var c in title) _seed = unchecked(_seed * 31 + c);
        _type.Color = Palettes[_seed % Palettes.Length].Ink;
        _type.TextSize = title.Length <= 4 ? 172 : title.Length <= 10 ? 145 : 120;
        _caption?.Dispose();
        _caption = StaticLayout.Builder.Obtain(title, 0, title.Length, _type, 780)!
            .SetMaxLines(3)!.SetIncludePad(false)!.SetEllipsize(TextUtils.TruncateAt.End)!.Build();
        Invalidate();
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        var width = MeasureSpec.GetSize(widthMeasureSpec);
        SetMeasuredDimension(width, MeasureSpec.GetMode(heightMeasureSpec) == MeasureSpecMode.Exactly
            ? MeasureSpec.GetSize(heightMeasureSpec) : width * 7 / 5);
    }

    protected override void OnDraw(Canvas canvas)
    {
        if (Drawable != null)
        {
            base.OnDraw(canvas);
            return;
        }

        var (sky, sun, ridge, ink) = Palettes[_seed % Palettes.Length];
        canvas.Save();
        canvas.Scale(Width / 1000f, Height / 1400f);
        canvas.DrawColor(sky);
        var x = 280 + _seed / 5 % 480;
        _paint.Color = sun;
        canvas.DrawCircle(x, 878, 178, _paint);
        _paint.Color = ridge;
        canvas.DrawOval(-470, 967, 1300, 1820, _paint);
        canvas.DrawOval(468, 886, 1850, 1940, _paint);
        _paint.Color = ink;
        canvas.DrawOval(-850, 1085, 985, 1980, _paint);
        canvas.DrawOval(196, 1190, 1980, 2040, _paint);
        canvas.DrawRoundRect(145, 108, 245, 127, 9, 9, _paint);
        _paint.Color = Color.Argb(34, 46, 24, 48);
        canvas.DrawRect(0, 0, 57, 1400, _paint);
        _paint.Color = Color.Argb(95, 255, 247, 238);
        canvas.DrawRect(57, 0, 65, 1400, _paint);
        canvas.Translate(142, 188);
        _caption?.Draw(canvas);
        canvas.Restore();
    }
}
