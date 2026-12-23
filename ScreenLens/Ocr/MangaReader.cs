using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using ScreenLens.Capture;

namespace ScreenLens.Ocr;

/// <summary>만화에서 찾은 글자 영역 하나. Box는 원본 이미지 픽셀 좌표, Bubble은 그 글자를 감싼 말풍선(있으면).</summary>
public sealed record MangaText(string Text, Rect Box, Rect? Bubble, bool FreeText, float Score);

/// <summary>
/// 다 읽은 대사를 바로 알려 미리 번역하게 한다. 한 말풍선 속 세로 열 여러 개는 나중에 한 대사로 합치므로
/// (SourceBlock.MergeSharedBubbles), 합쳐질 수 있는 열들을 모두 읽은 뒤 같은 방식으로 합친 글을 알린다.
/// 열마다 따로 알리면 그 번역은 버려지는 일이라 글자 읽기(GPU)만 늦추고, 합친 대사는 다 읽은 뒤에야 번역을 시작해
/// 새 페이지가 0.3초쯤 늦어졌다 (2026-12-14 측정: 합치기 전 1.28초 → 합친 뒤 1.62초).
/// </summary>
internal sealed class EarlyText(Action<string> send, Func<Rect, Rect, bool>? sameInterior)
{
    private (Rect Box, Rect? Bubble, bool Free)[] _r = [];
    private int[] _parent = [];
    private string?[] _text = [];
    private bool[] _done = [];
    private readonly object _gate = new();

    public void Start(IReadOnlyList<(Rect Box, Rect? Bubble, bool Free)> regions)
    {
        lock (_gate)
        {
            var n = regions.Count;
            _r = regions.ToArray(); _parent = Enumerable.Range(0, n).ToArray(); _text = new string?[n]; _done = new bool[n];
            if (!SourceBlock.MergeEnabled) return;
            for (var i = 0; i < n; i++)
                for (var j = i + 1; j < n; j++)
                    if (MayMerge(_r[i], _r[j])) _parent[Find(i)] = Find(j);
        }
    }

    /// <summary>
    /// MergeSharedBubbles가 합칠 수도 있는 쌍. 글 길이(글자 크기)를 몰라도 되게 넉넉히 본다: 둘 다 말풍선 안 세로쓰기,
    /// 말풍선 상자가 맞닿거나 겹침, 옆 간격이 글자 두 개(글자 크기는 최대 64) 이하.
    /// 여기서 묶인 것끼리 MergeSharedBubbles를 돌리므로, 넉넉히 묶어도 결과는 나중에 전체로 돌린 것과 같다.
    /// </summary>
    private static bool MayMerge((Rect Box, Rect? Bubble, bool Free) a, (Rect Box, Rect? Bubble, bool Free) c) =>
        a.Box.Height > a.Box.Width * 1.2 && c.Box.Height > c.Box.Width * 1.2
        && a.Bubble is { } ba && c.Bubble is { } bc && ba.IntersectsWith(bc)
        && Math.Max(a.Box.Left, c.Box.Left) - Math.Min(a.Box.Right, c.Box.Right) < 128;

    private int Find(int i) => _parent[i] == i ? i : _parent[i] = Find(_parent[i]);

    /// <summary>상자 i를 다 읽음. 같이 묶인 상자를 모두 읽었으면 합친 대사들을 알린다.</summary>
    public void Done(int i, string text)
    {
        List<int> members;
        lock (_gate)
        {
            if (i < 0 || i >= _done.Length || _done[i]) return;
            _done[i] = true; _text[i] = text;
            var g = Find(i);
            members = Enumerable.Range(0, _done.Length).Where(j => Find(j) == g).ToList();
            if (members.Any(j => !_done[j])) return;
        }
        // 나중에 만들 덩어리와 같은 순서·같은 방식으로 (위에서부터, 같은 높이면 오른쪽부터)
        var blocks = members.Where(j => MangaReader.Readable(_text[j]!))
            .Select(j => SourceBlock.FromManga(new MangaText(_text[j]!, _r[j].Box, _r[j].Bubble, _r[j].Free, 0)))
            .OrderBy(b => b.Box.Top).ThenByDescending(b => b.Box.Right).ToList();
        if (blocks.Count > 1 && SourceBlock.MergeEnabled) SourceBlock.MergeSharedBubbles(blocks, sameInterior);
        foreach (var b in blocks) send(b.Text);
    }
}

/// <summary>
/// 만화 전용 글자 읽기. Windows OCR은 세로쓰기·말줄임표·작은 글씨를 자주 잘못 읽고 짧은 말풍선을 놓쳐서 따로 둔다.
/// 1) 말풍선·글자 영역 검출: ogkalu/comic-text-and-bubble-detector (RT-DETR, 종류: 말풍선 / 말풍선 속 글자 / 말풍선 밖 글자)
/// 2) 영역마다 통째로 읽기: manga-ocr (l0wgear/manga-ocr-2025-onnx, 세로·가로쓰기, 후리가나에 강함)
/// GPU(DirectML)로 돌리고, 안 되면 CPU로 돌린다. 측정(RTX 4060): 검출 약 50ms, 말풍선 14개 읽기 약 0.3~0.5초.
/// </summary>
public sealed partial class MangaReader : IDisposable
{
    private const int DetSize = 640, OcrSize = 224, StartId = 2, EndId = 3, MaxSteps = 100;
    private const float TextBubbleMin = 0.5f, FreeTextMin = 0.6f, BubbleMin = 0.4f;

    private readonly InferenceSession _det, _enc, _dec;
    private readonly string[] _vocab;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public bool OnGpu { get; }

    /// <summary>개발용: 마지막 읽기의 단계별 시간.</summary>
    public string LastProfile { get; private set; } = "";
    private readonly System.Diagnostics.Stopwatch _prof = new();
    private readonly StringBuilder _profText = new();
    private void Mark(string stage) { _profText.Append($"{stage} {_prof.ElapsedMilliseconds}ms · "); _prof.Restart(); }

    /// <summary>글자 읽기 모델 폴더. 모델을 바꾸면 이름도 바꾼다: 예전 설치본은 옛 파일의 SHA-256을 확인하고, 이미 있는 파일은 다시 받지 않는다.</summary>
    private const string OcrFolder = "ocr2";

    public static bool FilesExist(string dir) =>
        File.Exists(Path.Combine(dir, "detector", "detector.onnx")) && File.Exists(Path.Combine(dir, OcrFolder, "encoder_model.onnx"))
        // 배포판에는 decoder_argmax.onnx만 넣는다 (decoder_model.onnx는 개발용 비교에만 쓴다)
        && (File.Exists(Path.Combine(dir, OcrFolder, "decoder_argmax.onnx")) || File.Exists(Path.Combine(dir, OcrFolder, "decoder_model.onnx")))
        && File.Exists(Path.Combine(dir, OcrFolder, "vocab.txt"));

    /// <param name="cpu">번역 장치를 CPU로 고른 경우: GPU가 있어도 글자 인식도 CPU로 (GPU를 전혀 쓰지 않게)</param>
    public MangaReader(string dir, bool cpu = false)
    {
        var (opts, gpu) = Options(cpu);
        OnGpu = gpu;
        _det = new InferenceSession(Path.Combine(dir, "detector", "detector.onnx"), opts);
        // 개발용: SCREENLENS_INT8=1 이면 CPU에서 8비트로 줄인 모델(*_int8.onnx, mt_eval/scripts/quantize_manga_cpu.py)을 쓴다.
        // 기본은 끔: 2026-12-15 CPU 측정에서 인식이 9%만 빨라지고(1.64→1.49초) 읽은 글 209줄 중 54줄이 달라졌다.
        var int8 = !gpu && Environment.GetEnvironmentVariable("SCREENLENS_INT8") == "1";
        string Pick(string name) => int8 && File.Exists(Path.Combine(dir, OcrFolder, name + "_int8.onnx"))
            ? Path.Combine(dir, OcrFolder, name + "_int8.onnx") : Path.Combine(dir, OcrFolder, name + ".onnx");
        _enc = new InferenceSession(Pick("encoder_model"), opts);
        // decoder_argmax.onnx: 원래 디코더에 '가장 점수 높은 글자 번호' 출력(next_ids)을 덧붙인 것 (mt_eval/scripts/add_argmax.py).
        // 매 단계 글자 점수 전체(말풍선 수 × 길이 × 6144)를 GPU에서 가져오지 않아도 돼서 빠르다. 없으면 원래 디코더.
        var argmax = Path.Combine(dir, OcrFolder, "decoder_argmax.onnx");
        _argmaxOut = File.Exists(argmax) && Environment.GetEnvironmentVariable("SCREENLENS_NOARGMAX") != "1"; // 개발용 비교 스위치
        if (!_argmaxOut && !File.Exists(Path.Combine(dir, OcrFolder, "decoder_model.onnx"))) _argmaxOut = File.Exists(argmax);
        var decPath = _argmaxOut ? Pick("decoder_argmax") : Path.Combine(dir, OcrFolder, "decoder_model.onnx");
        // (끝부분 몇 단계만 CPU로 돌리는 것도 재 봤지만 페이지마다 들쭉날쭉하고 평균 이득이 없었다)
        _dec = new InferenceSession(decPath, opts);
        _vocab = File.ReadAllLines(Path.Combine(dir, OcrFolder, "vocab.txt"), Encoding.UTF8);
    }

    private readonly bool _argmaxOut;
    private static readonly string[] NextIdsOutput = ["next_ids"];

    /// <summary>개발용: SCREENLENS_MANGA_CPU=1 이면 GPU가 있어도 CPU로 (속도 비교용)</summary>
    private static bool ForceCpu => Environment.GetEnvironmentVariable("SCREENLENS_MANGA_CPU") == "1";

    private static (SessionOptions, bool) Options(bool cpu)
    {
        var o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        if (cpu || ForceCpu) return (o, false);
        try
        {
            // DirectML은 메모리 패턴 최적화·병렬 실행을 지원하지 않는다
            o.EnableMemoryPattern = false;
            o.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            o.AppendExecutionProvider_DML(0);
            return (o, true);
        }
        catch
        {
            o.Dispose();
            return (new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL }, false);
        }
    }

    /// <summary>말풍선 속 글자가 이만큼 이상 보이면 만화 화면으로 본다.</summary>
    public const int MangaThreshold = 2;

    /// <param name="onText">다 읽은 대사를 바로 알려 준다 (미리 번역용). 한 말풍선의 세로 열 여러 개는 합친 대사로 알린다.</param>
    /// <param name="sameInterior">두 글자 상자가 같은 말풍선 안인지 (SourceBlock.SplitSharedBubbles에 주는 것과 같은 것)</param>
    public async Task<List<MangaText>> ReadAsync(PixelBuffer image, CancellationToken ct, Action<string>? onText = null,
        Func<Rect, Rect, bool>? sameInterior = null)
    {
        await _lock.WaitAsync(ct);
        try { return await Task.Run(() => Read(image, Detect(image), ct, onText == null ? null : new EarlyText(onText, sameInterior)), ct); }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// 자동 모드용: 검출을 한 번만 하고, 말풍선 글자가 threshold개 이상일 때만 글자를 읽는다. 만화가 아니면 null.
    /// </summary>
    public async Task<List<MangaText>?> ReadIfMangaAsync(PixelBuffer image, int threshold, CancellationToken ct, Action<string>? onText = null,
        Func<Rect, Rect, bool>? sameInterior = null)
    {
        await _lock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                var det = Detect(image);
                return LooksLikeManga(det.Texts, det.Free, threshold)
                    ? Read(image, det, ct, onText == null ? null : new EarlyText(onText, sameInterior)) : null;
            }, ct);
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// 말풍선 안 글자가 threshold개 이상이거나, 말풍선 밖이라도 세로쓰기 글자 덩어리를 합쳐 그만큼 있으면 만화(또는 세로쓰기 책)로 본다.
    /// 말풍선 없이 독백만 있는 장면(2026-12-14 사용자 페이지: 어두운 밤 장면)이 윈도우 OCR로 넘어가면
    /// 세로쓰기를 가로줄로 읽어 엉뚱한 글이 되므로, 세로 글자는 만화 인식으로 읽는다.
    /// 웹 페이지의 세로로 쌓인 메뉴도 길쭉한 덩어리로 잡히므로, 이때는 세로 덩어리가 가로 덩어리보다 많아야 한다.
    /// </summary>
    internal static bool LooksLikeManga(List<(Rect Box, float Score)> texts, List<(Rect Box, float Score)> free, int threshold)
    {
        if (texts.Count >= threshold) return true;
        var vertical = free.Count(f => f.Box.Height > f.Box.Width * 1.2);
        var horizontal = free.Count(f => f.Box.Width > f.Box.Height * 1.2);
        return texts.Count + vertical >= threshold && vertical > horizontal;
    }

    /// <summary>검출만 한다 (자동 모드에서 만화 화면인지 판단용).</summary>
    public async Task<(List<(Rect Box, float Score)> Texts, List<(Rect Box, float Score)> Free, List<Rect> Bubbles)> DetectAsync(PixelBuffer image, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { return await Task.Run(() => Detect(image), ct); }
        finally { _lock.Release(); }
    }

    private List<MangaText> Read(PixelBuffer image, (List<(Rect Box, float Score)> Texts, List<(Rect Box, float Score)> Free, List<Rect> Bubbles) det,
        CancellationToken ct, EarlyText? early)
    {
        var (texts, free, bubbles) = det;
        ct.ThrowIfCancellationRequested();
        var regions = texts.Select(t => (t.Box, t.Score, Free: false)).Concat(free.Select(t => (t.Box, t.Score, Free: true))).ToList();
        if (regions.Count == 0) return [];
        // 글자 상자를 품은 가장 작은 말풍선
        var regionBubble = regions.Select(r => bubbles.Where(b => Contains(b, r.Box)).OrderBy(b => b.Width * b.Height).Cast<Rect?>().FirstOrDefault()).ToArray();

        // 가로로 아주 긴 줄은 글자 사이 빈 곳에서 몇 조각으로 나눠 읽고 이어 붙인다
        var crops = new List<Rect>(); var owner = new List<int>(); var whole = new List<bool>();
        for (var r = 0; r < regions.Count; r++)
        {
            var pieces = SplitWide(image, regions[r].Box);
            foreach (var p in pieces) { crops.Add(p); owner.Add(r); whole.Add(pieces.Count == 1); }
        }
        early?.Start(regions.Select((r, i) => (r.Box, regionBubble[i], r.Free)).ToList());
        // 긴 줄의 조각은 그 줄의 조각을 다 읽은 뒤 이어 붙여서 알린다 (아래에서 이어 붙이는 것과 같은 순서)
        var left = new int[regions.Count]; foreach (var o in owner) left[o]++;
        var got = new string[crops.Count];
        void Piece(int k, string s)
        {
            got[k] = s;
            if (--left[owner[k]] > 0) return;
            early!.Done(owner[k], string.Concat(Enumerable.Range(0, crops.Count).Where(c => owner[c] == owner[k]).Select(c => got[c])));
        }
        var pieceTexts = Recognize(image, crops, ct, early == null ? null : Piece, whole);
        var strings = new string[regions.Count];
        for (var c = 0; c < crops.Count; c++) strings[owner[c]] += pieceTexts[c];
        var result = new List<MangaText>();
        for (var i = 0; i < regions.Count; i++)
        {
            var text = strings[i] ?? "";
            if (!Readable(text)) continue;
            result.Add(new MangaText(text, regions[i].Box, regionBubble[i], regions[i].Free, regions[i].Score));
        }
        // 검출기가 같은 글을 상자 두 개로 잡는 경우가 있다 (말풍선 전체 상자 + 글자 상자, 말풍선 글자 + 바깥 글자).
        // 한 상자가 다른 상자에 거의 들어 있고 글이 같으면 작은(글자에 꼭 맞는) 상자만, 한쪽 글이 다른 쪽 글에 다 들어 있으면 긴 글만 남긴다.
        // 안 그러면 같은 번역이 한 말풍선에 두 번 찍힌다 (2026-12-14 사용자 페이지).
        var drop = new bool[result.Count];
        for (var i = 0; i < result.Count; i++)
            for (var j = 0; j < result.Count && !drop[i]; j++)
            {
                if (i == j || drop[j]) continue;
                MangaText a = result[i], b = result[j];
                double aArea = a.Box.Width * a.Box.Height, bArea = b.Box.Width * b.Box.Height;
                if (!(aArea >= bArea ? Contains(a.Box, b.Box) : Contains(b.Box, a.Box))) continue;
                if (a.Text == b.Text ? aArea > bArea || (aArea == bArea && i > j) : b.Text.Length > a.Text.Length && b.Text.Contains(a.Text))
                    drop[i] = true;
            }
        return result.Where((_, i) => !drop[i]).ToList();
    }

    private static bool Contains(Rect outer, Rect inner)
    {
        var i = Rect.Intersect(outer, inner);
        return !i.IsEmpty && i.Width * i.Height >= 0.7 * inner.Width * inner.Height;
    }

    // ── 1) 검출 ──

    private (List<(Rect Box, float Score)> Texts, List<(Rect Box, float Score)> Free, List<Rect> Bubbles) Detect(PixelBuffer image)
    {
        _profText.Clear(); _prof.Restart();
        const int plane = DetSize * DetSize;
        var buf = new float[3 * plane];
        // 줄 단위로 나눠 여러 코어에서 줄인다
        Parallel.For(0, 8, part =>
        {
            int y0 = part * DetSize / 8, y1 = (part + 1) * DetSize / 8;
            ResizeRows(image, DetSize, DetSize, y0, y1, (x, y, r, g, b) =>
            {
                var i = y * DetSize + x;
                buf[i] = r / 255f; buf[i + plane] = g / 255f; buf[i + 2 * plane] = b / 255f;
            });
        });
        var input = new DenseTensor<float>(buf, [1, 3, DetSize, DetSize]);
        Mark("검출준비");
        var sizes = new DenseTensor<long>(new long[] { image.W, image.H }, [1, 2]);
        using var outs = _det.Run([
            NamedOnnxValue.CreateFromTensor("images", input),
            NamedOnnxValue.CreateFromTensor("orig_target_sizes", sizes),
        ]);
        Mark("검출");
        var labels = outs.First(o => o.Name == "labels").AsTensor<long>();
        var boxes = outs.First(o => o.Name == "boxes").AsTensor<float>();
        var scores = outs.First(o => o.Name == "scores").AsTensor<float>();

        var texts = new List<(Rect Box, float Score)>(); var free = new List<(Rect Box, float Score)>(); var bubbles = new List<Rect>();
        for (var i = 0; i < scores.Dimensions[1]; i++)
        {
            var s = scores[0, i];
            var x0 = Math.Clamp(boxes[0, i, 0], 0, image.W); var y0 = Math.Clamp(boxes[0, i, 1], 0, image.H);
            var x1 = Math.Clamp(boxes[0, i, 2], 0, image.W); var y1 = Math.Clamp(boxes[0, i, 3], 0, image.H);
            if (x1 - x0 < 4 || y1 - y0 < 4) continue;
            var r = new Rect(x0, y0, x1 - x0, y1 - y0);
            switch (labels[0, i])
            {
                case 0 when s >= BubbleMin: bubbles.Add(r); break;
                case 1 when s >= TextBubbleMin: texts.Add((r, s)); break;
                case 2 when s >= FreeTextMin: free.Add((r, s)); break;
            }
        }
        return (Dedupe(texts), Dedupe(free), bubbles);
    }

    /// <summary>거의 같은 자리를 두 번 찾은 것은 점수 높은 쪽만 남긴다.</summary>
    private static List<(Rect Box, float Score)> Dedupe(List<(Rect Box, float Score)> list)
    {
        var keep = new List<(Rect Box, float Score)>();
        foreach (var c in list.OrderByDescending(c => c.Score))
        {
            if (keep.Any(k => IoU(k.Box, c.Box) > 0.5)) continue;
            keep.Add(c);
        }
        return keep;
    }

    private static double IoU(Rect a, Rect b)
    {
        var i = Rect.Intersect(a, b);
        if (i.IsEmpty) return 0;
        var inter = i.Width * i.Height;
        return inter / (a.Width * a.Height + b.Width * b.Height - inter);
    }

    // ── 2) 읽기: 영역 전부를 한 번에(배치) 인코딩하고, 한 글자씩 동시에 생성한다 ──

    /// <summary>번역할 만한 글인지: 기호뿐인 것(…, !?)은 건너뛴다.</summary>
    internal static bool Readable(string text) => OcrService.CountCjk(text) > 0 || Regex.IsMatch(text, "[A-Za-z0-9]{2,}");

    /// <summary>
    /// onText(상자 번호, 글): 상자 하나를 다 읽을 때마다 바로 알려 준다 (짧은 말풍선은 긴 것보다 먼저 끝난다).
    /// 읽는 동안 GPU는 대부분 놀고 있어서, 먼저 끝난 말풍선의 번역을 바로 시작하면 전체 시간이 줄어든다.
    /// </summary>
    private List<string> Recognize(PixelBuffer image, List<Rect> boxes, CancellationToken ct, Action<int, string>? onText,
        IReadOnlyList<bool>? whole = null)
    {
        var n = boxes.Count;
        const int plane = OcrSize * OcrSize;
        var pxBuf = new float[n * 3 * plane];
        Parallel.For(0, n, k =>
        {
            var b = boxes[k];
            var off = k * 3 * plane;
            // manga-ocr 원본과 같이 흑백으로 바꾼 뒤 3채널로, (x/255 - 0.5) / 0.5
            void Set(int x, int y, float r, float g, float bl)
            {
                var gray = (0.299f * r + 0.587f * g + 0.114f * bl) / 255f * 2f - 1f;
                var i = off + y * OcrSize + x;
                pxBuf[i] = gray; pxBuf[i + plane] = gray; pxBuf[i + 2 * plane] = gray;
            }
            if (PadAspect > 0 && b.Width > b.Height * PadAspect) ResizePadded(image, b, OcrSize, PadAspect, Set);
            else Resize(image, (int)b.X, (int)b.Y, Math.Max(1, (int)b.Width), Math.Max(1, (int)b.Height), OcrSize, OcrSize, Set);
        });
        var px = new DenseTensor<float>(pxBuf, [n, 3, OcrSize, OcrSize]);

        Mark($"읽기준비({n}개)");
        float[] hiddenBuf; int hidLen, hidDim;
        using (var e = _enc.Run([NamedOnnxValue.CreateFromTensor("pixel_values", px)]))
        {
            var t = e.First().AsTensor<float>();
            hidLen = t.Dimensions[1]; hidDim = t.Dimensions[2];
            hiddenBuf = t.ToArray();
        }
        var per = hidLen * hidDim;
        Mark("인코더");
        long decRun = 0; var stepSw = new System.Diagnostics.Stopwatch();

        var ids = Enumerable.Range(0, n).Select(_ => new List<long> { StartId }).ToArray();
        var done = new bool[n];
        // 영역 크기로 들어갈 수 있는 글자 수를 어림해서, 간판·무늬를 읽다가 같은 말을 끝없이 반복하는 것을 막는다.
        var cap = boxes.Select(b =>
        {
            var s = Math.Max(14, Math.Min(b.Width, b.Height) / 4); // 글자 크기를 작게 잡아 넉넉하게
            return (int)Math.Clamp(b.Width * b.Height / (s * s) * 1.5 + 8, 12, MaxSteps);
        }).ToArray();

        // 아직 읽는 중인 말풍선만 디코더에 넣는다 (다 읽은 말풍선은 빼서 계산을 줄인다)
        int[] active = Enumerable.Range(0, n).ToArray();
        DenseTensor<float>? hidden = null;
        var steps = 0;
        for (var step = 0; step < MaxSteps && active.Length > 0; step++)
        {
            ct.ThrowIfCancellationRequested();
            var m = active.Length;
            if (hidden == null || hidden.Dimensions[0] != m)
            {
                var hb = new float[m * per];
                for (var j = 0; j < m; j++) Array.Copy(hiddenBuf, active[j] * per, hb, j * per, per);
                hidden = new DenseTensor<float>(hb, [m, hidLen, hidDim]);
            }
            var len = step + 1;
            var idBuf = new long[m * len];
            for (var j = 0; j < m; j++) { var src = ids[active[j]]; for (var t = 0; t < len; t++) idBuf[j * len + t] = src[t]; }
            stepSw.Restart();
            NamedOnnxValue[] inputs = [
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(idBuf, [m, len])),
                NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden),
            ];
            var nextIds = new long[m];
            if (_argmaxOut)
            {
                using var o = _dec.Run(inputs, NextIdsOutput);
                var t = o.First().AsTensor<long>();
                var span = t is DenseTensor<long> dt ? dt.Buffer.Span : t.ToArray();
                for (var j = 0; j < m; j++) nextIds[j] = span[j * len + len - 1];
            }
            else
            {
                using var o = _dec.Run(inputs);
                var logits = o.First().AsTensor<float>();
                var vocab = logits.Dimensions[2];
                var span = logits is DenseTensor<float> dt ? dt.Buffer.Span : logits.ToArray();
                for (var j = 0; j < m; j++)
                {
                    var row = span.Slice((j * len + len - 1) * vocab, vocab);
                    var best = float.NegativeInfinity;
                    for (var v = 0; v < row.Length; v++) if (row[v] > best) { best = row[v]; nextIds[j] = v; }
                }
            }
            decRun += stepSw.ElapsedMilliseconds;
            var finished = false;
            for (var j = 0; j < m; j++)
            {
                var next = nextIds[j];
                var k = active[j];
                ids[k].Add(next);
                if (next == EndId || ids[k].Count > cap[k])
                {
                    done[k] = true; finished = true;
                    onText?.Invoke(k, Decode(ids[k]));
                }
            }
            if (finished) active = active.Where(k => !done[k]).ToArray();
            steps = step + 1;
        }
        Mark($"디코더({steps}단계, 실행 {decRun}ms)");
        LastProfile = _profText.ToString();
        return ids.Select(Decode).ToList();
    }

    private string Decode(List<long> ids)
    {
        var sb = new StringBuilder();
        foreach (var id in ids.Skip(1))
        {
            if (id == EndId) break;
            if (id < 0 || id >= _vocab.Length) continue;
            var t = _vocab[id];
            if (t.StartsWith('[') || t.StartsWith("<unused")) continue;
            sb.Append(t.StartsWith("##") ? t[2..] : t);
        }
        // manga-ocr 후처리: 공백 제거, 점 여러 개는 말줄임표로
        var s = Regex.Replace(sb.ToString(), @"\s+", "");
        s = Regex.Replace(s, "[・.…]{2,}|…", "…");
        return s;
    }

    /// <summary>이미지 전체를 목표 크기로 줄이되 목표 줄 [y0, y1)만 만든다 (여러 코어로 나눠 돌리기용).</summary>
    private static void ResizeRows(PixelBuffer img, int tw, int th, int y0, int y1, Action<int, int, float, float, float> set) =>
        Resize(img, 0, 0, img.W, img.H, tw, th, set, y0, y1);

    /// <summary>
    /// 가로로 아주 긴 한 줄(제목·광고·작가 문구)은 정사각형(224x224)으로 그대로 누르면 글자가 납작해져서 엉뚱한 글로 읽는다
    /// (2026-12-14 사용자 페이지: 맨 아래 광고 줄 → 없는 주소). 이 비율보다 길면 위아래에 바탕색을 덧대 비율을 맞춘 뒤 줄인다.
    /// 개발용 SCREENLENS_OCRPAD로 바꿀 수 있다 (0 = 끔).
    /// </summary>
    private static readonly double PadAspect = EnvNumber("SCREENLENS_OCRPAD", 3.0);

    /// <summary>
    /// 한 조각의 최대 가로:세로. 이보다 긴 가로줄은 manga-ocr 입력(224칸)에 글자가 몇 칸씩밖에 안 들어가서 못 읽으므로
    /// 글자 사이 빈 곳에서 나눠 따로 읽는다. 개발용 SCREENLENS_OCRSPLIT으로 바꿀 수 있다 (0 = 나누지 않음).
    /// </summary>
    private static readonly double PieceAspect = EnvNumber("SCREENLENS_OCRSPLIT", 4.0);

    private static double EnvNumber(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

    /// <summary>가로로 긴 줄을 조각마다 가로:세로가 PieceAspect 이하가 되게, 나눌 자리 근처에서 먹이 가장 적은 세로줄(글자 사이)에서 나눈다.</summary>
    private static List<Rect> SplitWide(PixelBuffer img, Rect box)
    {
        if (PieceAspect <= 0 || box.Width <= box.Height * PieceAspect) return [box];
        int sx = Math.Clamp((int)box.X, 0, img.W - 1), sy = Math.Clamp((int)box.Y, 0, img.H - 1);
        int sw = Math.Clamp((int)box.Width, 1, img.W - sx), sh = Math.Clamp((int)box.Height, 1, img.H - sy);
        var src = img.Bgra; var stride = img.W * 4;
        var lum = new byte[sw * sh];
        var hist = new int[256];
        for (var y = 0; y < sh; y++)
            for (var x = 0; x < sw; x++)
            {
                var i = (sy + y) * stride + (sx + x) * 4;
                var l = (byte)(0.299f * src[i + 2] + 0.587f * src[i + 1] + 0.114f * src[i]);
                lum[y * sw + x] = l; hist[l]++;
            }
        var acc = 0; var bg = 255;
        for (var v = 0; v < 256; v++) { acc += hist[v]; if (acc * 2 > lum.Length) { bg = v; break; } }
        var ink = new int[sw]; var rowInk = new int[sh];
        for (var y = 0; y < sh; y++)
            for (var x = 0; x < sw; x++)
                if (Math.Abs(lum[y * sw + x] - bg) > 80) { ink[x]++; rowInk[y]++; }
        // 여러 줄짜리(공지문 등)는 세로로 자르면 줄 순서가 뒤섞이므로 나누지 않는다 (manga-ocr은 여러 줄 덩어리를 그대로 잘 읽는다).
        // 먹 있는 행 묶음(띠)을 세되, 가장 높은 띠의 절반도 안 되는 띠(후리가나)는 줄로 치지 않는다.
        var bands = new List<int>(); var run = 0;
        var noise = Math.Max(1, sw / 200);
        for (var y = 0; y <= sh; y++)
        {
            if (y < sh && rowInk[y] > noise) { run++; continue; }
            if (run > 0) bands.Add(run);
            run = 0;
        }
        if (bands.Count == 0 || bands.Count(b => b >= bands.Max() * 0.5) >= 2) return [box];
        var k = (int)Math.Ceiling(sw / (sh * PieceAspect));
        var cuts = new List<int> { 0 };
        var reach = Math.Max(2, (int)(sh * 0.6));
        for (var j = 1; j < k; j++)
        {
            var nominal = (int)((double)sw * j / k);
            int best = nominal, bestInk = int.MaxValue;
            for (var x = Math.Max(cuts[^1] + sh / 2, nominal - reach); x <= Math.Min(sw - 1 - sh / 2, nominal + reach); x++)
                if (ink[x] < bestInk || (ink[x] == bestInk && Math.Abs(x - nominal) < Math.Abs(best - nominal))) { bestInk = ink[x]; best = x; }
            if (best > cuts[^1]) cuts.Add(best);
        }
        cuts.Add(sw);
        var pieces = new List<Rect>();
        for (var j = 0; j + 1 < cuts.Count; j++) pieces.Add(new Rect(sx + cuts[j], sy, cuts[j + 1] - cuts[j], sh));
        return pieces;
    }

    private static void ResizePadded(PixelBuffer img, Rect box, int size, double aspect, Action<int, int, float, float, float> set)
    {
        int sx = Math.Clamp((int)box.X, 0, img.W - 1), sy = Math.Clamp((int)box.Y, 0, img.H - 1);
        int sw = Math.Clamp((int)box.Width, 1, img.W - sx), sh = Math.Clamp((int)box.Height, 1, img.H - sy);
        var src = img.Bgra; var stride = img.W * 4;
        // 덧댈 바탕색: 줄 안 픽셀 밝기의 중앙값에 해당하는 픽셀 (글자는 줄의 일부라서 중앙값은 바탕이 된다)
        var hist = new int[256]; var cnt = 0;
        for (var y = 0; y < sh; y += 2)
            for (var x = 0; x < sw; x += 2)
            {
                var i = (sy + y) * stride + (sx + x) * 4;
                hist[(int)(0.299f * src[i + 2] + 0.587f * src[i + 1] + 0.114f * src[i])]++; cnt++;
            }
        var acc = 0; var med = 255;
        for (var v = 0; v < 256; v++) { acc += hist[v]; if (acc * 2 > cnt) { med = v; break; } }
        var vh = sw / aspect; var pad = (vh - sh) / 2;
        for (var y = 0; y < size; y++)
        {
            var fy = (y + 0.5) * vh / size - 0.5 - pad;
            if (fy < -0.5 || fy > sh - 0.5)
            {
                for (var x = 0; x < size; x++) set(x, y, med, med, med);
                continue;
            }
            fy = Math.Clamp(fy, 0, sh - 1);
            var y0 = (int)fy; var y1 = Math.Min(y0 + 1, sh - 1); var wy = (float)(fy - y0);
            for (var x = 0; x < size; x++)
            {
                var fx = Math.Clamp((x + 0.5f) * sw / size - 0.5f, 0, sw - 1);
                var x0 = (int)fx; var x1 = Math.Min(x0 + 1, sw - 1); var wx = fx - x0;
                int i00 = (sy + y0) * stride + (sx + x0) * 4, i01 = (sy + y0) * stride + (sx + x1) * 4;
                int i10 = (sy + y1) * stride + (sx + x0) * 4, i11 = (sy + y1) * stride + (sx + x1) * 4;
                float Lerp(int c) => (src[i00 + c] * (1 - wx) + src[i01 + c] * wx) * (1 - wy) + (src[i10 + c] * (1 - wx) + src[i11 + c] * wx) * wy;
                set(x, y, Lerp(2), Lerp(1), Lerp(0));
            }
        }
    }

    /// <summary>영역을 목표 크기로 줄이거나 늘린다 (쌍선형 보간). 각 목표 픽셀의 RGB를 콜백으로 넘긴다.</summary>
    private static void Resize(PixelBuffer img, int sx, int sy, int sw, int sh, int tw, int th, Action<int, int, float, float, float> set,
        int rowFrom = 0, int rowTo = -1)
    {
        sx = Math.Clamp(sx, 0, img.W - 1); sy = Math.Clamp(sy, 0, img.H - 1);
        sw = Math.Clamp(sw, 1, img.W - sx); sh = Math.Clamp(sh, 1, img.H - sy);
        var src = img.Bgra; var stride = img.W * 4;
        for (var y = rowFrom; y < (rowTo < 0 ? th : rowTo); y++)
        {
            var fy = Math.Clamp((y + 0.5f) * sh / th - 0.5f, 0, sh - 1);
            var y0 = (int)fy; var y1 = Math.Min(y0 + 1, sh - 1); var wy = fy - y0;
            for (var x = 0; x < tw; x++)
            {
                var fx = Math.Clamp((x + 0.5f) * sw / tw - 0.5f, 0, sw - 1);
                var x0 = (int)fx; var x1 = Math.Min(x0 + 1, sw - 1); var wx = fx - x0;
                int i00 = (sy + y0) * stride + (sx + x0) * 4, i01 = (sy + y0) * stride + (sx + x1) * 4;
                int i10 = (sy + y1) * stride + (sx + x0) * 4, i11 = (sy + y1) * stride + (sx + x1) * 4;
                float Lerp(int c) => (src[i00 + c] * (1 - wx) + src[i01 + c] * wx) * (1 - wy) + (src[i10 + c] * (1 - wx) + src[i11 + c] * wx) * wy;
                set(x, y, Lerp(2), Lerp(1), Lerp(0));
            }
        }
    }

    /// <summary>
    /// 첫 페이지가 느리지 않게 빈 그림으로 한 번 돌려 둔다. GPU(DirectML)는 처음 계산할 때 준비 작업을 해서
    /// 앱을 켜고 첫 페이지만 검출이 30ms → 400ms쯤 걸렸다.
    /// </summary>
    public void Warmup()
    {
        _lock.Wait();
        try
        {
            var img = new PixelBuffer(320, 320, Enumerable.Repeat((byte)255, 320 * 320 * 4).ToArray());
            Detect(img);
            Recognize(img, [new Rect(10, 10, 80, 200), new Rect(120, 10, 60, 150)], CancellationToken.None, null);
        }
        finally { _lock.Release(); }
    }

    /// <summary>개발용: 디코더를 ORT 프로파일러로 돌려 노드별 시간과 실행 장치를 기록한다. 기록 파일 경로를 돌려준다.</summary>
    public static string ProfileDecoder(string dir, string prefix)
    {
        var o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
        o.AppendExecutionProvider_DML(0);
        o.ProfileOutputPathPrefix = prefix; // 켜기 전에 정해야 적용된다
        o.EnableProfiling = true;
        var file = File.Exists(Path.Combine(dir, OcrFolder, "decoder_argmax.onnx")) ? "decoder_argmax.onnx" : "decoder_model.onnx";
        using var dec = new InferenceSession(Path.Combine(dir, OcrFolder, file), o);
        var hidden = new DenseTensor<float>([14, 197, 192]);
        var ids = new DenseTensor<long>([14, 20]);
        for (var i = 0; i < ids.Length; i++) ids.Buffer.Span[i] = 2 + i % 100;
        NamedOnnxValue[] inputs = [NamedOnnxValue.CreateFromTensor("input_ids", ids), NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden)];
        string[] outs = file == "decoder_argmax.onnx" ? ["next_ids"] : ["logits"];
        for (var r = 0; r < 12; r++) using (dec.Run(inputs, outs)) { }
        return dec.EndProfiling();
    }

    /// <summary>개발용: 디코더 한 번 실행 시간을 (동시 개수 n, 길이 len)별로 잰다. GPU(DirectML)와 CPU 비교.</summary>
    public static string BenchDecoder(string dir)
    {
        var sb = new StringBuilder();
        // CPU에서 말풍선마다 따로(n=1), 여러 코어에 동시에: 14개 말풍선 × 25글자를 다 읽는 데 걸리는 시간
        foreach (var threads in new[] { 1, 2 })
            foreach (var boxes in new[] { 4, 8, 14 })
            {
                var o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = threads, InterOpNumThreads = 1 };
                using var dec = new InferenceSession(Path.Combine(dir, OcrFolder, "decoder_model.onnx"), o);
                void Seq(int steps)
                {
                    var hidden = new DenseTensor<float>([1, 197, 192]);
                    for (var len = 1; len <= steps; len++)
                    {
                        var ids = new DenseTensor<long>([1, len]);
                        for (var i = 0; i < len; i++) ids.Buffer.Span[i] = 2 + i;
                        using var r = dec.Run([NamedOnnxValue.CreateFromTensor("input_ids", ids), NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden)]);
                    }
                }
                Seq(3);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Parallel.For(0, boxes, new ParallelOptions { MaxDegreeOfParallelism = boxes }, _ => Seq(25));
                sb.AppendLine($"CPU 말풍선별 동시 {boxes}개 (각 스레드 {threads}): 25글자 읽기 {sw.ElapsedMilliseconds}ms");
            }
        foreach (var gpu in new[] { true, false })
        {
            SessionOptions o;
            if (gpu) { o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL }; o.AppendExecutionProvider_DML(0); }
            else o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            using var dec = new InferenceSession(Path.Combine(dir, OcrFolder, "decoder_model.onnx"), o);
            foreach (var n in new[] { 1, 4, 14 })
                foreach (var len in new[] { 1, 5, 10, 20, 30 })
                {
                    var hidden = new DenseTensor<float>([n, 197, 192]);
                    var ids = new DenseTensor<long>([n, len]);
                    for (var i = 0; i < n * len; i++) ids.Buffer.Span[i] = 2 + i % 100;
                    var inputs = new[] { NamedOnnxValue.CreateFromTensor("input_ids", ids), NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden) };
                    using (dec.Run(inputs)) { }
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (var r = 0; r < 10; r++) using (dec.Run(inputs)) { }
                    var plain = sw.Elapsed.TotalMilliseconds / 10;
                    var extra = "";
                    if (gpu)
                    {
                        // 결과를 GPU에 둔 채로 (CPU로 가져오지 않음) 실행하면 얼마나 걸리나
                        using var ro = new RunOptions();
                        using var bind = dec.CreateIoBinding();
                        using var idsV = OrtValue.CreateTensorValueFromMemory(ids.Buffer.ToArray(), [n, len]);
                        using var hidV = OrtValue.CreateTensorValueFromMemory(hidden.Buffer.ToArray(), [n, 197, 192]);
                        bind.BindInput("input_ids", idsV);
                        bind.BindInput("encoder_hidden_states", hidV);
                        using var dml = new OrtMemoryInfo("DML", OrtAllocatorType.DeviceAllocator, 0, OrtMemType.Default);
                        bind.BindOutputToDevice("logits", dml);
                        dec.RunWithBinding(ro, bind);
                        sw.Restart();
                        for (var r = 0; r < 10; r++) dec.RunWithBinding(ro, bind);
                        extra = $", 결과 GPU에 둠 {sw.Elapsed.TotalMilliseconds / 10:F1}ms";
                    }
                    sb.AppendLine($"{(gpu ? "GPU" : "CPU")} n={n,2} len={len,2}: {plain:F1}ms{extra}");
                }
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        _det.Dispose(); _enc.Dispose(); _dec.Dispose();
    }
}
