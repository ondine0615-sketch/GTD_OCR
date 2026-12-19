namespace ScreenLens.Translate;

/// <summary>
/// 번역 엔진 공통 인터페이스. 블록 여러 개를 한 번에 받아서, 하나씩 끝날 때마다 onBlock으로 알린다.
/// Claude 외에 GPT, Perplexity, 무료 API(Gemini, Microsoft, DeepL), 로컬 모델을 같은 방식으로 붙인다.
/// </summary>
public interface ITranslator
{
    string DisplayName { get; }

    Task TranslateAsync(IReadOnlyList<string> blocks, Action<int, string> onBlock, CancellationToken ct);
}

public class TranslatorException(string message, Exception? inner = null) : Exception(message, inner);
