using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenLens.Capture;
using ScreenLens.Native;
using ScreenLens.Ocr;
using ScreenLens.Overlay;
using ScreenLens.Settings;
using ScreenLens.Translate;

namespace ScreenLens;

/// <summary>
/// 단축키 한 번의 흐름: 화면 캡처 → (영역 선택) → OCR → 블록 묶기 → 번역 → 덮어쓰기.
/// 덮어쓴 결과는 원래 창에 붙어서 유지된다. 창마다 여러 개를 둘 수 있고,
/// 지우기 단축키(기본 Ctrl+Alt+E)나 트레이 메뉴로 지운다. 원래 창이 닫히거나 크기가 바뀌면 저절로 사라진다.
/// </summary>
internal sealed class LensController(AppSettings settings, Func<bool> ensureKey, LocalEngine localEngine)
{
    private sealed record Session(TranslationOverlay Overlay, CancellationTokenSource Cts)
    {
        public SnapshotSaver.Record? Record { get; set; }
    }

    private OcrService _ocr = new();
    private readonly List<Session> _sessions = new();
    private bool _selecting;

    public void ReloadOcr()
    {
        _ocr = new OcrService();
        lock (_mangaLock) if (_manga == null) _mangaFailed = false; // 방금 내려받은 만화 모델을 다시 찾게
    }

    /// <summary>영역 번역 단축키: 영역을 골라 번역한다.</summary>
    public async void OnRegionHotkey()
    {
        DevLog($"영역 번역 단축키 (고르는 중={_selecting})");
        if (_selecting || !Ready()) return;

        var mon = Win32.MonitorUnderCursor();
        var shot = PixelBuffer.CaptureScreen(mon); // 기존 오버레이는 캡처에서 제외되므로 원문만 찍힌다
        _selecting = true;
        Win32.RECT? picked;
        try { picked = await RegionSelectWindow.PickAsync(shot, mon); }
        finally { _selecting = false; }
        if (picked is not { } r) return;

        var crop = shot.Crop(r.Left - mon.Left, r.Top - mon.Top, r.Width, r.Height);
        var target = Win32.TopLevelWindowAt(r.Left + r.Width / 2, r.Top + r.Height / 2);
        await RunAsync(r, crop, target);
    }

    // ── 고정 영역: 한 번 고르면 그 자리의 내용이 바뀔 때마다(페이지 넘김 등) 자동으로 다시 번역 ──

    private IntPtr _pinTarget;
    private Win32.RECT _pinOffset;            // 대상 창 왼쪽 위 기준 위치 (창을 옮겨도 따라간다)
    private Win32.RECT _pinScreen;            // 대상 창이 없을 때의 화면 좌표
    private System.Windows.Threading.DispatcherTimer? _pinTimer;
    private ContentSignature? _pinDone, _pinPrev;
    private bool _pinBusy, _pinSmallLogged;

    public bool IsPinned => _pinTimer != null;
    public event Action? PinChanged;

    /// <summary>영역 고정 단축키: 고정 중이면 해제, 아니면 영역을 골라 고정한다.</summary>
    public async void TogglePin()
    {
        if (IsPinned) { Unpin(); return; }
        if (_selecting || !Ready()) return;
        var mon = Win32.MonitorUnderCursor();
        var shot = PixelBuffer.CaptureScreen(mon);
        _selecting = true;
        Win32.RECT? picked;
        try { picked = await RegionSelectWindow.PickAsync(shot, mon); }
        finally { _selecting = false; }
        if (picked is not { } r) return;
        await PinAt(r, shot.Crop(r.Left - mon.Left, r.Top - mon.Top, r.Width, r.Height));
    }

    /// <summary>개발용: 영역 고르기 없이 화면 좌표로 바로 고정한다 (환경 변수 SCREENLENS_PINTEST=x,y,w,h).</summary>
    public async Task PinAtScreen(Win32.RECT r) => await PinAt(r, PixelBuffer.CaptureScreen(r));

    private async Task PinAt(Win32.RECT r, PixelBuffer crop)
    {
        _pinTarget = Win32.TopLevelWindowAt(r.Left + r.Width / 2, r.Top + r.Height / 2);
        _pinScreen = r;
        if (_pinTarget != IntPtr.Zero && Win32.GetWindowRect(_pinTarget, out var wr))
            _pinOffset = new Win32.RECT { Left = r.Left - wr.Left, Top = r.Top - wr.Top, Right = r.Right - wr.Left, Bottom = r.Bottom - wr.Top };
        _pinDone = _pinPrev = null;
        // 0.033초마다 확인: 페이지를 넘기고 화면이 멈추면 평균 0.07초 안에 다시 번역을 시작한다.
        // 찍기는 화면 스레드 밖에서 하고, 시간 대부분은 화면 갱신을 기다리는 것이라 CPU 부담은 작다.
        _pinTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(33) };
        _pinTimer.Tick += async (_, _) => await PinTick();
        _pinTimer.Start();
        PinChanged?.Invoke();

        _pinDone = ContentSignature.Of(crop);
        var unpinKey = Native.Hotkey.Parse(settings.KeyPin) is { } pk ? $"해제: {pk}" : "해제: 트레이 메뉴";
        await RunPinned(r, crop, $"영역 고정됨 · 바뀌면 자동으로 다시 번역해요 ({unpinKey})");
    }

    public void Unpin()
    {
        _pinTimer?.Stop();
        _pinTimer = null;
        PinChanged?.Invoke();
    }

    private Win32.RECT? PinRegion()
    {
        if (_pinTarget == IntPtr.Zero) return _pinScreen;
        if (!Win32.IsWindow(_pinTarget)) return null;
        if (Win32.IsIconic(_pinTarget) || !Win32.GetWindowRect(_pinTarget, out var wr)) return null;
        return new Win32.RECT { Left = wr.Left + _pinOffset.Left, Top = wr.Top + _pinOffset.Top, Right = wr.Left + _pinOffset.Right, Bottom = wr.Top + _pinOffset.Bottom };
    }

    /// <summary>
    /// 0.033초마다 고정 영역을 찍어 본다. 마지막으로 번역한 화면과 달라졌고, 직전 두 번의 화면이 같으면
    /// (스크롤·넘김 애니메이션이 끝나 화면이 멈췄으면) 다시 번역한다.
    /// </summary>
    private async Task PinTick()
    {
        if (_pinBusy || _selecting) return;
        _pinBusy = true;
        try { await PinTickCore(); }
        finally { _pinBusy = false; }
    }

    private async Task PinTickCore()
    {
        if (_pinTarget != IntPtr.Zero && !Win32.IsWindow(_pinTarget)) { Unpin(); return; }
        if (PinRegion() is not { } r || r.Width < 8 || r.Height < 8) return;
        if (await CaptureSig(r) is not { } shot) return;
        var still = _pinPrev != null && _pinPrev.ChangedFraction(shot.Sig) < 0.01;
        _pinPrev = shot.Sig;
        if (_pinDone != null && _pinDone.ChangedFraction(shot.Sig) is var diff && diff < 0.04) // 번역한 화면 그대로
        {
            // 조금은 바뀌었는데 기준(4%)에 못 미쳐 건너뛴 경우를 한 번만 기록 (번역이 안 시작되는 원인 찾기용)
            if (diff >= 0.005 && still && !_pinSmallLogged) { _pinSmallLogged = true; DevLog($"고정 영역: 화면이 {diff:P1}만 바뀌어 다시 번역하지 않음"); }
            return;
        }
        _pinSmallLogged = false;
        if (!still)
        {
            // 방금 바뀜: 다음 확인까지 기다리지 않고 바로 한 번 더 찍어서 멈췄는지 본다.
            // 화면 찍기가 화면 갱신 한 번(약 17ms)을 기다리므로 두 장은 약 33ms 간격 → 초당 30장 넘김 효과까지 '움직이는 중'으로 걸러진다.
            await Task.Delay(15);
            if (!IsPinned || await CaptureSig(r) is not { } again) return;
            _pinPrev = again.Sig;
            if (shot.Sig.ChangedFraction(again.Sig) >= 0.01) return;                // 아직 움직이는 중
            shot = again;
        }
        _pinDone = shot.Sig;
        DevLog("고정 영역: 화면이 바뀌고 멈춤 → 번역 시작");
        await RunPinned(r, shot.Img, null);
    }

    /// <summary>
    /// 영역을 찍고 내용 지문을 만든다. 700×900 영역 찍기에 17ms쯤 걸려서 화면 스레드가 아닌 곳에서 한다
    /// (화면 스레드에서 하면 그동안 번역 글자를 그리지 못한다).
    /// </summary>
    private static async Task<(PixelBuffer Img, ContentSignature Sig)?> CaptureSig(Win32.RECT r)
    {
        try { return await Task.Run(() => { var img = PixelBuffer.CaptureScreen(r); return (img, ContentSignature.Of(img)); }); }
        catch { return null; }
    }

    /// <summary>
    /// 기다리지 않고 시작한다: 번역 도중 페이지를 또 넘기면 새 번역이 같은 자리의 이전 번역을 취소하고 바꾼다.
    /// </summary>
    private Task RunPinned(Win32.RECT r, PixelBuffer img, string? hint)
    {
        _ = RunAsync(r, img, _pinTarget, hint);
        return Task.CompletedTask;
    }

    /// <summary>전체 화면 번역 단축키 (설정에서 켰을 때만 등록된다). 지금 앞에 있는 창에 붙인다.</summary>
    public async void OnFullScreenHotkey()
    {
        if (_selecting || !Ready()) return;
        var mon = Win32.MonitorUnderCursor();
        var target = Win32.GetForegroundWindow();
        await RunAsync(mon, PixelBuffer.CaptureScreen(mon), target);
    }

    private bool Ready()
    {
        if (!_ocr.HasAny)
        {
            MessageBox.Show("일본어·영어 OCR 언어팩이 없어서 글자를 읽을 수 없어요.\n트레이 아이콘 메뉴의 '구성 요소 확인'에서 설치해 주세요.",
                "ScreenLens", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        return settings.Provider == AppSettings.ProviderLocal || ensureKey();
    }

    private async Task RunAsync(Win32.RECT region, PixelBuffer image, IntPtr target, string? doneHint = null)
    {
        // 같은 창에서 새 영역과 겹치는 이전 번역은 새 번역으로 바꾼다.
        foreach (var old in _sessions.Where(s => s.Overlay.Target == target && Intersects(s.Overlay.Region, region)).ToList())
            Remove(old);

        var cts = new CancellationTokenSource();
        var overlay = new TranslationOverlay(region, target);
        var asked = target; // 고정 영역 비교·다시 시도에는 원래 창을 쓴다
        try { overlay.ShowOverlay(); }
        catch (System.ComponentModel.Win32Exception e) when (target != IntPtr.Zero)
        {
            // 관리자 권한으로 실행된 창 등은 Windows가 그 창에 딸린 창을 만들지 못하게 막는다(액세스 거부, 2026-12-15 앱이 꺼진 원인).
            // 그럴 땐 창에 붙이지 않고 '항상 위' 번역 창으로 띄운다.
            DevLog($"번역 창을 대상 창({Win32.ProcessNameOf(target)})에 붙이지 못함: {e.Message} → 항상 위로 표시");
            target = IntPtr.Zero;
            overlay = new TranslationOverlay(region, target);
            overlay.ShowOverlay();
        }
        var session = new Session(overlay, cts);
        _sessions.Add(session);
        overlay.Closed += (_, _) => { cts.Cancel(); _sessions.Remove(session); };
        overlay.WatchContent(image);
        overlay.SetStatus("읽는 중…");

        var sw = Stopwatch.StartNew();
        DevLog("읽기 시작");
        try
        {
            var translator = CreateTranslator();
            // 이미 본 페이지(화면이 한 픽셀도 다르지 않음)는 글자를 다시 읽지 않고 기억해 둔 결과를 쓴다 → 번역도 기억에서 바로
            var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(image.Bgra)) + $"{image.W}x{image.H}";
            List<OcrLine> lines; List<SourceBlock> blocks; string reader; List<OverlayBlock> shapes;
            if (_pages.TryGetValue(key, out var seen))
            {
                (lines, blocks, shapes) = seen;
                reader = "다시 본 페이지";
            }
            else
            {
                // 말풍선을 하나 읽을 때마다 바로 번역을 시작한다 (내장 번역만)
                Action<string>? early = translator is LocalTranslator lt ? t => lt.Prefetch(t, cts.Token) : null;
                (lines, blocks, reader) = await ReadTextAsync(image, cts.Token, early);
                DevLog($"글자 읽기 끝 {sw.ElapsedMilliseconds}ms ({_manga?.LastProfile})");
                // 글자 지우개 만들기는 말풍선마다 따로라서 여러 코어에서 동시에 (화면 스레드를 붙잡지 않게)
                var bl = blocks;
                shapes = await Task.Run(() => bl.AsParallel().AsOrdered().Select(b => MakeOverlayBlock(image, b)).ToList(), cts.Token);
                SeparateAreas(blocks, shapes);
                EvenSizes(blocks, shapes);
                DevLog($"지우개 끝 {sw.ElapsedMilliseconds}ms");
                if (blocks.Count > 0)
                {
                    if (_pages.Count >= 60) _pages.Remove(_pages.Keys.First());
                    _pages[key] = (lines, blocks, shapes);
                }
            }
            if (blocks.Count == 0)
            {
                DevLog($"글자 못 찾음 ({reader}, {sw.ElapsedMilliseconds}ms)");
                overlay.SetStatus("글자를 찾지 못했어요", error: true);
                await Task.Delay(doneHint == null && asked == _pinTarget && IsPinned ? 600 : 1500, cts.Token);
                Remove(session);
                return;
            }

            overlay.SetBlocks(shapes);
            var ocrMs = sw.ElapsedMilliseconds;

            var translations = new string?[blocks.Count];
            session.Record = new SnapshotSaver.Record(image, lines, blocks, translations, translator.DisplayName);
            overlay.SetStatus(translator is LocalTranslator && localEngine.LoadedKey == null
                ? "번역 모델 불러오는 중… (처음 한 번만 몇 초 걸려요)"
                : $"{translator.DisplayName} 번역 중…");
            long firstMs = -1;
            var texts = blocks.Select(b => b.Text).ToList();
            Action<int, string> onBlock = (i, text) =>
            {
                if (firstMs < 0) firstMs = sw.ElapsedMilliseconds;
                if (i >= 0 && i < translations.Length) translations[i] = text;
                overlay.Dispatcher.Invoke(() => { if (!cts.IsCancellationRequested) overlay.SetText(i, text); });
            };
            if (translator is LocalTranslator local)
                await local.TranslateAsync(texts, blocks.Select(b => b.Lang).ToList(), onBlock, cts.Token);
            else
                await translator.TranslateAsync(texts, onBlock, cts.Token);

            overlay.SetStatus(doneHint ?? $"{translator.DisplayName} · {reader} {ocrMs}ms · 첫 결과 {firstMs}ms · 전체 {sw.ElapsedMilliseconds}ms",
                autoHideMs: doneHint != null ? 4000 : 2500);
            DevLog($"번역 끝: {translator.DisplayName} · {reader} {ocrMs}ms · 첫 결과 {firstMs}ms · 전체 {sw.ElapsedMilliseconds}ms · 대사 {blocks.Count}개");
            if (Environment.GetEnvironmentVariable("SCREENLENS_LOG") is { Length: > 0 } devLog) // 개발용 기록
                System.IO.File.AppendAllText(devLog,
                    $"[{DateTime.Now:HH:mm:ss.fff}] {reader} {ocrMs}ms, 첫 결과 {firstMs}ms, 전체 {sw.ElapsedMilliseconds}ms, 덩어리 {blocks.Count}개\n"
                    + string.Concat(texts.Select((t, i) => $"  {t.Replace('\n', ' ')} → {translations[i]}\n")));
        }
        catch (OperationCanceledException) { DevLog($"취소됨 ({sw.ElapsedMilliseconds}ms, 새 번역이 같은 자리를 덮었거나 창이 닫힘)"); }
        catch (DeviceStartException d) when (!cts.IsCancellationRequested)
        {
            DevLog("번역 장치 실패: " + d.Reason.Replace('\n', ' '));
            // 지금 장치로 번역 모델을 띄우지 못함: 이유를 보여 주고 한 단계 내려서 다시 번역한다
            var tier = _lastPlan?.Tier;
            var lower = tier == null ? null : DevicePlan.Lower(tier, d.GpuUnusable);
            if (lower == null || _fallbackShowing) { overlay.SetStatus(d.Reason, error: true); return; }
            overlay.SetStatus("번역 장치를 확인해 주세요", error: true);
            _fallbackShowing = true;
            try { DeviceFallbackWindow.ShowFor(d.Reason, DevicePlan.Describe(tier!), DevicePlan.Describe(lower)); }
            finally { _fallbackShowing = false; }
            settings.Device = lower;
            settings.Save();
            Remove(session);
            await RunAsync(region, image, asked, doneHint);
        }
        catch (Exception e)
        {
            DevLog($"오류 ({sw.ElapsedMilliseconds}ms): {e.GetType().Name}: {e.Message.Replace('\n', ' ')}");
            if (!cts.IsCancellationRequested) overlay.SetStatus(e.Message, error: true);
            // 고정 영역이면 같은 화면을 다시 번역할 수 있게 (안 그러면 페이지를 바꿀 때까지 번역이 안 나온다)
            if (asked == _pinTarget) _pinDone = null;
        }
    }

    private DevicePlan? _lastPlan;
    private bool _fallbackShowing;

    /// <summary>
    /// 동작 기록: %LOCALAPPDATA%\ScreenLens\log.txt (환경 변수 SCREENLENS_LOG로 다른 파일). 1MB가 넘으면 새로 쓴다.
    /// 번역이 가끔 시작되지 않는다는 문제(2026-12-14)를 찾으려고 늘 켠다.
    /// </summary>
    internal static void DevLog(string line)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("SCREENLENS_LOG") is { Length: > 0 } p ? p
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenLens", "log.txt");
            lock (LogGate)
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 1_000_000) System.IO.File.Delete(path);
                System.IO.File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {line}\n");
            }
        }
        catch { /* 기록 실패는 무시 */ }
    }

    private static readonly object LogGate = new();

    /// <summary>최근에 읽은 페이지 (화면 내용의 지문 → 읽은 결과). 앞뒤로 넘겨 다시 볼 때 바로 보여 준다.</summary>
    private readonly Dictionary<string, (List<OcrLine> Lines, List<SourceBlock> Blocks, List<OverlayBlock> Shapes)> _pages = new();

    /// <summary>
    /// 한 페이지의 만화 식자 글자 크기를 맞춘다. 원문 글자 크기가 비슷한 덩어리는 페이지 대표 크기(말풍선 글자 크기의 중앙값)를 쓴다.
    /// 덩어리마다 잰 원문 글자 크기는 들쭉날쭉해서 번역 글자 크기도 들쭉날쭉했다 (2026-12-14 사용자 요청).
    /// 원문이 확연히 크거나 작은 것(외침, 작은 혼잣말)만 제 크기를 쓴다. 자리가 좁은 말풍선은 Fit이 더 작게 줄인다.
    /// </summary>
    internal static void EvenSizes(IReadOnlyList<SourceBlock> blocks, List<OverlayBlock> specs)
    {
        var manga = Enumerable.Range(0, specs.Count).Where(i => specs[i].Eraser != null).ToList();
        var basis = manga.Where(i => blocks[i].Bubble != null).Select(i => blocks[i].LineHeight).Order().ToList();
        if (basis.Count < 3) basis = manga.Select(i => blocks[i].LineHeight).Order().ToList();
        if (basis.Count == 0) return;
        var page = basis[basis.Count / 2];
        foreach (var i in manga)
        {
            var lh = blocks[i].LineHeight;
            var size = lh >= page * 0.8 && lh <= page * 1.3 ? page : lh;
            specs[i] = specs[i] with { LineHeight = Math.Clamp(size * MangaTypeset.ReadScale, 9, 48) };
        }
    }

    /// <summary>
    /// 이웃한 두 덩어리의 식자 영역이 겹치면(서로 이어진 구름 말풍선, 말풍선 바로 옆의 바깥 글) 두 원문 글자 상자 사이의 가운데 선에서 나눈다.
    /// 겹친 채 두면 두 번역이 서로 겹쳐 그려졌다 (2026-12-14 사용자 페이지). 원문 글자 상자끼리 겹치면(한 말풍선을 나눠 쓴 경우) 그대로 둔다.
    /// </summary>
    internal static void SeparateAreas(IReadOnlyList<SourceBlock> blocks, List<OverlayBlock> specs)
    {
        for (var i = 0; i < specs.Count; i++)
            for (var j = i + 1; j < specs.Count; j++)
            {
                if (specs[i].Eraser == null || specs[j].Eraser == null) continue;
                var both = Rect.Intersect(specs[i].Box, specs[j].Box);
                if (both.IsEmpty || both.Width < 1 || both.Height < 1) continue;
                // 둘레 상자만 겹치고 실제 모양은 안 겹치면(둥근 말풍선 둘의 모서리) 그대로 둔다
                var clash = false;
                for (var y = (int)Math.Floor(both.Top); y < both.Bottom && !clash; y++)
                    if (At(specs[i], y) is { } a && At(specs[j], y) is { } c && Math.Min(a.R, c.R) - Math.Max(a.L, c.L) > 1) clash = true;
                if (!clash) continue;
                Rect ta = blocks[i].Box, tb = blocks[j].Box;
                var gapX = Math.Max(tb.Left - ta.Right, ta.Left - tb.Right);
                var gapY = Math.Max(tb.Top - ta.Bottom, ta.Top - tb.Bottom);
                // 원문 글자 상자끼리 맞닿거나 겹치면 상자 가운데끼리 더 먼 쪽으로 나눈다
                var touching = gapX <= 0 && gapY <= 0;
                if (touching)
                {
                    gapX = Math.Abs((ta.Left + ta.Right) - (tb.Left + tb.Right)) / 2;
                    gapY = Math.Abs((ta.Top + ta.Bottom) - (tb.Top + tb.Bottom)) / 2;
                }
                var gap = Math.Max(2, Math.Min(blocks[i].LineHeight, blocks[j].LineHeight) * 0.1);
                if (gapX >= gapY)
                {
                    var (l, r) = ta.Left < tb.Left ? (i, j) : (j, i);
                    var mid = touching ? (blocks[l].Box.Left + blocks[l].Box.Right + blocks[r].Box.Left + blocks[r].Box.Right) / 4
                                       : (blocks[l].Box.Right + blocks[r].Box.Left) / 2;
                    var (sl, sr) = (specs[l], specs[r]);
                    specs[l] = ClipX(sl, sr, double.NegativeInfinity, mid - gap);
                    specs[r] = ClipX(sr, sl, mid + gap, double.PositiveInfinity);
                }
                else
                {
                    var (t, b) = ta.Top < tb.Top ? (i, j) : (j, i);
                    var mid = touching ? (blocks[t].Box.Top + blocks[t].Box.Bottom + blocks[b].Box.Top + blocks[b].Box.Bottom) / 4
                                       : (blocks[t].Box.Bottom + blocks[b].Box.Top) / 2;
                    specs[t] = ClipY(specs[t], double.NegativeInfinity, mid - gap);
                    specs[b] = ClipY(specs[b], mid + gap, double.PositiveInfinity);
                }
            }
    }

    /// <summary>식자 영역의 y번째(화면 기준) 픽셀 줄에서 쓸 수 있는 가로 구간 (화면 기준). 없으면 null.</summary>
    private static (double L, double R)? At(OverlayBlock s, int y)
    {
        if (y < s.Box.Top || y >= s.Box.Bottom) return null;
        if (s.Rows is not { } rows) return (s.Box.Left, s.Box.Right);
        var k = (int)(y - s.Box.Top);
        if (k < 0 || k >= rows.Length || rows[k].R <= rows[k].L) return null;
        return (s.Box.Left + rows[k].L, s.Box.Left + rows[k].R);
    }

    /// <summary>
    /// 식자 영역을 가로 [lo, hi] 안으로 줄인다. 잰 말풍선 모양(Rows)은 이웃(other)이 있는 높이의 줄만 자른다
    /// (이웃 말풍선과 맞닿은 높이만 양보하고 나머지는 그대로). 사각형 영역은 통째로.
    /// </summary>
    private static OverlayBlock ClipX(OverlayBlock s, OverlayBlock other, double lo, double hi)
    {
        if (s.Rows is not { } rows)
        {
            var nb = Rect.Intersect(s.Box, new Rect(new Point(Math.Max(lo, s.Box.Left), s.Box.Top), new Point(Math.Min(hi, s.Box.Right), s.Box.Bottom)));
            return nb.IsEmpty || nb.Width < 4 ? s : s with { Box = nb };
        }
        var nr = ((double L, double R)[])rows.Clone();
        for (var k = 0; k < nr.Length; k++)
        {
            if (At(other, (int)s.Box.Top + k) == null) continue;
            var (L, R) = nr[k];
            L = Math.Max(L, lo - s.Box.Left); R = Math.Min(R, hi - s.Box.Left);
            nr[k] = R > L ? (L, R) : (0, 0);
        }
        return s with { Rows = nr };
    }

    /// <summary>식자 영역을 세로 [lo, hi] 안으로 줄인다 (잰 모양은 줄 배열도 같이 잘라 영역 높이와 맞춘다).</summary>
    private static OverlayBlock ClipY(OverlayBlock s, double lo, double hi)
    {
        if (s.Rows is not { } rows)
        {
            var nb = Rect.Intersect(s.Box, new Rect(new Point(s.Box.Left, Math.Max(lo, s.Box.Top)), new Point(s.Box.Right, Math.Min(hi, s.Box.Bottom))));
            return nb.IsEmpty || nb.Height < 4 ? s : s with { Box = nb };
        }
        int r0 = Math.Clamp((int)Math.Ceiling(lo - s.Box.Top), 0, rows.Length), r1 = Math.Clamp((int)Math.Floor(hi - s.Box.Top), r0, rows.Length);
        if (r1 - r0 < 4) return s;
        return s with { Box = new Rect(s.Box.Left, s.Box.Top + r0, s.Box.Width, r1 - r0), Rows = rows[r0..r1] };
    }

    /// <summary>원문 덩어리 하나를 어떻게 덮어쓸지 정한다.</summary>
    internal static OverlayBlock MakeOverlayBlock(PixelBuffer image, SourceBlock b)
    {
        if (b.IsManga)
        {
            // 만화 말풍선: 원문 글자 픽셀만 지우고 말풍선 가운데에 식자한다
            var eraseBox = b.Box;
            // 글자가 영역 가장자리에 닿지 않게 여유를 둔다 (가장자리에 닿는 덩어리는 테두리·무늬로 보고 지우지 않음)
            // 글 방향으로는 넉넉하게 (검출 상자가 말줄임표 끝 점을 빠뜨리는 경우가 있다), 옆으로는 조금만
            var along = Math.Max(4, b.LineHeight * 0.6); var across = Math.Max(3, b.LineHeight * 0.25);
            if (b.Vertical) eraseBox.Inflate(across, along); else eraseBox.Inflate(along, across);
            if (b.Bubble is { } bub)
            {
                eraseBox.Intersect(bub); // 테두리 쪽은 BuildEraser가 타원 모양으로 피한다
            }
            eraseBox.Intersect(new Rect(0, 0, image.W, image.H));
            if (eraseBox.IsEmpty) eraseBox = b.Box;
            // 네모난 해설 칸은 타원이 아니라 사각형으로 지우고 식자한다
            var boxy = b.Bubble is { } bub0 && MangaTypeset.IsBoxy(image, bub0);
            var er = MangaTypeset.BuildEraser(image, eraseBox, b.Box, b.LineHeight, b.Bubble, boxy);

            // 식자 영역: 말풍선 하나를 혼자 쓰면 말풍선 안쪽 전체. 실제 안쪽 모양을 이미지에서 재서 줄마다 그 폭에 맞추고,
            // 못 재면(테두리가 끊긴 말풍선, 톤 바탕) 검출 상자에 맞춘 타원으로. 말풍선을 나눠 쓰거나 말풍선 밖 글이면 사각형 영역.
            Rect area; double shape; (double L, double R)[]? rows = null; var inner = "";
            if (b.Bubble is { } whole && b.AreaOverride == null)
            {
                shape = boxy ? 6 : 3;
                if (MangaTypeset.MeasureInterior(image, whole, b.Box, er.Bg, er.Mask, er.PatchBox, b.LineHeight) is { } m)
                {
                    (area, rows) = m;
                    inner = $" inner {(int)area.X},{(int)area.Y} {(int)area.Width}x{(int)area.Height}";
                }
                else
                {
                    inner = " noinner(" + MangaTypeset.InteriorFail + ")";
                    area = whole;
                    area.Inflate(-Math.Max(5, whole.Width * 0.06), -Math.Max(5, whole.Height * 0.06));
                }
            }
            else { area = b.TypesetArea(); shape = 0; }
            if (rows == null) area.Intersect(new Rect(0, 0, image.W, image.H)); // 잰 안쪽은 이미 화면 안 (줄 배열과 높이가 맞아야 한다)
            // 최대 글자 크기: 원문 글자보다 조금 작게 (MangaTypeset.ReadScale). 말풍선을 꽉 채우지 않고 여백을 남긴다.
            // (페이지 전체를 읽은 뒤 EvenSizes가 페이지 안에서 크기를 맞춘다)
            var free = b.Bubble == null;
            var maxFont = Math.Clamp(b.LineHeight * MangaTypeset.ReadScale, 9, 48);
            return new OverlayBlock(area, er.Bg, er.Fg, maxFont)
            {
                Eraser = er.Patch, EraserBox = er.PatchBox, Shape = shape, Rows = rows,
                // 말풍선 밖 글은 번역본처럼 굵은 테두리, 말풍선 안은 지우고 남은 점만 가리는 얇은 테두리
                Halo = er.Halo, HaloFrac = free ? 0.16 : 0.07,
                Note = er.Note + (boxy ? " boxy" : "") + inner,
            };
        }
        var (bg, fg) = ColorSampler.Sample(image, b.Box, b.LineHeight);
        var box = b.Box;
        // 세로 말풍선은 열 묶음이 좁아서 가로 한국어가 들어갈 자리가 모자란다. 말풍선 여백 쪽으로 조금 넓힌다.
        if (b.Vertical) box.Inflate(b.LineHeight * 0.6, 0);
        return new OverlayBlock(box, bg, fg, b.LineHeight);
    }

    // ── 글자 읽기: 만화 전용(말풍선 검출 + manga-ocr) 또는 Windows OCR ──

    private MangaReader? _manga;
    private bool _mangaFailed, _mangaCpu;

    private readonly object _mangaLock = new();

    /// <summary>만화 모델을 한 번만 불러온다 (미리 불러오기와 첫 번역이 동시에 불러도 하나만 만든다).</summary>
    private MangaReader? Manga()
    {
        lock (_mangaLock)
        {
            // 번역 장치를 CPU로 고르면 글자 인식도 CPU로. 설정을 바꾸면 다시 만든다
            // ('자동'인데 NVIDIA GPU가 없어 CPU로 정해진 경우도 포함)
            var cpu = DevicePlan.Choose(settings).Tier is AppSettings.DeviceCpu or AppSettings.DeviceCpuFast;
            // (이전 것은 읽는 중일 수 있어 바로 닫지 않는다)
            if (_manga != null && _mangaCpu != cpu) { _manga = null; _mangaFailed = false; }
            if (_manga != null || _mangaFailed) return _manga;
            try
            {
                if (MangaReader.FilesExist(settings.MangaDir))
                {
                    _mangaCpu = cpu;
                    var m = new MangaReader(settings.MangaDir, cpu);
                    try { m.Warmup(); } catch { /* 준비 실패는 첫 페이지가 조금 느릴 뿐 */ }
                    _manga = m;
                }
                else _mangaFailed = true;
            }
            catch { _mangaFailed = true; }
            return _manga;
        }
    }

    private async Task<(List<OcrLine> Lines, List<SourceBlock> Blocks, string Reader)> ReadTextAsync(PixelBuffer image, CancellationToken ct,
        Action<string>? onText = null)
    {
        if (settings.OcrMode != AppSettings.OcrScreen && await Task.Run(Manga, ct) is { } manga)
        {
            bool SameInterior(Rect a, Rect c) => MangaTypeset.Connected(image, a, c);
            var found = settings.OcrMode == AppSettings.OcrManga
                ? await manga.ReadAsync(image, ct, onText, SameInterior)
                : await manga.ReadIfMangaAsync(image, MangaReader.MangaThreshold, ct, onText, SameInterior);
            if (found != null)
            {
                var blocks = found.Select(SourceBlock.FromManga)
                    .OrderBy(b => b.Box.Top).ThenByDescending(b => b.Box.Right).ToList();
                SourceBlock.SplitSharedBubbles(blocks, SameInterior);
                return (blocks.SelectMany(b => b.Lines).ToList(), blocks, "만화 인식");
            }
        }
        var lines = await _ocr.RecognizeAsync(image, ct);
        return (lines, BlockGrouper.Group(lines), "인식");
    }

    /// <summary>
    /// 파일 번역: 페이지 한 장을 읽고 번역해서 번역이 덮인 이미지를 돌려준다. 화면에 띄우지 않고 기록도 남기지 않는다.
    /// 만화 모델 파일이 있으면 항상 만화 인식을 쓴다 (받아 둔 만화는 대부분 말풍선이라서).
    /// </summary>
    internal async Task<BitmapSource> TranslatePageAsync(PixelBuffer image, ITranslator translator, CancellationToken ct)
    {
        List<SourceBlock> blocks;
        var manga = await Task.Run(Manga, ct);
        if (manga != null)
        {
            bool SameInterior(Rect a, Rect c) => MangaTypeset.Connected(image, a, c);
            var found = await manga.ReadAsync(image, ct, null, SameInterior);
            blocks = found.Select(SourceBlock.FromManga)
                .OrderBy(b => b.Box.Top).ThenByDescending(b => b.Box.Right).ToList();
            SourceBlock.SplitSharedBubbles(blocks, SameInterior);
        }
        else blocks = BlockGrouper.Group(await _ocr.RecognizeAsync(image, ct));
        if (blocks.Count == 0) return image.ToBitmapSource();

        var bl = blocks;
        var specs = await Task.Run(() => bl.AsParallel().AsOrdered().Select(b => MakeOverlayBlock(image, b)).ToList(), ct);
        SeparateAreas(blocks, specs);
        EvenSizes(blocks, specs);

        var texts = blocks.Select(b => b.Text).ToList();
        var outs = new string[blocks.Count];
        Action<int, string> onBlock = (i, t) => { if (i >= 0 && i < outs.Length) outs[i] = t; };
        if (translator is LocalTranslator local)
            await local.TranslateAsync(texts, blocks.Select(b => b.Lang).ToList(), onBlock, ct);
        else
            await translator.TranslateAsync(texts, onBlock, ct);

        var overlay = new TranslationOverlay(new Win32.RECT { Left = 0, Top = 0, Right = image.W, Bottom = image.H }, IntPtr.Zero);
        try
        {
            overlay.SetBlocks(specs);
            for (var i = 0; i < outs.Length; i++) overlay.SetText(i, outs[i] ?? "");
            var rect = new Rect(0, 0, image.W, image.H);
            return SnapshotSaver.Compose(image.ToBitmapSource(), dc => dc.DrawImage(overlay.RenderBlocks(), rect));
        }
        finally { overlay.Close(); }
    }

    private static readonly string[] ImageExts = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];
    private CancellationTokenSource? _bookCts;
    public bool IsBookRunning => _bookCts != null;
    public void CancelBook() => _bookCts?.Cancel();

    /// <summary>
    /// 받아 둔 만화를 페이지 순서대로 번역한다. 입력은 이미지가 든 폴더, 또는 zip·cbz 파일.
    /// 결과는 원본 옆에 '&lt;이름&gt;_번역' 폴더를 만들어 같은 파일 이름의 PNG로 저장한다. 원본은 건드리지 않는다.
    /// </summary>
    public async Task<(int Done, int Failed, string OutDir)> TranslateBookAsync(string input, Action<string> progress)
    {
        if (IsBookRunning || !Ready()) return (0, 0, "");
        var full = Path.GetFullPath(input).TrimEnd('\\');
        var stem = Directory.Exists(full) ? Path.GetFileName(full) : Path.GetFileNameWithoutExtension(full);
        var outDir = Path.Combine(Path.GetDirectoryName(full)!, stem + "_번역");
        Directory.CreateDirectory(outDir);
        var cts = _bookCts = new CancellationTokenSource();
        var done = 0; var failed = 0;
        try
        {
            // 페이지 목록: (파일 이름, 여는 방법). zip은 전체 시간 동안 열어 둔다.
            using var zip = Directory.Exists(full) ? null : System.IO.Compression.ZipFile.OpenRead(full);
            var pages = (zip == null
                    ? Directory.EnumerateFiles(full).Select(f => (Name: Path.GetFileName(f), Open: (Func<Stream>)(() => File.OpenRead(f))))
                    : zip.Entries.Where(e => e.Name.Length > 0).Select(e => (Name: e.Name, Open: (Func<Stream>)(() => e.Open()))))
                .Where(p => ImageExts.Contains(Path.GetExtension(p.Name).ToLowerInvariant()))
                .OrderBy(p => Regex.Replace(p.Name, @"\d+", m => m.Value.PadLeft(12, '0')), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (pages.Count == 0) { progress("이미지를 찾지 못했어요"); return (0, 0, outDir); }
            var translator = CreateTranslator();
            for (var i = 0; i < pages.Count; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                progress($"{i + 1}/{pages.Count} 번역 중");
                try
                {
                    // zip 항목 스트림은 되감기가 안 돼서 메모리에 먼저 옮긴 뒤 해독한다
                    using var ms = new MemoryStream();
                    using (var es = pages[i].Open()) es.CopyTo(ms);
                    ms.Position = 0;
                    var img = DecodePage(ms);
                    var result = await TranslatePageAsync(img, translator, cts.Token);
                    var name = Path.GetFileNameWithoutExtension(pages[i].Name) + ".png";
                    SnapshotSaver.WritePng(result, Path.Combine(outDir, name));
                    done++;
                }
                catch (OperationCanceledException) { throw; }
                catch (DeviceStartException) { throw; } // 장치가 안 뜨면 나머지도 같은 이유로 실패하니 멈춘다
                catch (Exception e)
                {
                    failed++;
                    DevLog($"파일 번역 실패 {pages[i].Name}: {e.GetType().Name}: {e.Message.Replace('\n', ' ')}");
                }
            }
            DevLog($"파일 번역 끝: {done}쪽 완료, {failed}쪽 실패 → {outDir}");
            return (done, failed, outDir);
        }
        catch (OperationCanceledException) { DevLog($"파일 번역 취소됨: {done}쪽 완료"); return (done, failed, outDir); }
        finally { _bookCts = null; }
    }

    private static PixelBuffer DecodePage(Stream s)
    {
        var dec = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var src = new FormatConvertedBitmap(dec.Frames[0], PixelFormats.Bgra32, null, 0);
        if (src.PixelWidth == 0 || src.PixelHeight == 0) throw new InvalidDataException("이미지를 읽지 못했어요");
        var buf = new byte[src.PixelWidth * src.PixelHeight * 4];
        src.CopyPixels(buf, src.PixelWidth * 4, 0);
        for (var i = 3; i < buf.Length; i += 4) buf[i] = 255; // 알파는 항상 불투명 (화면 캡처와 같게)
        return new PixelBuffer(src.PixelWidth, src.PixelHeight, buf);
    }

    /// <summary>만화 모델을 미리 불러 둔다 (처음 쓸 때 1~2초 걸리는 것을 없앤다).</summary>
    public void PreloadManga()
    {
        if (settings.OcrMode != AppSettings.OcrScreen) _ = Task.Run(Manga);
    }

    private ITranslator CreateTranslator() => settings.Provider switch
    {
        AppSettings.ProviderLocal => CreateLocal(),
        AppSettings.ProviderGpt => new OpenAiTranslator(settings.KeyFor(AppSettings.ProviderGpt) ?? ""),
        AppSettings.ProviderGemini => new GeminiTranslator(settings.KeyFor(AppSettings.ProviderGemini) ?? ""),
        _ => new ClaudeTranslator(settings.ClaudeKey ?? "", settings.ClaudeModel),
    };

    private LocalTranslator CreateLocal()
    {
        var plan = _lastPlan = DevicePlan.Choose(settings);
        return new LocalTranslator(localEngine, plan.Ja, plan.En, plan.Label);
    }

    /// <summary>앱 시작 때 일본어 모델을 미리 올려 두어 첫 번역을 빠르게 한다.</summary>
    public void Preload()
    {
        if (settings.Provider != AppSettings.ProviderLocal) return;
        _ = Task.Run(async () =>
        {
            try { await localEngine.EnsureAsync(DevicePlan.Choose(settings).Ja, CancellationToken.None); }
            catch { /* 실제 번역할 때 오류를 보여 준다 */ }
        });
    }

    /// <summary>지우기 단축키: 지금 앞에 있는 창의 번역을 지운다. 그 창에 번역이 없으면 전부 지운다.</summary>
    public void ClearActive()
    {
        var fg = Win32.GetForegroundWindow();
        var mine = _sessions.Where(s => s.Overlay.Target == fg).ToList();
        foreach (var s in mine.Count > 0 ? mine : _sessions.ToList()) Remove(s);
    }

    /// <summary>
    /// 번역 화면 저장 단축키: 지금 앞에 있는 창의 가장 최근 번역(없으면 전체에서 가장 최근)을
    /// 원본+번역 합성 이미지와 인식 정보로 저장한다.
    /// </summary>
    public void SaveSnapshot()
    {
        var fg = Win32.GetForegroundWindow();
        var s = _sessions.LastOrDefault(x => x.Overlay.Target == fg && x.Record != null)
                ?? _sessions.LastOrDefault(x => x.Record != null);
        if (s?.Record is not { } rec)
        {
            MessageBox.Show(Native.Hotkey.Parse(settings.KeyRegion) is { } rk
                ? $"저장할 번역이 없어요. 먼저 {rk} 키로 번역해 주세요." : "저장할 번역이 없어요. 먼저 화면을 번역해 주세요.", "ScreenLens");
            return;
        }
        try
        {
            var path = SnapshotSaver.Save(s.Overlay, rec);
            s.Overlay.SetStatus($"저장했어요 (클립보드에도 복사): {System.IO.Path.GetFileName(path)}", autoHideMs: 3000);
        }
        catch (Exception e)
        {
            s.Overlay.SetStatus("저장 실패: " + e.Message, error: true, autoHideMs: 4000);
        }
    }

    public void ClearAll()
    {
        foreach (var s in _sessions.ToList()) Remove(s);
    }

    private void Remove(Session s)
    {
        s.Cts.Cancel();
        _sessions.Remove(s);
        s.Overlay.Close();
    }

    private static bool Intersects(Win32.RECT a, Win32.RECT b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}
