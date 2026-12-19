using System.Windows;
using System.Windows.Media;
using ScreenLens.Capture;

namespace ScreenLens.Overlay;

/// <summary>
/// 덮어쓸 블록의 배경색과 글자색을 원본 화면에서 뽑는다.
/// 배경: 블록 바로 바깥 테두리 픽셀의 중앙값. 글자: 블록 안에서 배경과 가장 다른 픽셀들의 평균.
/// </summary>
internal static class ColorSampler
{
    public static (Color Bg, Color Fg) Sample(PixelBuffer img, Rect box, double lineH)
    {
        var pad = (int)Math.Max(2, lineH * 0.25);
        int l = (int)box.Left - pad, t = (int)box.Top - pad, r = (int)box.Right + pad, b = (int)box.Bottom + pad;

        var rs = new List<byte>(); var gs = new List<byte>(); var bs = new List<byte>();
        void Add(int x, int y) { var (B, G, R) = img.At(x, y); rs.Add(R); gs.Add(G); bs.Add(B); }
        var stepX = Math.Max(1, (r - l) / 60); var stepY = Math.Max(1, (b - t) / 30);
        for (var x = l; x <= r; x += stepX) { Add(x, t); Add(x, b); }
        for (var y = t; y <= b; y += stepY) { Add(l, y); Add(r, y); }
        var bg = Color.FromRgb(Median(rs), Median(gs), Median(bs));

        // 글자색: 블록 안 픽셀 중 배경과의 거리가 상위 8%인 것들의 평균
        var samples = new List<(int D, byte R, byte G, byte B)>();
        var sx = Math.Max(1, (int)box.Width / 120); var sy = Math.Max(1, (int)box.Height / 40);
        for (var y = (int)box.Top; y < (int)box.Bottom; y += sy)
            for (var x = (int)box.Left; x < (int)box.Right; x += sx)
            {
                var (B, G, R) = img.At(x, y);
                var d = Math.Abs(R - bg.R) + Math.Abs(G - bg.G) + Math.Abs(B - bg.B);
                samples.Add((d, R, G, B));
            }
        Color fg;
        if (samples.Count == 0) fg = Contrast(bg);
        else
        {
            samples.Sort((a, c) => c.D.CompareTo(a.D));
            var take = Math.Max(1, samples.Count * 8 / 100);
            int sr = 0, sg = 0, sb = 0;
            for (var i = 0; i < take; i++) { sr += samples[i].R; sg += samples[i].G; sb += samples[i].B; }
            fg = Color.FromRgb((byte)(sr / take), (byte)(sg / take), (byte)(sb / take));
            // 배경과 대비가 너무 약하면 흑/백으로
            if (Math.Abs(Luma(fg) - Luma(bg)) < 70) fg = Contrast(bg);
        }
        return (bg, fg);
    }

    private static byte Median(List<byte> v) { v.Sort(); return v.Count == 0 ? (byte)255 : v[v.Count / 2]; }
    private static double Luma(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
    private static Color Contrast(Color bg) => Luma(bg) > 140 ? Color.FromRgb(0x11, 0x11, 0x11) : Colors.White;
}
