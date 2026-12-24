using Android.Graphics;
using Path = Android.Graphics.Path;

namespace Paperleap.Mobile;

// The same vector landscape is drawn at cover, banner and full-page resolution.
internal sealed class GuideBook : IBook
{
    private static readonly (string Title, string Line1, string Line2)[] Pages =
    [
        ("纸间漫游", "点屏幕两侧或左右轻扫，翻过这一页。", "默认从右往左读，点左侧看下一页。"),
        ("海风起时", "点一下画面中央，收起或唤出工具栏。", "拖动底部的进度条，跳到任意一页。"),
        ("越过群山", "双指捏合缩放，拖动画面查看细节。", "双击中央放大，再双击还原。"),
        ("日落之前", "横过手机，试试自动双页阅读。", "工具栏里还能切换翻页方向和适宽模式。"),
        ("灯塔亮了", "回到书架，打开文件或选择图片文件夹。", "下次点封面，就能从上次读到的地方继续。")
    ];

    public int Count => Pages.Length;
    public void Dispose() { }

    public Task<Bitmap> RenderAsync(int index, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var w = Math.Clamp(Math.Min(width, height * 2 / 3) * 2, 300, 1500);
        var bitmap = Bitmap.CreateBitmap(w, w * 3 / 2, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bitmap);
        canvas.Scale(w / 800f, w / 800f);
        using var paint = new Paint(PaintFlags.AntiAlias);
        canvas.DrawColor(Color.ParseColor("#FAF9F6"));
        canvas.Save();
        canvas.ClipRect(32, 32, 768, 862);
        canvas.Translate(-650 + index * 50, 32);
        canvas.Scale(1.66f, 1.66f);
        DrawScene(canvas, index);
        canvas.Restore();

        // Crisp 1px print frame around the illustration.
        paint.SetStyle(Paint.Style.Stroke);
        paint.StrokeWidth = 2;
        paint.Color = Color.ParseColor("#22000000");
        canvas.DrawRect(32, 32, 768, 862, paint);
        paint.SetStyle(Paint.Style.Fill);

        var page = Pages[index];
        paint.Color = Color.ParseColor("#161616");
        paint.FakeBoldText = true;
        paint.TextSize = 60;
        canvas.DrawText(page.Title, 46, 964, paint);
        paint.Color = Color.ParseColor("#6E6E6E");
        paint.TextSize = 22;
        canvas.DrawText($"0{index + 1}   /   05", 638, 958, paint);
        paint.Color = Color.ParseColor("#161616");
        canvas.DrawRect(46, 1004, 754, 1007, paint);
        paint.Color = Color.ParseColor("#393939");
        paint.TextSize = 30;
        paint.FakeBoldText = false;
        canvas.DrawText(page.Line1, 46, 1076, paint);
        canvas.DrawText(page.Line2, 46, 1132, paint);
        return Task.FromResult(bitmap);
    }

    // 1000 × 500 viewBox. Keep the left third quiet for the bookshelf title.
    internal static void DrawScene(Canvas c, int page)
    {
        using var p = new Paint(PaintFlags.AntiAlias);
        using var path = new Path();
        var random = new Random(47);
        var sky = Color.ParseColor(new[] { "#D9CFC3", "#B9CDD8", "#B7C1D4", "#C9B9B5", "#2B3242" }[page]);
        var glow = Color.ParseColor(page == 4 ? "#B58D86" : "#F3E4CC");
        using var gradient = new LinearGradient(0, 0, 0, 336, sky, glow, Shader.TileMode.Clamp!);
        p.SetShader(gradient);
        c.DrawRect(0, 0, 1000, 500, p);
        p.SetShader(null);
        void Polygon(string color, params float[] points)
        {
            path.Reset();
            path.MoveTo(points[0], points[1]);
            for (int i = 2; i < points.Length; i += 2) path.LineTo(points[i], points[i + 1]);
            path.Close();
            p.Color = Color.ParseColor(color);
            c.DrawPath(path, p);
        }

        p.Color = Color.ParseColor("#FAF6EA");
        for (int i = 0; i < 48; i++)
            c.DrawCircle(random.Next(1000), random.Next(255), random.Next(1, 4) * .6f, p);
        var sun = 685 - page * 28;
        c.DrawCircle(sun, page == 4 ? 125 : 210 + page * 25, page == 4 ? 55 : 105, p);
        for (int i = 0; i < 13; i++)
        {
            var x = random.Next(1000);
            var y = random.Next(50, 270);
            c.DrawOval(x, y, x + random.Next(20, 145), y + 3, p);
        }
        var far = page == 4 ? "#59637A" : "#9E9B97";
        Polygon(far, 0,300, 340,293, 380,271, 480,301, 565,268, 670,316, 828,243, 1000,280, 1000,373, 0,373);
        Polygon("#686C73", 0,328, 260,308, 370,322, 490,294, 624,345, 812,287, 964,231, 1000,235, 1000,370, 0,370);
        p.Color = Color.ParseColor(page == 4 ? "#3E475B" : "#7E8A97");
        c.DrawRect(0, 338, 1000, 500, p);
        for (var i = 0; i < 155; i++)
        {
            int y = random.Next(340, 500), x = i % 2 == 0 ? random.Next(1000) : sun + random.Next(-66, 58);
            p.Color = Color.ParseColor(Math.Abs(x - sun) < 65 ? "#F1DEC2" : "#B6C2CC");
            c.DrawRect(x, y, x + random.Next(4, 42), y + 2, p);
        }
        const string ink = "#222428";
        Polygon(ink, 0,379, 242,400, 410,364, 485,387, 569,411, 515,419, 450,433, 620,500, 0,500);
        Polygon(ink, 1000,287, 796,330, 731,366, 885,393, 1000,382);
        Polygon("#F5F2EB", 775,348, 783,236, 805,236, 813,348);
        Polygon("#C95140", 780,287, 782,258, 806,258, 808,287);
        Polygon(ink, 770,238, 794,212, 818,238);
        p.Color = Color.ParseColor(ink);
        c.DrawRect(774, 255, 814, 260, p);
        c.DrawRect(791, 205, 795, 220, p);
        if (page == 4) Polygon("#88FFF4BF", 782,241, 782,254, 260,315, 260,173);
        for (int i = 0; i < 24; i++)
        {
            int x = random.Next(330, 475), y = random.Next(297, 382);
            Polygon(ink, x-12,400, x,y, x+12,400);
        }
        c.Save();
        c.Translate(565 + page * 20, 105 + page * 14);
        c.Rotate(-9);
        Polygon("#FFFFFF", -69,-13, 72,-27, -12,9);
        Polygon("#6B6F76", -12,9, 72,-27, -5,42);
        Polygon("#F4F3EE", 0,16, 72,-27, 40,44);
        c.Restore();
    }
}
