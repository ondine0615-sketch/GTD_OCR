using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScreenLens.Translate;

/// <summary>
/// GPT(OpenAI)·Gemini(Google) 번역. Claude와 같은 번역 규칙(ClaudeTranslator.SystemPrompt)과 <b id="N"> 형식을 쓴다.
/// 응답을 스트리밍하지 않고 한 번에 받아서, 응답이 다 오면 블록을 한꺼번에 알린다.
/// </summary>
public sealed class OpenAiTranslator(string apiKey, string model = "gpt-4.1-mini") : ITranslator
{
    public string DisplayName => "GPT (OpenAI)";

    public async Task TranslateAsync(IReadOnlyList<string> blocks, Action<int, string> onBlock, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = ClaudeTranslator.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = ApiText.Input(blocks) }),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions") { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var json = await ApiText.SendAsync(req, "GPT", ct);
        var answer = json["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
        ApiText.Emit(answer, blocks.Count, onBlock, "GPT");
    }
}

public sealed class GeminiTranslator(string apiKey, string model = "gemini-2.5-flash") : ITranslator
{
    public string DisplayName => "Gemini";

    public async Task TranslateAsync(IReadOnlyList<string> blocks, Action<int, string> onBlock, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = ClaudeTranslator.SystemPrompt }) },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = ApiText.Input(blocks) }),
            }),
            ["generationConfig"] = new JsonObject { ["temperature"] = 0 },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent")
        {
            Content = JsonContent.Create(body),
        };
        req.Headers.Add("x-goog-api-key", apiKey);
        var json = await ApiText.SendAsync(req, "Gemini", ct);
        var answer = json["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? "";
        ApiText.Emit(answer, blocks.Count, onBlock, "Gemini");
    }
}

/// <summary>API 번역 공통 부분: 요청 보내기, 오류 정리, 응답에서 블록 꺼내기.</summary>
internal static partial class ApiText
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    public static string Input(IReadOnlyList<string> blocks)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < blocks.Count; i++)
            sb.Append("<b id=\"").Append(i + 1).Append("\">").Append(blocks[i]).Append("</b>\n");
        return sb.ToString();
    }

    public static async Task<JsonNode> SendAsync(HttpRequestMessage req, string name, CancellationToken ct)
    {
        try
        {
            using var res = await Http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
                throw new TranslatorException($"{name} 번역 실패 ({(int)res.StatusCode}): {Short(text)}");
            return JsonNode.Parse(text) ?? throw new TranslatorException($"{name}가 빈 응답을 보냈어요.");
        }
        catch (OperationCanceledException) { throw; }
        catch (TranslatorException) { throw; }
        catch (Exception e) { throw new TranslatorException($"{name} 번역 실패: {Short(e.Message)}", e); }
    }

    public static void Emit(string answer, int count, Action<int, string> onBlock, string name)
    {
        var done = 0;
        foreach (Match m in BlockRegex().Matches(answer))
        {
            var id = int.Parse(m.Groups[1].Value) - 1;
            if (id >= 0 && id < count) { onBlock(id, m.Groups[2].Value.Trim()); done++; }
        }
        if (done == 0) throw new TranslatorException($"{name}가 번역 결과를 돌려주지 않았어요.");
    }

    private static string Short(string s) => s.Length > 160 ? s[..160] + "…" : s;

    [GeneratedRegex("""<b id="(\d+)">(.*?)</b>""", RegexOptions.Singleline)]
    private static partial Regex BlockRegex();
}
