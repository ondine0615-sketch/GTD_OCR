using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using ScreenLens.Settings;
using ScreenLens.Translate;

namespace ScreenLens.Setup;

/// <summary>
/// 첫 실행 때 내려받는 파일들. 설치 프로그램에는 앱만 넣고, 모델·번역 서버는 필요한 것만 받는다:
/// 내 API 키(Claude)로 번역하는 사람은 번역 모델을 받지 않는다. 만화 인식 모델은 번역 방식과 상관없이 쓴다.
/// 목록(크기·SHA-256)은 Setup\downloads.json (mt_eval/scripts/make_download_list.py로 만든다).
/// </summary>
public static class Downloads
{
    public sealed record FileEntry(string path, long size, string sha256);

    private static readonly Lazy<Dictionary<string, FileEntry[]>> Packs = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ScreenLens.downloads.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, FileEntry[]>>(s)!;
    });

    /// <summary>만화 인식에 필요한 묶음 (Windows OCR만 쓰면 빈 목록).</summary>
    public static string[] MangaPacks(AppSettings s) => s.OcrMode == AppSettings.OcrScreen ? [] : ["manga"];

    /// <summary>지금 설정(번역 방식·장치)의 내장 번역에 필요한 묶음. Claude로 번역하면 빈 목록.</summary>
    public static string[] TranslatePacks(AppSettings s)
    {
        if (s.Provider != AppSettings.ProviderLocal) return [];
        var plan = DevicePlan.Choose(s);
        var list = new List<string> { "server" };
        if (plan.Ja.Gpu) list.Add("server-cuda");
        foreach (var model in new[] { plan.Ja.Path, plan.En.Path })
        {
            var name = Path.GetFileName(model);
            var pack = Packs.Value.FirstOrDefault(p => p.Value.Any(f => Path.GetFileName(f.path) == name)).Key;
            if (pack != null && !list.Contains(pack)) list.Add(pack);
        }
        return [.. list];
    }

    /// <summary>묶음 중 아직 없는 파일.</summary>
    public static List<FileEntry> Missing(AppSettings s, IEnumerable<string> packs) =>
        packs.SelectMany(p => Packs.Value.TryGetValue(p, out var f) ? f : [])
            .Where(f => !File.Exists(s.ResolveLocal(null, f.path)))
            .DistinctBy(f => f.path).ToList();

    public static long Bytes(IEnumerable<FileEntry> files) => files.Sum(f => f.size);

    public static string Gb(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0}GB" : $"{Math.Max(1, bytes / 1_000_000)}MB";

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// 파일들을 DataDir에 내려받는다. 받는 중에는 '.part'로 두고(끊기면 이어서 받음), SHA-256이 맞을 때만 제 이름으로 바꾼다.
    /// progress: (받은 바이트, 전체 바이트)
    /// </summary>
    public static async Task DownloadAsync(AppSettings s, IReadOnlyList<FileEntry> files, IProgress<(long done, long total)> progress, CancellationToken ct)
    {
        var baseUrl = s.EffectiveDownloadUrl.TrimEnd('/');
        if (baseUrl.Length == 0) throw new InvalidOperationException("내려받을 주소가 아직 정해지지 않았어요.");
        long total = Bytes(files), before = 0;
        foreach (var f in files)
        {
            var target = Path.Combine(AppSettings.DataDir, f.path.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var part = target + ".part";
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var have = File.Exists(part) ? new FileInfo(part).Length : 0;
                    if (have > f.size) { File.Delete(part); have = 0; }
                    if (have < f.size)
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/" + f.path);
                        if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
                        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                        res.EnsureSuccessStatusCode();
                        if (have > 0 && res.StatusCode != System.Net.HttpStatusCode.PartialContent) have = 0; // 이어받기를 지원하지 않는 서버
                        await using var src = await res.Content.ReadAsStreamAsync(ct);
                        await using var dst = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                        var buf = new byte[1 << 20];
                        long got = have, lastReport = 0;
                        int n;
                        while ((n = await src.ReadAsync(buf, ct)) > 0)
                        {
                            await dst.WriteAsync(buf.AsMemory(0, n), ct);
                            got += n;
                            if (got - lastReport > 4_000_000) { lastReport = got; progress.Report((before + got, total)); }
                        }
                    }
                    if (!string.Equals(await HashAsync(part, ct), f.sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(part);
                        throw new IOException($"{Path.GetFileName(f.path)} 파일이 손상되어 받았어요.");
                    }
                    File.Move(part, target, overwrite: true);
                    break;
                }
                catch (Exception e) when (attempt < 2 && e is HttpRequestException or IOException && !ct.IsCancellationRequested)
                {
                    await Task.Delay(2000, ct); // 잠깐 끊긴 것이면 이어서 다시 받는다
                }
            }
            before += f.size;
            progress.Report((before, total));
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
    }
}
