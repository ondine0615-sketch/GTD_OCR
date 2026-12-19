using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenLens.Capture;
using ScreenLens.Ocr;

namespace ScreenLens.Overlay;

/// <summary>
/// 번역 화면 저장 (단축키 기본 Ctrl+Alt+A). 오버레이는 다시 인식되지 않도록 캡처에서 제외돼 있어서
/// 일반 스크린샷(Win+Shift+S 등)에는 번역이 안 찍힌다. 그래서 앱이 직접 합성해서 저장한다.
/// 사진 폴더\ScreenLens\에 저장하고, 합성 이미지는 클립보드에도 복사한다.
/// - …_원본.png : 번역 전 화면
/// - …_결과.png : 원본 위에 번역을 덮어쓴 모습 (화면에 보이는 그대로)
/// - …_인식.png : 원본 위에 글자 인식 결과(빨강: 줄, 초록: 번역 덩어리와 번호)를 그린 것
/// - …_정보.json : 인식한 줄·덩어리 좌표, 원문, 번역문, 시간 (문제 분석용)
/// </summary>
internal static class SnapshotSaver
{
    public sealed record Record(PixelBuffer Image, List<OcrLine> Lines, List<SourceBlock> Blocks, string?[] Translations, string Engine);

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenLens");

    public static string Save(TranslationOverlay overlay, Record rec, string? stemOverride = null)
    {
        Directory.CreateDirectory(Folder);
        var stem = stemOverride ?? Path.Combine(Folder, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var src = rec.Image.ToBitmapSource();
        WritePng(src, stem + "_원본.png"); // 인식 방식을 바꿨을 때 같은 화면으로 다시 시험하기 위한 원본

        var result = Compose(src, dc => dc.DrawImage(overlay.RenderBlocks(), new Rect(0, 0, src.PixelWidth, src.PixelHeight)));
        WritePng(result, stem + "_결과.png");

        var red = new Pen(new SolidColorBrush(Color.FromArgb(200, 230, 40, 40)), 1.5);
        var green = new Pen(new SolidColorBrush(Color.FromArgb(230, 20, 170, 60)), 2.5);
        var face = new Typeface("Malgun Gothic");
        var ocr = Compose(src, dc =>
        {
            foreach (var l in rec.Lines) dc.DrawRectangle(null, red, l.Box);
            for (var i = 0; i < rec.Blocks.Count; i++)
            {
                var b = rec.Blocks[i].Box;
                dc.DrawRectangle(null, green, b);
                var label = new FormattedText((i + 1).ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 14, Brushes.White, 1.0);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(220, 20, 140, 50)), null, new Rect(b.X, b.Y - 17, label.Width + 6, 17));
                dc.DrawText(label, new Point(b.X + 3, b.Y - 17));
            }
        });
        WritePng(ocr, stem + "_인식.png");

        var info = new
        {
            time = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
            engine = rec.Engine,
            image = new { w = rec.Image.W, h = rec.Image.H },
            lines = rec.Lines.Select(l => new { text = l.Text, lang = l.Lang.ToString(), box = Box(l.Box) }),
            blocks = rec.Blocks.Select((b, i) => new
            {
                no = i + 1, box = Box(b.Box), lineHeight = Math.Round(b.LineHeight, 1), source = b.Text, translation = rec.Translations[i],
            }),
        };
        File.WriteAllText(stem + "_정보.json", JsonSerializer.Serialize(info, new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));

        try { Clipboard.SetImage(result); } catch { /* 다른 앱이 클립보드를 잡고 있으면 건너뛴다 */ }
        return stem + "_결과.png";
    }

    private static int[] Box(Rect r) => [(int)r.X, (int)r.Y, (int)r.Width, (int)r.Height];

    internal static BitmapSource Compose(BitmapSource src, Action<DrawingContext> draw)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(src, new Rect(0, 0, src.PixelWidth, src.PixelHeight));
            draw(dc);
        }
        var rtb = new RenderTargetBitmap(src.PixelWidth, src.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    internal static void WritePng(BitmapSource bmp, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
