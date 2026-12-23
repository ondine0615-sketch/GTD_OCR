using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenLens.Settings;

/// <summary>
/// 사용자 설정. %APPDATA%\ScreenLens\settings.json에 저장한다.
/// API 키는 Windows DPAPI(현재 사용자 계정에 묶인 암호화)로 암호화해서 저장한다.
/// </summary>
public sealed class AppSettings
{
    public const string ModelAccurate = "claude-opus-5-5";
    public const string ModelFast = "claude-haiku-5-5";

    public const string ProviderLocal = "local";
    public const string ProviderClaude = "claude";

    public string Provider { get; set; } = ProviderLocal;

    /// <summary>내장 번역 파일 위치. 비워 두면 앱 폴더의 local\ 또는 개발용 mt_eval 폴더에서 찾는다.</summary>
    public string? LocalServerPath { get; set; }
    public string? LocalModelJa { get; set; }
    public string? LocalModelEn { get; set; }

    /// <summary>
    /// 첫 실행 때 내려받은 모델·번역 서버를 두는 곳: %LOCALAPPDATA%\ScreenLens\data (mt_eval 폴더와 같은 구조).
    /// 개발용: 환경 변수 SCREENLENS_DATA로 다른 폴더.
    /// </summary>
    public static string DataDir => Environment.GetEnvironmentVariable("SCREENLENS_DATA") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenLens", "data");

    /// <summary>
    /// 내려받을 주소(이 주소 + mt_eval 기준 상대 경로). 비워 두면 기본 주소.
    /// 개발용: 환경 변수 SCREENLENS_DOWNLOAD_URL.
    /// </summary>
    public string? DownloadBaseUrl { get; set; }
    // Hugging Face 공개 저장소 (mt_eval/scripts/hf_upload.py로 올린다)
    public const string DefaultDownloadBaseUrl = "https://huggingface.co/kyuman2/screenlens-models/resolve/main";

    [JsonIgnore]
    public string EffectiveDownloadUrl =>
        Environment.GetEnvironmentVariable("SCREENLENS_DOWNLOAD_URL") is { Length: > 0 } u ? u
        : !string.IsNullOrWhiteSpace(DownloadBaseUrl) ? DownloadBaseUrl : DefaultDownloadBaseUrl;

    public string ResolveLocal(string? configured, string relative)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        relative = relative.Replace('/', '\\');
        var appLocal = Path.Combine(AppContext.BaseDirectory, "local", Path.GetFileName(relative));
        if (File.Exists(appLocal)) return appLocal;
        var data = Path.Combine(DataDir, relative);
        if (File.Exists(data)) return data;
        // 개발 중: 앱 폴더에서 위로 올라가며 mt_eval 작업 폴더를 찾는다 (SCREENLENS_NODEV=1이면 안 찾음: 내려받기 시험용)
        if (Environment.GetEnvironmentVariable("SCREENLENS_NODEV") != "1")
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var p = Path.Combine(d.FullName, "mt_eval", relative);
                if (File.Exists(p)) return p;
            }
        return data; // 없으면 내려받을 자리
    }

    public const string OcrAuto = "auto", OcrScreen = "screen", OcrManga = "manga";

    /// <summary>글자 읽기 방식. 자동: 말풍선이 보이면 만화 전용, 아니면 Windows OCR.</summary>
    public string OcrMode { get; set; } = OcrAuto;
    public string? MangaModelDir { get; set; }

    [JsonIgnore]
    public string MangaDir => !string.IsNullOrWhiteSpace(MangaModelDir) ? MangaModelDir
        : Path.GetDirectoryName(Path.GetDirectoryName(ResolveLocal(null, Path.Combine("models", "manga", "detector", "detector.onnx"))))!;

    [JsonIgnore] public string LocalServer => ResolveLocal(LocalServerPath, Path.Combine("tools", "llama", "llama-server.exe"));
    [JsonIgnore] public string LocalJa => ResolveLocal(LocalModelJa, Path.Combine("models", "jakovn-12b-v2-q4.gguf"));
    [JsonIgnore] public string LocalEn => ResolveLocal(LocalModelEn, Path.Combine("models", "hymt2-7b-q4.gguf"));

    public const string DeviceAuto = "auto", DeviceGpu = "gpu", DeviceGpuSmall = "gpu_small", DeviceGpuFast = "gpu_fast",
        DeviceCpu = "cpu", DeviceCpuFast = "cpu_fast";

    /// <summary>번역 장치. 자동: 큰 GPU면 12B/7B, 작은 NVIDIA GPU면 1.8B를 GPU로, GPU가 없으면 1.8B를 CPU로.</summary>
    public string Device { get; set; } = DeviceAuto;

    /// <summary>작은 모델 (12B를 따라 배운 Hy-MT2 1.8B). 일본어·영어 모두 이 모델 하나로 번역한다.</summary>
    [JsonIgnore] public string LocalSmall => ResolveLocal(null, Path.Combine("models", "hymt2-1.8b-student3b-q8.gguf"));
    [JsonIgnore] public string LocalSmallFast => ResolveLocal(null, Path.Combine("models", "hymt2-1.8b-student3b-q4.gguf"));
    public string ClaudeModel { get; set; } = ModelAccurate;
    public string? ClaudeKeyProtected { get; set; }

    /// <summary>전체 화면 번역 단축키(KeyFull)를 켤지. 기본은 끔.</summary>
    public bool FullScreenEnabled { get; set; }

    // 단축키 ("Ctrl+Alt+Q", "F1" 같은 글자로 저장, 빈 칸이면 사용 안 함). 2026-12-14에 여러 번 바꿨다:
    // Ctrl+Shift+T/G/D/S(브라우저와 겹침) → F1~F4(F2 이름 바꾸기·F3 찾기를 막음, 노트북은 Fn 필요)
    // → Alt+Q/W/E/R(한글이 Alt+글자를 많이 쓰고, NVIDIA App 오버레이가 Alt+R) → Ctrl+Alt+Q/W/E/A/X.
    // Ctrl+Alt+글자는 유럽 자판에서 AltGr라서 대부분의 프로그램이 일부러 피한다. 확인한 범위(MS 공식 목록·검색):
    // Word는 Ctrl+Alt+R(®)·S(창 나누기)·C·V·T·D·F 등을 써서 R 대신 A로 했고, Excel은 V·P, 한글은 T·N·V를 쓴다.
    // 웨일·크롬·카카오톡·PowerToys·NVIDIA App에는 Ctrl+Alt+글자 단축키가 없다. (유럽 자판 사용자에게 배포하면 다시 볼 것)
    public string KeyRegion { get; set; } = DefaultKeyRegion;
    public string KeyPin { get; set; } = DefaultKeyPin;
    public string KeyClear { get; set; } = DefaultKeyClear;
    public string KeySave { get; set; } = DefaultKeySave;
    public string KeyFull { get; set; } = DefaultKeyFull;
    public const string DefaultKeyRegion = "Ctrl+Alt+Q", DefaultKeyPin = "Ctrl+Alt+W", DefaultKeyClear = "Ctrl+Alt+E",
        DefaultKeySave = "Ctrl+Alt+A", DefaultKeyFull = "Ctrl+Alt+X";

    /// <summary>구성 요소 확인 화면에서 "그래도 계속"을 눌렀는지 (다음 실행부터 문제 있을 때만 다시 띄운다).</summary>
    public bool PrereqAcknowledged { get; set; }

    [JsonIgnore]
    public string? ClaudeKey
    {
        get => Unprotect(ClaudeKeyProtected) ?? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        set => ClaudeKeyProtected = string.IsNullOrWhiteSpace(value) ? null : Protect(value.Trim());
    }

    /// <summary>API 번역 회사 (내장 번역은 local, Claude는 claude).</summary>
    public const string ProviderGpt = "gpt", ProviderGemini = "gemini";
    public string? OpenAiKeyProtected { get; set; }
    public string? GeminiKeyProtected { get; set; }

    /// <summary>고른 번역 회사의 API 키. 없으면 null (환경 변수 OPENAI_API_KEY·GEMINI_API_KEY도 본다).</summary>
    [JsonIgnore]
    public string? CurrentApiKey => KeyFor(Provider);

    public string? KeyFor(string provider) => provider switch
    {
        ProviderClaude => ClaudeKey,
        ProviderGpt => Unprotect(OpenAiKeyProtected) ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
        ProviderGemini => Unprotect(GeminiKeyProtected) ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
        _ => null,
    };

    /// <summary>키를 이 PC의 사용자 계정으로 암호화해서 저장한다. 빈 값이면 지운다.</summary>
    public void SetKey(string provider, string? value)
    {
        var protectedValue = string.IsNullOrWhiteSpace(value) ? null : Protect(value.Trim());
        switch (provider)
        {
            case ProviderClaude: ClaudeKeyProtected = protectedValue; break;
            case ProviderGpt: OpenAiKeyProtected = protectedValue; break;
            case ProviderGemini: GeminiKeyProtected = protectedValue; break;
        }
    }

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenLens");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* 손상된 설정은 기본값으로 */ }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    private static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));

    private static string? Unprotect(string? b64)
    {
        if (string.IsNullOrEmpty(b64)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(b64), null, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }
}
