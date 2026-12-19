using ScreenLens.Ocr;
using ScreenLens.Settings;
using ScreenLens.Translate;

namespace ScreenLens.Setup;

/// <summary>구성 요소 하나의 확인 결과와 해결 방법.</summary>
public sealed record Prereq(
    string Title,
    string Why,
    bool Ok,
    bool Required,
    string? HelpLabel = null,
    string? HelpUrl = null,          // 설치 안내 링크 (ms-settings: 또는 https:)
    string? AdminFixCommand = null,  // 관리자 PowerShell로 바로 설치하는 명령
    bool OpensSettings = false,      // 앱 설정 창에서 해결하는 항목
    bool OffersRestart = false,      // Windows 다시 시작으로 해결하는 항목
    string[]? DownloadPacks = null); // 내려받기 버튼으로 해결하는 항목 (Downloads의 묶음 이름)

/// <summary>
/// 앱을 쓰는 데 필요한 구성 요소를 확인한다. 첫 실행과 설치 직후에 보여 주고,
/// 빠진 것이 있으면 설치 링크나 자동 설치 버튼을 안내한다.
/// .NET 런타임은 앱에 함께 들어 있으므로(self-contained) 확인하지 않는다.
/// </summary>
public static class Prerequisites
{
    public const int MinBuild = 19041; // Windows 10 2004: 캡처 제외(WDA_EXCLUDEFROMCAPTURE) 지원

    public static List<Prereq> Check(AppSettings settings)
    {
        var list = new List<Prereq>();
        var build = Environment.OSVersion.Version.Build;
        list.Add(new Prereq(
            $"Windows 10 2004 이상 (현재 빌드 {build})",
            "번역 결과를 덮어쓴 창이 다시 인식되지 않게 하는 기능이 필요해요.",
            build >= MinBuild, true,
            "Windows 업데이트 열기", "ms-settings:windowsupdate"));

        // Windows 업데이트가 재시작을 기다리고 있으면 언어팩(선택적 기능) 설치가 재시작 전까지 끝나지 않는다.
        if (RebootPending())
            list.Add(new Prereq(
                "Windows 다시 시작 필요",
                "Windows 업데이트나 언어팩 설치가 재시작을 기다리고 있어요. 다시 시작해야 OCR 언어팩 설치가 마무리돼요.",
                false, true,
                "Windows 업데이트 열기", "ms-settings:windowsupdate",
                OffersRestart: true));

        var langs = SafeLangs();
        var hasJa = langs.Any(l => l.StartsWith("ja", StringComparison.OrdinalIgnoreCase));
        list.Add(new Prereq(
            "Windows OCR 일본어 언어팩",
            "화면의 일본어를 읽는 데 필요해요. (Windows 내장, 무료, 약 2MB)",
            hasJa, true,
            "언어 설정 열기", "ms-settings:regionlanguage",
            "Add-WindowsCapability -Online -Name 'Language.OCR~~~ja-JP~0.0.1.0'"));

        // 첫 실행 때 내려받는 파일 (설치 프로그램에는 들어 있지 않다)
        var manga = Downloads.MangaPacks(settings);
        if (manga.Length > 0)
        {
            var miss = Downloads.Missing(settings, manga);
            list.Add(new Prereq(
                miss.Count == 0 ? "만화 인식 모델" : $"만화 인식 모델 ({Downloads.Gb(Downloads.Bytes(miss))})",
                "만화 말풍선을 찾고 세로쓰기 일본어를 읽어요. 번역 방식과 상관없이 쓰여요. 없으면 Windows 기본 글자 인식만 써서 만화는 잘 못 읽어요.",
                // 자동(기본값)도 만화 화면이면 이 모델을 쓴다. 없으면 예전 방식(Windows 글자 인식)으로 돌아가 번역·식자가 크게 나빠지므로 필수.
                miss.Count == 0, true, DownloadPacks: manga));
        }
        var tr = Downloads.TranslatePacks(settings);
        if (tr.Length > 0)
        {
            var miss = Downloads.Missing(settings, tr);
            list.Add(new Prereq(
                miss.Count == 0 ? $"내장 번역 파일 ({DevicePlan.Choose(settings).Label})" : $"내장 번역 파일 ({DevicePlan.Choose(settings).Label}, {Downloads.Gb(Downloads.Bytes(miss))})",
                DevicePlan.Choose(settings).Ja.Gpu
                    ? "NVIDIA GPU용 번역 파일이에요. 인터넷 없이 이 PC에서 번역하고, 한 페이지 약 1.5초 걸려요."
                    : "GPU가 없어서 CPU용 번역 파일(작은 4비트 모델)을 받아요. 인터넷 없이 번역하고, 한 페이지 약 4초(3~8초) 걸려요.",
                miss.Count == 0, true, DownloadPacks: tr));
        }

        var api = settings.Provider;
        var (apiName, apiUrl) = api switch
        {
            AppSettings.ProviderGpt => ("GPT (OpenAI)", "https://platform.openai.com/api-keys"),
            AppSettings.ProviderGemini => ("Gemini", "https://aistudio.google.com/apikey"),
            _ => ("Claude", "https://platform.claude.com/settings/keys"),
        };
        list.Add(new Prereq(
            $"번역 API 키 ({apiName})",
            "Claude·GPT·Gemini 중 API로 번역할 때만 필요해요 (내장 번역은 키 없이 동작). 키는 이 PC의 사용자 계정으로 암호화해서 저장돼요.",
            !string.IsNullOrWhiteSpace(settings.CurrentApiKey), api != AppSettings.ProviderLocal,
            "API 키 발급 페이지", apiUrl,
            OpensSettings: true));
        return list;
    }

    public static bool RebootPending()
    {
        try
        {
            using var cbs = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            using var wu = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            return cbs != null || wu != null;
        }
        catch { return false; }
    }

    private static IReadOnlyList<string> SafeLangs()
    {
        try { return OcrService.InstalledLanguages(); }
        catch { return []; }
    }
}
