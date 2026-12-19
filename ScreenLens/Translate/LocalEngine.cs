using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ScreenLens.Translate;

/// <summary>
/// 내장 번역 모델 실행기. llama.cpp의 llama-server를 자식 프로세스로 띄우고 HTTP로 번역을 요청한다.
/// 8GB GPU에는 일본어 모델(12B)과 영어 모델(7B)이 함께 올라가지 않아서, 한 번에 하나만 띄우고
/// 언어가 바뀌면 모델을 바꿔 띄운다. 앱이 죽어도 서버가 남지 않도록 작업 개체(Job)에 묶는다.
/// </summary>
/// <summary>번역 모델을 지정한 장치로 띄우지 못함. Reason은 사용자에게 그대로 보여 줄 설명.</summary>
public sealed class DeviceStartException(string reason, bool gpuUnusable = false) : TranslatorException(reason)
{
    public string Reason { get; } = reason;

    /// <summary>GPU 자체를 쓸 수 없음 (없음·드라이버·지원 안 되는 카드). 이때는 GPU 단계를 건너뛰고 CPU로 간다.</summary>
    public bool GpuUnusable { get; } = gpuUnusable;
}

public sealed class LocalEngine : IDisposable
{
    /// <summary>Gpu: GPU에 올릴지 (아니면 CPU만으로). HyMt: Hy-MT2 계열(대화형 지시문)인지, 아니면 ja-ko-vn(완성형).</summary>
    /// <param name="Big">8GB GPU에 겨우 들어가는 큰 모델(12B/7B): GPU 메모리를 아끼는 설정으로 띄운다.</param>
    public sealed record ModelSpec(string Key, string Path, bool Gpu = true, bool HyMt = false, int Parallel = 3, bool Big = false);

    private readonly string _serverExe;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IntPtr _job = CreateKillOnCloseJob();
    private Process? _proc;
    private string? _loadedKey;

    public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromMinutes(2) };
    public Uri? BaseUri { get; private set; }
    public string? LoadedKey => _proc is { HasExited: false } ? _loadedKey : null;

    /// <summary>한 번에 처리할 요청 수의 기본값. 모델마다 ModelSpec.Parallel로 정한다 (말풍선 여러 개를 동시에 번역).</summary>
    public const int Parallel = 3;

    /// <summary>요청 하나(입력+출력)가 쓸 수 있는 최대 토큰 수.</summary>
    public const int SlotTokens = 768;

    public LocalEngine(string serverExe) => _serverExe = serverExe;

    /// <summary>요청한 모델이 떠 있게 한다. 다른 모델이 떠 있으면 내리고 바꿔 띄운다.</summary>
    public async Task EnsureAsync(ModelSpec model, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_loadedKey == model.Key && _proc is { HasExited: false }) return;
            Stop();
            if (!File.Exists(_serverExe) || !File.Exists(model.Path))
                throw new TranslatorException("내장 번역 파일을 아직 받지 않았어요. 트레이 아이콘 메뉴의 '구성 요소 확인'에서 내려받아 주세요.");

            var port = FreePort();
            var psi = new ProcessStartInfo(_serverExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(_serverExe)!,
            };
            // 번역 서버는 Visual C++ 런타임이 필요하다. 깨끗한 PC에는 없을 수 있어서 앱 폴더에 함께 넣어 두었다.
            // PATH 맨 뒤에 붙이므로 시스템에 런타임이 설치돼 있으면 그쪽을 먼저 쓴다.
            psi.Environment["PATH"] = (Environment.GetEnvironmentVariable("PATH") ?? "") + ";" + AppContext.BaseDirectory;
            // 8GB GPU에 12B 모델을 통째로 올리기 위한 설정 (RTX 4060에서 측정, 말풍선 8개 4.5초 → 2.8초):
            // - 단어 사전(token_embd, 약 0.8GB)은 일반 메모리에 둔다. 단어 찾기만 하는 표라 CPU에 있어도 느려지지 않는다.
            // - 한 번에 처리하는 토큰 묶음(-b/-ub)을 줄여 계산용 임시 메모리를 줄인다. 화면 글은 짧아서 손해가 없다.
            // - 대화 기억(KV)을 8비트로 저장해 절반으로 줄인다.
            // 이렇게 해야 GPU 메모리가 넘쳐 일반 메모리로 밀려나며 크게 느려지는 것을 막는다.
            var args = new List<string>
            {
                "-m", model.Path, "--host", "127.0.0.1", "--port", port.ToString(),
                "-c", (SlotTokens * model.Parallel).ToString(),
                "-np", model.Parallel.ToString(),
                "-ctk", "q8_0", "-ctv", "q8_0", "-fa", "on", "--jinja", "--no-webui",
            };
            // -lv 4: 모델을 GPU에 올렸는지("CUDA0 model buffer size")와 실패 이유를 기록에서 확인하려고
            if (model.Gpu && Environment.GetEnvironmentVariable("SCREENLENS_GPU_ARGS") is { Length: > 0 } devArgs)
                args.AddRange(devArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries)); // 개발용 실험
            else if (model.Gpu && model.Big)
                args.AddRange(["-ngl", "99", "-b", "64", "-ub", "64", "-ot", @"token_embd\.weight=CPU", "-lv", "4"]);
            else if (model.Gpu)
                // 작은 모델(1.8B)은 GPU 메모리가 넉넉해서 전부 GPU에 둔다. 이 모델은 단어 사전을 출력 계산에도 같이 써서
                // (tie_word_embeddings) 사전을 CPU에 두면 글자 하나 낼 때마다 CPU가 계산해 25% 느려진다 (RTX 4060 측정).
                args.AddRange(["-ngl", "99", "-b", "512", "-ub", "512", "-lv", "4"]);
            else
                // CPU 전용: GPU를 전혀 쓰지 않는다. 계산 스레드는 논리 코어 수에 맞추되 화면·앱이 버벅이지 않게 조금 남긴다.
                args.AddRange(["-dev", "none", "-ngl", "0", "-b", "256", "-ub", "256",
                               "-t", Math.Max(2, Environment.ProcessorCount - 2).ToString()]);
            foreach (var a in args) psi.ArgumentList.Add(a);

            var p = Process.Start(psi) ?? throw new TranslatorException("llama-server를 실행하지 못했어요.");
            AssignProcessToJobObject(_job, p.Handle);
            var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
            void Keep(string? line)
            {
                if (line == null) return;
                log.Enqueue(line);
                while (log.Count > 400) log.TryDequeue(out _);
            }
            p.OutputDataReceived += (_, a) => Keep(a.Data);
            p.ErrorDataReceived += (_, a) => Keep(a.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _proc = p;
            BaseUri = new Uri($"http://127.0.0.1:{port}");

            // 모델을 GPU에 올리는 동안 기다린다 (보통 몇 초).
            var until = DateTime.UtcNow.AddMinutes(2);
            while (DateTime.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                if (p.HasExited)
                {
                    await Task.Delay(200, CancellationToken.None); // 마지막 기록이 들어올 시간
                    Stop();
                    { var lines = log.ToArray(); throw new DeviceStartException(Explain(model, lines), model.Gpu && Unusable(lines)); }
                }
                try
                {
                    using var r = await Http.GetAsync(new Uri(BaseUri, "/health"), ct);
                    if (r.StatusCode == HttpStatusCode.OK)
                    {
                        // GPU로 띄웠는데 GPU를 못 찾으면 서버는 조용히 CPU로 돈다 (아주 느림). 실패로 본다.
                        if (model.Gpu && !OnGpu(log.ToArray()))
                        {
                            var lines = log.ToArray();
                            Stop();
                            throw new DeviceStartException(Explain(model, lines, gpuMissing: true), gpuUnusable: true);
                        }
                        if (model.Gpu && Partial(log.ToArray()))
                        {
                            Stop();
                            throw new DeviceStartException(
                                "GPU 메모리가 부족해서 번역 모델이 GPU에 다 올라가지 못했어요. 이대로 쓰면 몇 배 느려져요.\n"
                                + "게임·영상 편집처럼 GPU를 쓰는 프로그램이 켜져 있으면 닫았을 때 나아질 수 있어요.");
                        }
                        _loadedKey = model.Key;
                        return;
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(250, ct);
            }
            Stop();
            throw new TranslatorException("번역 모델을 불러오는 데 너무 오래 걸려요.");
        }
        finally
        {
            _lock.Release();
        }
    }

/// <summary>
    /// 서버 기록에 모델을 실제로 GPU 메모리에 올렸다는 줄이 있는지 ("CUDA0 model buffer size = …").
    /// "offloaded 33/33 layers to GPU"는 GPU가 없어도 찍혀서 믿을 수 없다.
    /// </summary>
    private static bool OnGpu(string[] log) =>
        log.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"CUDA\d+ model buffer size"));

    /// <summary>
    /// GPU 메모리가 모자라면 서버가 알아서 모델 일부만 GPU에 올리고 나머지는 CPU로 돌린다 (몇 배 느려짐).
    /// "offloaded 30/49 layers to GPU"처럼 전부가 아니면 메모리 부족으로 본다.
    /// </summary>
    private static bool Partial(string[] log)
    {
        foreach (var l in log)
        {
            var m = System.Text.RegularExpressions.Regex.Match(l, @"offloaded (\d+)/(\d+) layers to GPU");
            if (m.Success && int.Parse(m.Groups[1].Value) < int.Parse(m.Groups[2].Value)) return true;
            // Windows의 NVIDIA 드라이버는 GPU 메모리가 모자라면 넘치는 만큼을 일반 메모리로 몰래 옮겨서 (sysmem fallback)
            // 실패 없이 몇 배 느려진다. 서버가 미리 계산한 "필요한 양 vs 남은 양"으로 알아챈다.
            m = System.Text.RegularExpressions.Regex.Match(l, @"projected to use (\d+) MiB of device memory vs\. (\d+) MiB of free");
            if (m.Success && int.Parse(m.Groups[1].Value) > int.Parse(m.Groups[2].Value)) return true;
        }
        return false;
    }

    /// <summary>서버 기록을 보고 실패 이유를 사람이 읽을 말로 바꾼다.</summary>
    private static string Explain(ModelSpec model, string[] log, bool gpuMissing = false)
    {
        var all = string.Join("\n", log);
        bool Has(params string[] keys) => keys.Any(k => all.Contains(k, StringComparison.OrdinalIgnoreCase));

        if (!model.Gpu)
            return Has("failed to allocate", "out of memory", "bad_alloc")
                ? "컴퓨터 메모리(RAM)가 부족해서 번역 모델을 불러오지 못했어요. 다른 프로그램을 닫으면 나아질 수 있어요."
                : "번역 모델을 불러오지 못했어요.\n\n서버 기록 끝부분:\n" + Tail(log);
        if (Has("insufficient", "driver version"))
            return "NVIDIA 그래픽 드라이버가 오래돼서 GPU를 쓸 수 없어요.\n최신 드라이버를 설치하면 GPU를 다시 쓸 수 있어요 (nvidia.com → 드라이버 다운로드).";
        if (Has("no kernel image", "unsupported gpu", "compute capability"))
            return "이 그래픽 카드는 번역 엔진이 지원하지 않는 오래된 모델이에요 (GTX 10 시리즈 이전 등).";
        if (Has("out of memory", "cudaMalloc failed", "failed to allocate", "unable to allocate"))
            return "GPU 메모리가 부족해서 번역 모델을 올리지 못했어요.\n게임·영상 편집처럼 GPU를 쓰는 프로그램이 켜져 있으면 닫았을 때 나아질 수 있어요.";
        if (gpuMissing || Has("no CUDA-capable", "ggml_cuda_init: failed", "cuda backend"))
            return "사용할 수 있는 NVIDIA GPU를 찾지 못했어요.\nNVIDIA 그래픽 카드가 없거나 드라이버가 설치되지 않은 경우예요.";
        return "GPU로 번역 모델을 불러오지 못했어요.\n\n서버 기록 끝부분:\n" + Tail(log);
    }

    private static bool Unusable(string[] log)
    {
        var all = string.Join("\n", log);
        return new[] { "insufficient", "driver version", "no kernel image", "unsupported gpu", "compute capability", "no CUDA-capable", "ggml_cuda_init: failed" }
            .Any(k => all.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    private static string Tail(string[] log) =>
        string.Join("\n", log.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(6));

    private void Stop()
    {
        _loadedKey = null;
        if (_proc is { } p)
        {
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); } } catch { }
            p.Dispose();
        }
        _proc = null;
    }

    public void Dispose()
    {
        Stop();
        Http.Dispose();
        if (_job != IntPtr.Zero) CloseHandle(_job);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ── 작업 개체: 앱 프로세스가 끝나면 자식 서버도 함께 끝나게 한다 ──

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        var len = Marshal.SizeOf(info);
        var ptr = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, ptr, (uint)len);
        }
        finally { Marshal.FreeHGlobal(ptr); }
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attrs, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint len);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);
}
