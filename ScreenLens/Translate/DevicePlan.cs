using Microsoft.Win32;
using ScreenLens.Settings;

namespace ScreenLens.Translate;

/// <summary>
/// 이 PC에서 내장 번역을 어떤 모델·장치로 돌릴지 정한다. 자동은 속도 우선:
/// - NVIDIA GPU(3GB 이상): 1.8B 학습 모델을 GPU로, 말풍선 8개 동시 (12B보다 약 5배 빠름, 품질 차이 작음)
/// - 그 외(GPU 없음·AMD·인텔 내장): 1.8B 4비트를 CPU로, 6개 동시
/// 12B/7B(최고 품질)와 CPU 8비트(품질 우선)는 설정에서 직접 고를 때만 쓴다.
/// 동시 개수는 RTX 4060·i5-14600KF에서 저장한 만화 14페이지로 잰 값 (더 늘려도 빨라지지 않았다).
/// </summary>
public sealed record DevicePlan(LocalEngine.ModelSpec Ja, LocalEngine.ModelSpec En, string Label, string Tier)
{
    /// <summary>실패했을 때 한 단계 아래 장치. 가장 아래면 null.</summary>
    public static string? Lower(string tier, bool gpuUnusable = false) => tier switch
    {
        // GPU 자체를 못 쓰면 GPU 단계는 건너뛰고 CPU로
        AppSettings.DeviceGpu => gpuUnusable ? AppSettings.DeviceCpuFast : AppSettings.DeviceGpuSmall,
        AppSettings.DeviceGpuSmall => AppSettings.DeviceCpuFast,
        AppSettings.DeviceGpuFast => AppSettings.DeviceCpuFast,
        AppSettings.DeviceCpu => AppSettings.DeviceCpuFast,
        _ => null,
    };

    /// <summary>안내 문구용 이름.</summary>
    public static string Describe(string tier) => tier switch
    {
        AppSettings.DeviceGpu => "GPU · 고품질 모델",
        AppSettings.DeviceGpuSmall => "GPU · 빠른 모델",
        AppSettings.DeviceGpuFast => "GPU · 빠른 모델 가벼운 버전",
        AppSettings.DeviceCpu => "CPU · 빠른 모델",
        AppSettings.DeviceCpuFast => "CPU · 빠른 모델 가벼운 버전",
        _ => tier,
    };

    /// <summary>고품질 모델 파일이 이 PC에 있는지. 배포판에서는 내려받지 않으므로 직접 넣은 경우에만 있다.</summary>
    public static bool HasBigModels(AppSettings s) => System.IO.File.Exists(s.LocalJa) && System.IO.File.Exists(s.LocalEn);

    public static DevicePlan Choose(AppSettings s)
    {
        var device = s.Device;
        // 예전에 고품질을 골라 둔 설정: 파일이 없으면 빠른 모델로
        if (device == AppSettings.DeviceGpu && !HasBigModels(s)) device = AppSettings.DeviceAuto;
        if (device == AppSettings.DeviceAuto)
            device = NvidiaVramGb() >= 3 ? AppSettings.DeviceGpuSmall : AppSettings.DeviceCpuFast;

        switch (device)
        {
            case AppSettings.DeviceGpu:
                return new(new("ja-gpu", s.LocalJa, Big: true), new("en-gpu", s.LocalEn, Big: true), "GPU 최고 품질", device);
            case AppSettings.DeviceGpuSmall:
            {
                var m = new LocalEngine.ModelSpec("small-gpu", s.LocalSmall, Gpu: true, HyMt: true, Parallel: 8);
                return new(m, m, "GPU", device);
            }
            case AppSettings.DeviceGpuFast:
            {
                // 4비트: 글자 하나 내는 시간이 30% 짧다 (RTX 4060, 말풍선 8개 동시 11.8 → 8.3ms). 품질은 조금 낮다 (COMET 일본어 0.940 → 0.931)
                var m = new LocalEngine.ModelSpec("small-gpu-q4", s.LocalSmallFast, Gpu: true, HyMt: true, Parallel: 8);
                return new(m, m, "GPU 빠르게", device);
            }
            case AppSettings.DeviceCpu:
            {
                var m = new LocalEngine.ModelSpec("small-cpu", s.LocalSmall, Gpu: false, HyMt: true, Parallel: 6);
                return new(m, m, "CPU 품질 우선", device);
            }
            default:
            {
                var m = new LocalEngine.ModelSpec("small-cpu-q4", s.LocalSmallFast, Gpu: false, HyMt: true, Parallel: 6);
                return new(m, m, "CPU", AppSettings.DeviceCpuFast);
            }
        }
    }

    private static double? _vram;

    /// <summary>가장 큰 NVIDIA GPU의 전용 메모리(GB). 없으면 0. 드라이버가 레지스트리에 적어 둔 값을 읽는다.</summary>
    public static double NvidiaVramGb()
    {
        if (_vram is { } v) return v;
        double best = 0;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var name in cls?.GetSubKeyNames() ?? [])
            {
                if (!name.All(char.IsDigit)) continue;
                try
                {
                    using var k = cls!.OpenSubKey(name);
                    var desc = (k?.GetValue("DriverDesc") as string ?? "") + (k?.GetValue("ProviderName") as string ?? "");
                    if (!desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) continue;
                    var bytes = k!.GetValue("HardwareInformation.qwMemorySize") switch
                    {
                        long l => l,
                        byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                        int i => (uint)i,
                        byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
                        _ => 0L,
                    };
                    best = Math.Max(best, bytes / 1024.0 / 1024 / 1024);
                }
                catch { /* 읽을 수 없는 장치는 건너뛴다 */ }
            }
        }
        catch { }
        _vram = best;
        return best;
    }
}
