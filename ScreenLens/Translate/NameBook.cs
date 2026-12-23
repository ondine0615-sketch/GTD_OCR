using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenLens.Translate;

/// <summary>
/// 일본어 이름 사전. 작은 번역 모델은 한자 이름의 읽는 법을 자주 틀린다(小川 → "고와"). 이름만 한글로 바꿔서 주면 그대로 쓴다
/// (2026-12-23 측정, 이름이 나온 대사 137개: 그냥 66, 용어 힌트 98, 한글로 바꿔서 134개 맞음).
/// さん·君·係長 같은 호칭 앞의 한자에서만 이름을 찾고, 한 번 찾은 이름은 기억해 두었다가 호칭 없이 나와도 알려 준다.
/// 목록은 JMnedict(EDRDG, CC BY-SA 4.0)에서 만든다: mt_eval/scripts/make_names.py
/// </summary>
public static class NameBook
{
    private const string Kanji = "[一-鿿々ヶ]";
    // 한자 호칭(君·様·殿·氏)은 앞이 한 글자면 낱말의 일부일 때가 많다 (有様, 彼氏, 神殿)
    private static readonly Regex Called = new(
        $"(?<!{Kanji})(?<run>{Kanji}{{1,7}}?)(?:(?:さん|さま|くん|ちゃん|先生|先輩|係長|部長|課長|社長|店長|選手|編集長)|(?<short>君|様|殿|氏)(?!{Kanji}))",
        RegexOptions.Compiled);

    private static readonly Lazy<Dictionary<string, string>> Names = new(Load);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Seen = new();

    /// <summary>첫 번역이 사전을 기다리지 않게 미리 읽어 둔다.</summary>
    public static void Preload() => Task.Run(() => Names.Value);

    private static Dictionary<string, string> Load()
    {
        var d = new Dictionary<string, string>(250_000);
        try
        {
            using var s = typeof(NameBook).Assembly.GetManifestResourceStream("ScreenLens.names.tsv.gz");
            if (s == null) return d;
            using var r = new StreamReader(new GZipStream(s, CompressionMode.Decompress), Encoding.UTF8);
            while (r.ReadLine() is { } line)
            {
                var t = line.IndexOf('\t');
                if (t > 0) d[line[..t]] = line[(t + 1)..];
            }
        }
        catch (Exception) { /* 사전을 못 읽으면 이름 도움 없이 번역 */ }
        return d;
    }

    /// <summary>이 대사에 나온 이름과 한글 읽기.</summary>
    /// <remarks>Called: 호칭이 붙어 이름이 확실한 것. 아니면 전에 나온 이름이 호칭 없이 나온 것.</remarks>
    public static List<(string Src, string Dst, bool Called)> Find(string text)
    {
        var hits = new List<(string Src, string Dst, bool Called)>();
        foreach (Match m in Called.Matches(text))
        {
            var run = m.Groups["run"];
            if (m.Groups["short"].Success && run.Length < 2) continue;
            if (run.Index > 0 && text[run.Index - 1] is 'お' or 'ご') continue; // お客さん, ご主人様
            foreach (var hit in Split(run.Value))
            {
                if (!hits.Any(h => h.Src == hit.Src)) hits.Add((hit.Src, hit.Dst, true));
                if (hit.Src.Length < 2 || Seen.Count >= 300) continue;
                // 성+이름은 성만 따로도 기억한다 (오가와 요코 → 小川)
                Seen.TryAdd(hit.Src, hit.Dst);
                if (hit.Family is { Length: >= 2 } f) Seen.TryAdd(f, hit.Dst[..hit.Dst.IndexOf(' ')]);
            }
        }
        foreach (var (src, dst) in Seen)
            if (!hits.Any(h => h.Src.Contains(src)) && AloneAt(text, src, 0) >= 0) hits.Add((src, dst, false));
        return hits;
    }

    // 伊織もえさん 처럼 성(한자) 뒤에 가나 이름이 이어지는 것
    private static readonly Regex KanaGiven = new("^[ぁ-ゖ]{2,4}[」』]?(?:さん|ちゃん|くん|先生)", RegexOptions.Compiled);

    /// <summary>
    /// 이름을 바꾼다. 호칭이 없던 이름은 앞뒤에 다른 한자가 붙지 않은 자리만.
    /// 앞말이나 뒤의 가나 이름과 붙으면 모델이 한 낱말로 읽어서("아니에요요코오") 띄어 준다.
    /// </summary>
    public static string Replace(string text, string name, string ko, bool called)
    {
        int Next(int from) => called ? (from > text.Length ? -1 : text.IndexOf(name, from, StringComparison.Ordinal)) : AloneAt(text, name, from);
        for (var i = Next(0); i >= 0;)
        {
            var put = (i > 0 && char.IsLetter(text[i - 1]) ? " " : "") + ko;
            var rest = text[(i + name.Length)..];
            if (KanaGiven.IsMatch(rest) && rest[0] is not ('の' or 'と' or 'は' or 'が' or 'を' or 'に' or 'さ' or 'ち' or 'く')) put += " ";
            text = text[..i] + put + rest;
            i = Next(i + put.Length);
        }
        return text;
    }

    /// <summary>앞뒤에 다른 한자가 붙지 않고 나오는 자리 (小川 이 小川町 의 일부로 나온 것은 뺀다). 없으면 -1.</summary>
    private static int AloneAt(string text, string name, int from)
    {
        for (var i = from > text.Length ? -1 : text.IndexOf(name, from, StringComparison.Ordinal); i >= 0; i = text.IndexOf(name, i + 1, StringComparison.Ordinal))
        {
            var end = i + name.Length;
            if ((i == 0 || !IsKanji(text[i - 1])) && (end == text.Length || !IsKanji(text[end]) || text[end] is '君' or '様')) return i; // 藤岡君落ち着いて
        }
        return -1;
    }

    private static bool IsKanji(char c) => c is >= '一' and <= '鿿' or '々';

    /// <summary>호칭 앞 한자 묶음에서 이름을 찾는다: 통째로, 아니면 성+이름(小川洋子), 아니면 직함 뒤의 이름(営業部石黒).</summary>
    private static IEnumerable<(string Src, string Dst, string? Family)> Split(string run)
    {
        var names = Names.Value;
        if (names.TryGetValue(run, out var whole)) return [(run, whole, null)];
        for (var i = 1; i < run.Length; i++)
            if (run.Length - i <= 3 && names.TryGetValue(run[..i], out var a) && names.TryGetValue(run[i..], out var b) && i >= 2)
                return [(run, $"{a} {b}", run[..i])];
        for (var n = Math.Min(4, run.Length - 1); n >= 2; n--)
            if (run.Length - n >= 2 && names.TryGetValue(run[^n..], out var tail)) return [(run[^n..], tail, null)];
        return [];
    }
}
