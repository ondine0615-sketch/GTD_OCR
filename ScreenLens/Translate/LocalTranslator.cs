using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScreenLens.Translate;

/// <summary>
/// 내장(오프라인) 번역. 블록마다 언어를 보고 일본어는 대사 특화 모델(ja-ko-vn 12B v2),
/// 영어는 번역 전용 모델(Hy-MT2 7B)로 보낸다. 지금 떠 있는 모델의 언어부터 처리해서 모델 교체를 줄이고,
/// 같은 언어의 블록은 여러 개를 동시에 요청해 끝나는 대로 덮어쓴다.
/// </summary>
public sealed class LocalTranslator(LocalEngine engine, LocalEngine.ModelSpec ja, LocalEngine.ModelSpec en, string? deviceLabel = null) : ITranslator
{
    public string DisplayName => deviceLabel is null ? "내장 번역" : $"내장 번역 ({deviceLabel})";

    private enum Lang { Ja, En, Zh, Keep }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Lang, string), string> Cache = new();

    /// <summary>미리 시작한 번역 (글자 인식이 아직 다른 말풍선을 읽는 동안 먼저 보낸 것).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Lang, string), Task<string>> Pending = new();

    /// <summary>개발용: 시간 잴 때 이전 번역을 기억에서 지운다.</summary>
    internal static void ClearCache() => Cache.Clear();

    /// <summary>용어집 파일이 바뀌면 이전 번역을 버린다 (Glossary가 호출).</summary>
    internal static void ClearCacheForGlossary() => Cache.Clear();

    /// <summary>
    /// 말풍선 하나를 다 읽자마자 번역을 먼저 시작한다. 나중에 TranslateAsync가 같은 글을 만나면 이 결과를 기다려 쓴다.
    /// 지금 떠 있는 모델로 번역할 수 있을 때만 한다 (모델을 바꿔 띄워야 하면 원래 순서대로).
    /// </summary>
    public void Prefetch(string text, CancellationToken ct)
    {
        var lang = Detect(text);
        if (lang == Lang.Keep || ct.IsCancellationRequested || Cache.ContainsKey((lang, text))) return;
        var spec = lang == Lang.Ja ? ja : en;
        if (engine.LoadedKey != spec.Key) return;
        Pending.GetOrAdd((lang, text), key => Start(key));

        async Task<string> Start((Lang L, string T) key)
        {
            try
            {
                // 번역 도중 페이지를 또 넘기면 취소한다: 넘김 애니메이션 중 읽은 글이 서버 자리를 차지하지 않게
                var ko = await TranslateOne(key.L, key.T, ct);
                Cache[key] = ko;
                return ko;
            }
            finally { Pending.TryRemove(key, out _); }
        }
    }

    public Task TranslateAsync(IReadOnlyList<string> blocks, Action<int, string> onBlock, CancellationToken ct) =>
        TranslateAsync(blocks, null, onBlock, ct);

    /// <summary>
    /// hints: 문자 인식이 판단한 덩어리별 언어. 중국어는 글자만으로 일본어와 구분하기 어려워서 인식 결과를 따른다.
    /// 중국어는 대사 특화 모델(일본어 전용)이 못 하므로 Hy-MT2로 보낸다.
    /// </summary>
    public async Task TranslateAsync(IReadOnlyList<string> blocks, IReadOnlyList<Ocr.TextLang>? hints,
        Action<int, string> onBlock, CancellationToken ct)
    {
        var groups = blocks.Select((t, i) =>
        {
            var l = Detect(t);
            if (l == Lang.Ja && hints != null && i < hints.Count && hints[i] == Ocr.TextLang.Chinese) l = Lang.Zh;
            return (i, t, lang: l);
        }).ToList();
        foreach (var g in groups.Where(g => g.lang == Lang.Keep)) onBlock(g.i, g.t);
        // 이 페이지에 나온 이름을 먼저 모두 기억한다: 호칭 없이 먼저 나온 대사에서도 알아보게
        foreach (var g in groups.Where(g => g.lang == Lang.Ja)) NameBook.Find(g.t);

        // 같은 페이지를 다시 번역하거나 같은 대사가 또 나오면 바로 보여 준다
        foreach (var g in groups.ToList())
        {
            if (g.lang != Lang.Keep && Cache.TryGetValue((g.lang, g.t), out var hit)) { onBlock(g.i, hit); groups.Remove(g); }
        }

        var order = engine.LoadedKey == en.Key ? new[] { Lang.En, Lang.Zh, Lang.Ja } : new[] { Lang.Ja, Lang.En, Lang.Zh };
        foreach (var lang in order)
        {
            var items = groups.Where(g => g.lang == lang).ToList();
            if (items.Count == 0) continue;
            var spec = lang == Lang.Ja ? ja : en;
            await engine.EnsureAsync(spec, ct);

            using var gate = new SemaphoreSlim(spec.Parallel);
            await Task.WhenAll(items.Select(async it =>
            {
                // 미리 시작한 번역이 있으면 그걸 기다린다 (서버 자리를 차지하지 않으므로 순서 대기 없이)
                if (Pending.TryGetValue((lang, it.t), out var pending))
                {
                    try { onBlock(it.i, await pending.WaitAsync(ct)); return; }
                    catch (Exception) when (!ct.IsCancellationRequested) { /* 실패하면 아래에서 다시 번역 */ }
                }
                await gate.WaitAsync(ct);
                try
                {
                    if (!Cache.TryGetValue((lang, it.t), out var ko)) // 기다리는 사이 미리 번역이 끝났을 수 있다
                    {
                        ko = await TranslateOne(lang, it.t, ct);
                        if (Cache.Count > 5000) Cache.Clear();
                        Cache[(lang, it.t)] = ko;
                    }
                    onBlock(it.i, ko);
                }
                finally { gate.Release(); }
            }));
        }
    }

    private async Task<string> TranslateOne(Lang lang, string text, CancellationToken ct)
    {
        // 입력(원문 약 1토큰/글자 + 지시문)과 출력이 서버의 요청당 한도 안에 들어가게 한다.
        var maxTokens = Math.Clamp(text.Length * 3 + 32, 32, Math.Max(64, LocalEngine.SlotTokens - 80 - text.Length * 2));
        try
        {
            if (lang == Lang.Ja && !ja.HyMt)
            {
                // ja-ko-vn: 원문만 넣는 단일 턴 완성 모드 (모델 템플릿의 고정 시스템 문구 그대로)
                var hint = Glossary.Match(text);
                var userTurn = text.Trim() + (hint is null ? "" : $"\n(용어: {hint})");
                var prompt = "<start_of_turn>system\n당신은 전문 일한 번역가입니다. 주어진 일본어를 한국어로 번역하세요.<end_of_turn>\n"
                           + $"<start_of_turn>user\n{userTurn}<end_of_turn>\n<start_of_turn>model\n";
                var body = new JsonObject
                {
                    ["prompt"] = prompt, ["n_predict"] = maxTokens, ["temperature"] = 0,
                    ["repeat_penalty"] = 1.05, ["stop"] = new JsonArray("<end_of_turn>"), ["cache_prompt"] = true,
                };
                var r = await Post("/completion", body, ct);
                return NormalizeKo(r["content"]?.GetValue<string>() ?? "");
            }
            else
            {
                var src = lang == Lang.Ja ? Glossary.ReplaceNames(text) : text;
                // Hy-MT2: 제조사 권장 지시문 (중국어가 끼면 중국어 지시문, 아니면 영어 지시문)
                var prompt = lang == Lang.Zh
                    ? $"将以下文本翻译为韩语，注意只需要输出翻译后的结果，不要额外解释：\n\n{text.Trim()}"
                    : $"Translate the following segment into Korean, without additional explanation.\n\n{src.Trim()}"
                      + (Glossary.Match(text) is { } hint ? $"\n\n(용어: {hint})" : "");
                var body = new JsonObject
                {
                    ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
                    ["max_tokens"] = maxTokens, ["temperature"] = 0,
                };
                var r = await Post("/v1/chat/completions", body, ct);
                var ko = r["choices"]?[0]?["message"]?["content"]?.GetValue<string>().Trim() ?? "";
                // 1.8B 학습 모델은 12B의 번역을 따라 배워서 일본어 문장부호가 남을 수 있다
                return lang == Lang.Ja ? NormalizeKo(ko) : ko;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is not TranslatorException)
        {
            throw new TranslatorException("내장 번역 실패: " + e.Message, e);
        }
    }

    private async Task<JsonNode> Post(string path, JsonObject body, CancellationToken ct)
    {
        using var r = await engine.Http.PostAsJsonAsync(new Uri(engine.BaseUri!, path), body, ct);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<JsonNode>(ct) ?? throw new TranslatorException("내장 번역 응답이 비어 있어요.");
    }

    /// <summary>ja-ko-vn은 원문 문장부호(。、！？)를 그대로 두도록 학습돼서 한국어 문장부호로 바꾼다 (mt_eval의 normalize_ko와 같은 규칙).</summary>
    internal static string NormalizeKo(string s)
    {
        s = s.Replace('　', ' ').Replace("…。", "…");
        s = Regex.Replace(s, @"。(?=\S)", ". ").Replace("。", ".");
        s = Regex.Replace(s, @"、(?=\S)", ", ").Replace("、", ",");
        s = s.Replace('！', '!').Replace('？', '?');
        s = Regex.Replace(s, @"(?<=[가-힣])ー", "~");
        return Regex.Replace(s, " {2,}", " ").Trim();
    }

    /// <summary>가나가 있거나 한자가 2자 이상이면 일본어, 영문자가 있으면 영어, 나머지(한국어·숫자·기호)는 그대로 둔다.</summary>
    private static Lang Detect(string s)
    {
        int kana = 0, kanji = 0, latin = 0, hangul = 0;
        foreach (var c in s)
        {
            if (c is >= '぀' and <= 'ヿ') kana++;
            else if (c is >= '一' and <= '鿿') kanji++;
            else if (c is >= '가' and <= '힣') hangul++;
            else if (char.IsAsciiLetter(c)) latin++;
        }
        if (kana > 0 || kanji >= 2) return Lang.Ja;
        if (hangul > latin) return Lang.Keep;
        return latin >= 2 ? Lang.En : Lang.Keep;
    }
}
