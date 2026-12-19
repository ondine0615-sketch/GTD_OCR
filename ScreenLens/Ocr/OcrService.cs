using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using ScreenLens.Capture;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using WinOcr = Windows.Media.Ocr;

namespace ScreenLens.Ocr;

public enum TextLang { Unknown, Japanese, English, Chinese }

/// <summary>OCR로 찾은 한 줄. Box는 원본 이미지(확대 전) 픽셀 좌표.</summary>
public sealed record OcrLine(string Text, Rect Box, TextLang Lang);

/// <summary>
/// Windows 내장 OCR(Windows.Media.Ocr). 일본어·영어(설치돼 있으면 중국어 번체·간체도) 엔진을 동시에 돌린다.
/// - 가나가 보이면 일본어
/// - 가나 없이 한자만 있고 중국어 엔진이 있으면 중국어 (중국어 번역판 만화 등. 일본어 엔진은 중국어 글자를 자주 잘못 읽는다)
/// - 한자가 있으면 일본어, 아니면 영어
/// </summary>
public sealed class OcrService
{
    private readonly WinOcr.OcrEngine? _ja;
    private readonly WinOcr.OcrEngine? _en;
    private readonly WinOcr.OcrEngine? _zhHant;
    private readonly WinOcr.OcrEngine? _zhHans;

    public OcrService()
    {
        _ja = TryCreate("ja");
        _en = TryCreate("en-US") ?? TryCreate("en");
        _zhHant = TryCreate("zh-Hant-TW") ?? TryCreate("zh-TW") ?? TryCreate("zh-Hant");
        _zhHans = TryCreate("zh-Hans-CN") ?? TryCreate("zh-CN") ?? TryCreate("zh-Hans");
    }

    public bool HasJapanese => _ja != null;
    public bool HasEnglish => _en != null;
    public bool HasChinese => _zhHant != null || _zhHans != null;
    public bool HasAny => _ja != null || _en != null;

    private static WinOcr.OcrEngine? TryCreate(string tag)
    {
        try
        {
            var lang = new Language(tag);
            return WinOcr.OcrEngine.IsLanguageSupported(lang) ? WinOcr.OcrEngine.TryCreateFromLanguage(lang) : null;
        }
        catch { return null; }
    }

    /// <summary>이 PC에 설치된 OCR 언어 태그 목록 (예: "ko", "ja", "en-US").</summary>
    public static IReadOnlyList<string> InstalledLanguages() =>
        WinOcr.OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToList();

    public async Task<List<OcrLine>> RecognizeAsync(PixelBuffer image, CancellationToken ct)
    {
        if (!HasAny) throw new InvalidOperationException("일본어·영어 OCR 언어팩이 설치되어 있지 않아요.");

        // 작은 영역은 2배로 키우면 작은 글씨 인식률이 크게 오른다.
        var scale = (long)image.W * image.H < 1_500_000 && Math.Max(image.W, image.H) * 2 <= WinOcr.OcrEngine.MaxImageDimension ? 2.0 : 1.0;
        var input = scale > 1 ? image.Scale(scale) : image;
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(input.Bgra.AsBuffer(), BitmapPixelFormat.Bgra8, input.W, input.H, BitmapAlphaMode.Ignore);

        Task<WinOcr.OcrResult?> Run(WinOcr.OcrEngine? e) =>
            e != null ? e.RecognizeAsync(bitmap).AsTask(ct)! : Task.FromResult<WinOcr.OcrResult?>(null);
        var jaTask = Run(_ja); var enTask = Run(_en); var hantTask = Run(_zhHant); var hansTask = Run(_zhHans);
        await Task.WhenAll(jaTask, enTask, hantTask, hansTask);

        var ja = jaTask.Result;
        var en = enTask.Result;
        // 중국어는 번체·간체 중 한자를 더 많이 읽어 낸 쪽
        var zh = new[] { hantTask.Result, hansTask.Result }.Where(r => r != null).OrderByDescending(r => CountCjk(r!.Text)).FirstOrDefault();

        WinOcr.OcrResult result;
        TextLang lang;
        var jaText = ja?.Text ?? "";
        if (ja != null && CountKana(jaText) >= 2 && CountKana(jaText) * 20 >= CountCjk(jaText)) { result = ja; lang = TextLang.Japanese; }
        else if (zh != null && CountCjk(zh.Text) >= 2) { result = zh; lang = TextLang.Chinese; }
        else if (ja != null && (en == null || CountCjk(jaText) >= 2)) { result = ja; lang = TextLang.Japanese; }
        else if (en != null) { result = en; lang = TextLang.English; }
        else { result = (ja ?? zh)!; lang = TextLang.Japanese; }

        var lines = new List<OcrLine>();
        foreach (var line in result.Lines)
        {
            if (line.Words.Count == 0) continue;
            var text = JoinWords(line.Words.Select(w => w.Text));
            if (string.IsNullOrWhiteSpace(text)) continue;

            double l = double.MaxValue, t = double.MaxValue, r = 0, b = 0;
            foreach (var w in line.Words)
            {
                var br = w.BoundingRect;
                l = Math.Min(l, br.X); t = Math.Min(t, br.Y);
                r = Math.Max(r, br.X + br.Width); b = Math.Max(b, br.Y + br.Height);
            }
            var box = new Rect(l / scale, t / scale, (r - l) / scale, (b - t) / scale);
            var lineLang = lang != TextLang.English && CountCjk(text) == 0 ? TextLang.English : lang;
            lines.Add(new OcrLine(text, box, lineLang));
        }
        return lines;
    }

    /// <summary>
    /// 일본어 OCR은 글자마다 단어로 쪼개 주므로("設 定 を"), 라틴 문자·숫자끼리 만날 때만 띄어 쓴다.
    /// </summary>
    internal static string JoinWords(IEnumerable<string> words)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var w in words)
        {
            if (w.Length == 0) continue;
            if (sb.Length > 0 && IsLatinish(sb[^1]) && IsLatinish(w[0])) sb.Append(' ');
            sb.Append(w);
        }
        return sb.ToString().Trim();
    }

    private static bool IsLatinish(char c) => c < 0x3000 && !char.IsWhiteSpace(c) && c is not ('、' or '。');

    /// <summary>히라가나·가타카나 수. 장음 기호(ー)와 중점(・)은 중국어 번역판에도 나와서 뺀다.</summary>
    internal static int CountKana(string s)
    {
        var n = 0;
        foreach (var c in s)
            if (c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ' or >= 'ｦ' and <= 'ﾝ') n++;
        return n;
    }

    internal static int CountCjk(string s)
    {
        var n = 0;
        foreach (var c in s)
            if (c is >= '぀' and <= 'ヿ' or >= '一' and <= '鿿' or >= 'ｦ' and <= 'ﾟ') n++;
        return n;
    }
}
