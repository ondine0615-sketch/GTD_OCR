using System.IO;
using System.Linq;
namespace ScreenLens.Translate;

/// <summary>
/// 사용자 용어집. %APPDATA%\ScreenLens\glossary.txt 에 "일본어=한국어" 한 줄씩 적는다 (# 으로 시작하면 주석).
/// 번역할 말풍선에 들어 있는 용어만 골라 모델에 참고로 붙인다. 파일을 고치면 다음 번역부터 반영된다.
/// </summary>
public static class Glossary
{
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenLens", "glossary.txt");

    private const string Template =
        "# 용어집: 일본어=한국어 (한 줄에 하나). 말풍선에 나오면 이 번역을 쓰도록 모델에 알려 줍니다.\n" +
        "# 예시 (지우고 쓰세요):\n" +
        "# 石墨=흑연\n" +
        "# 井筒印刷=이타쿠나\n";

    private static readonly object Gate = new();
    private static DateTime _stamp = DateTime.MinValue;
    private static List<(string Src, string Dst)> _items = [];

    /// <summary>파일이 없으면 주석만 든 빈 용어집을 만든다.</summary>
    public static void EnsureFile()
    {
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.WriteAllText(path, Template, System.Text.Encoding.UTF8);
        }
        catch (Exception) { /* 쓸 수 없으면 용어집 없이 번역 */ }
    }

    /// <summary>파일이 바뀌었으면 다시 읽는다. 바뀌었을 때만 번역 캐시를 비운다.</summary>
    private static List<(string Src, string Dst)> Current()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return _items;
                var stamp = File.GetLastWriteTimeUtc(FilePath);
                if (stamp == _stamp) return _items;
                var items = new List<(string, string)>();
                foreach (var raw in File.ReadAllLines(FilePath, System.Text.Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0 || eq == line.Length - 1) continue;
                    var src = line[..eq].Trim();
                    var dst = line[(eq + 1)..].Trim();
                    if (src.Length > 0 && dst.Length > 0) items.Add((src, dst));
                }
                // 긴 용어를 먼저 맞춰야 "石墨" 안의 짧은 항목에 가려지지 않는다
                _items = items.OrderByDescending(x => x.Item1.Length).ToList();
                _stamp = stamp;
                LocalTranslator.ClearCacheForGlossary();
            }
            catch (Exception) { /* 읽기 실패 시 이전 목록 유지 */ }
            return _items;
        }
    }

    /// <summary>
    /// 일본어 대사 속 이름을 한글 읽기로 바꾼다. 사용자가 용어집에 적은 것과 겹치면 용어집을 따른다
    /// (이름을 그대로 적었으면 그 번역으로 바꾸고, 다른 용어의 일부면 건드리지 않는다).
    /// </summary>
    public static string ReplaceNames(string text)
    {
        var mine = Current().Where(x => text.Contains(x.Src, StringComparison.Ordinal)).ToList();
        foreach (var (src, dst, called) in NameBook.Find(text).OrderByDescending(n => n.Src.Length))
        {
            var own = mine.FirstOrDefault(x => x.Src == src).Dst;
            if (own == null && mine.Any(x => x.Src.Contains(src) || src.Contains(x.Src))) continue;
            text = NameBook.Replace(text, src, own ?? dst, called);
        }
        return text;
    }

    /// <summary>이 말풍선에 들어 있는 용어를 "A=B, C=D" 형태로. 없으면 null.</summary>
    public static string? Match(string text)
    {
        var hits = Current().Where(x => text.Contains(x.Src, StringComparison.Ordinal))
                            .Select(x => $"{x.Src}={x.Dst}").ToList();
        return hits.Count == 0 ? null : string.Join(", ", hits);
    }
}
