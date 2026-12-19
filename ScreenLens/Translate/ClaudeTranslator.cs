using System.Text;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace ScreenLens.Translate;

/// <summary>
/// Claude 스트리밍 번역. 모든 블록을 한 요청에 보내서 화면 전체의 문맥을 살리고,
/// 응답에서 &lt;b id="N"&gt;…&lt;/b&gt;가 하나 닫힐 때마다 바로 덮어쓰기에 반영한다.
/// </summary>
public sealed partial class ClaudeTranslator(string apiKey, string model) : ITranslator
{
    private readonly AnthropicClient _client = new() { ApiKey = apiKey };

    public string DisplayName => model.Contains("haiku") ? "Claude Haiku" : "Claude Opus";

    internal const string SystemPrompt = """
        You translate on-screen text captured by OCR into natural Korean. Your translations are drawn
        directly on top of the original text (like Google Lens), so they must fit roughly the same space.

        Input: numbered blocks <b id="N">…</b>. Each block is one region of the screen. Line breaks inside a
        block are either one sentence wrapped across lines, or separate items (menu entries, list items,
        buttons, table cells). Join wrapped sentences into flowing Korean; keep separate items on separate lines.

        Output: every block as <b id="N">translation</b>, same ids, same order, nothing else.
        - Concise, natural Korean that a Korean UI, game, manga or article would actually use.
        - Keep numbers, code, URLs, file names and product names as they are.
        - Silently fix obvious OCR mistakes using context from the other blocks.
        - If a block is already Korean, or is only symbols or numbers, output it unchanged.
        """;

    public async Task TranslateAsync(IReadOnlyList<string> blocks, Action<int, string> onBlock, CancellationToken ct)
    {
        var user = new StringBuilder();
        for (var i = 0; i < blocks.Count; i++)
            user.Append("<b id=\"").Append(i + 1).Append("\">").Append(blocks[i]).Append("</b>\n");

        var opus = model.Contains("opus");
        var p = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 16000,
            System = SystemPrompt,
            OutputConfig = new BetaOutputConfig { Effort = Effort.Low },
            Messages = [new BetaUserMessageParam { Content = user.ToString() }],
        };
        if (opus)
        {
            // 안전 분류기가 거절하면 서버에서 대체 모델로 다시 처리한다.
            p = p with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };
        }

        var buf = new StringBuilder();
        var parsedUpTo = 0;
        var emitted = new HashSet<int>();
        try
        {
            await foreach (var ev in _client.Beta.Messages.CreateStreaming(p, ct))
            {
                if (ev.TryPickContentBlockDelta(out var d) && d.Delta.TryPickText(out var t))
                {
                    buf.Append(t.Text);
                    parsedUpTo = Emit(buf, parsedUpTo, blocks.Count, emitted, onBlock);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            throw new TranslatorException("Claude 번역 실패: " + Short(e.Message), e);
        }
        Emit(buf, parsedUpTo, blocks.Count, emitted, onBlock);
        if (emitted.Count == 0) throw new TranslatorException("Claude가 번역 결과를 돌려주지 않았어요.");
    }

    private static int Emit(StringBuilder buf, int from, int count, HashSet<int> emitted, Action<int, string> onBlock)
    {
        var s = buf.ToString();
        var last = from;
        foreach (Match m in BlockRegex().Matches(s, from))
        {
            var id = int.Parse(m.Groups[1].Value) - 1;
            if (id >= 0 && id < count && emitted.Add(id)) onBlock(id, m.Groups[2].Value.Trim());
            last = m.Index + m.Length;
        }
        return last;
    }

    private static string Short(string s) => s.Length > 160 ? s[..160] + "…" : s;

    [GeneratedRegex("""<b id="(\d+)">(.*?)</b>""", RegexOptions.Singleline)]
    private static partial Regex BlockRegex();
}
