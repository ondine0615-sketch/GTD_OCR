using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenLens.Capture;
using ScreenLens.Ocr;
using ScreenLens.Settings;

namespace ScreenLens;

/// <summary>
/// 개발용: 저장해 둔 이미지로 글자 읽기를 다시 돌려 결과를 텍스트 파일로 남긴다.
/// ScreenLens.exe --replay-ocr 출력.txt 이미지1.png 이미지2.png …
/// 화면 캡처 없이 같은 페이지로 인식 방식을 비교하려고 쓴다.
/// </summary>
internal static class DevReplay
{
    /// <summary>
    /// 개발용: 단축키 글자 해석, 설정 창 단축키 칸의 키 처리, 설정 창 모습(output.settings.png)을 확인한다.
    /// 설정 창은 기본값으로 화면 밖에 띄우고, 저장 버튼은 누르지 않는다 (실제 설정 파일을 건드리지 않음).
    /// </summary>
    public static void TestHotkeys(string output)
    {
        var log = new System.Text.StringBuilder();
        var fails = 0;
        void Check(string what, bool ok) { log.AppendLine($"{(ok ? "통과" : "실패")}  {what}"); if (!ok) fails++; }

        // 1) 글자 ↔ 단축키
        foreach (var (text, expect) in new (string, string?)[]
                 {
                     ("F1", "F1"), ("shift+f1", "Shift+F1"), ("Ctrl+Shift+T", "Ctrl+Shift+T"), ("alt+ctrl+5", "Ctrl+Alt+5"),
                     ("PageUp", "PageUp"), ("Win+F9", "Win+F9"), ("", null), ("Ctrl+", null), ("Foo", null), ("Hyper+F1", null),
                 })
            Check($"해석 '{text}' → {expect ?? "(없음)"}", Native.Hotkey.Parse(text)?.ToString() == expect);
        Check("F1 가상 키 0x70", Native.Hotkey.Parse("F1")!.Value.VirtualKey == 0x70);
        Check("F4 가상 키 0x73", Native.Hotkey.Parse("F4")!.Value.VirtualKey == 0x73);
        Check("Shift+F1 보조 키 = Shift", Native.Hotkey.Parse("Shift+F1")!.Value.Win32Modifiers == Native.Win32.MOD_SHIFT);
        foreach (var (text, bad) in new[]
                 {
                     ("F1", false), ("Pause", false), ("Ctrl+A", false), ("Alt+Q", false), ("Alt+R", false), ("Alt+F1", false),
                     ("A", true), ("Shift+A", true), ("F12", true), ("Space", true), ("Alt+F4", true), ("Alt+Tab", true), ("Alt+Space", true),
                 })
            Check($"{text} {(bad ? "거절" : "허용")}", (Native.Hotkey.Parse(text)!.Value.Problem() != null) == bad);
        Check("Alt+Q 보조 키 = Alt, 가상 키 0x51",
            Native.Hotkey.Parse("Alt+Q") is { } aq && aq.Win32Modifiers == Native.Win32.MOD_ALT && aq.VirtualKey == 0x51);
        Check("Ctrl+Alt+Q 보조 키 = Ctrl+Alt, 글자로 되돌리면 그대로",
            Native.Hotkey.Parse("ctrl+alt+q") is { } caq && caq.Win32Modifiers == (Native.Win32.MOD_CONTROL | Native.Win32.MOD_ALT)
            && caq.ToString() == "Ctrl+Alt+Q" && caq.Problem() == null);

        // 2) 설정 창: 화면 밖에 띄워서 단축키 칸에 키를 눌러 본다
        var w = new SettingsWindow(new AppSettings(), () => { }, () => { })
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false,
        };
        w.Show();
        w.UpdateLayout();
        var boxes = FindAll<System.Windows.Controls.TextBox>(w).Where(b => b.IsReadOnly).ToList();
        string Tags() => string.Join("/", boxes.Select(b => (string)b.Tag));
        Check($"단축키 칸 5개 (찾은 수 {boxes.Count})", boxes.Count == 5);
        const string defaults = "Ctrl+Alt+Q/Ctrl+Alt+W/Ctrl+Alt+E/Ctrl+Alt+A/Ctrl+Alt+X";
        Check($"처음 값 {defaults} ({Tags()})", Tags() == defaults);
        var problem = FindAll<System.Windows.Controls.TextBlock>(w).First(t => ReferenceEquals(t.Foreground, Brushes.Firebrick));
        void Press(System.Windows.Controls.TextBox b, System.Windows.Input.Key k) =>
            b.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(b), 0, k)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        var region = boxes[0];
        Press(region, System.Windows.Input.Key.F6);
        Check("F6 누르면 F6", (string)region.Tag == "F6" && region.Text == "F6");
        Press(region, System.Windows.Input.Key.A);
        Check($"A 혼자는 거절, F6 유지 ({problem.Text})", (string)region.Tag == "F6" && problem.Text.Length > 0);
        Press(region, System.Windows.Input.Key.F12);
        Check("F12 거절", (string)region.Tag == "F6" && problem.Text.Contains("F12"));
        Press(region, System.Windows.Input.Key.F7);
        Check("F7 누르면 F7, 안내 지워짐", (string)region.Tag == "F7" && problem.Text == "");
        Press(region, System.Windows.Input.Key.Delete);
        Check("Delete = 사용 안 함", (string)region.Tag == "" && region.Text == "(사용 안 함)");
        Press(region, System.Windows.Input.Key.Escape);
        Check("Esc는 값 그대로", (string)region.Tag == "" && region.Text == "(사용 안 함)");
        var reset = FindAll<System.Windows.Controls.Button>(w).First(b => b.Content is string c && c.StartsWith("기본값"));
        reset.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check($"기본값 버튼 ({Tags()})", Tags() == defaults);

        // 3) 모습: 안내 문구가 보이는 상태로 찍는다
        Press(region, System.Windows.Input.Key.A);
        w.UpdateLayout();
        var root = (FrameworkElement)VisualTreeHelper.GetChild(w, 0);
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var f = File.Create(output + ".settings.png")) enc.Save(f);
        w.Close();
        log.AppendLine(fails == 0 ? "모두 통과" : $"실패 {fails}개");
        File.WriteAllText(output, log.ToString());
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var d in FindAll<T>(c)) yield return d;
        }
    }

    /// <summary>
    /// ScreenLens.exe --bench-translate 출력.txt 장치(auto/gpu/cpu/cpu_fast) 정보.json…
    /// 저장해 둔 페이지의 원문을 실제 앱과 같은 방식(장치 선택·서버 설정·지시문)으로 번역하고 시간을 잰다.
    /// </summary>
    public static async Task BenchTranslateAsync(string output, string device, IEnumerable<string> infoJsons)
    {
        var settings = AppSettings.Load();
        settings.Provider = AppSettings.ProviderLocal;
        settings.Device = device;
        using var engine = new Translate.LocalEngine(settings.LocalServer);
        var log = new System.Text.StringBuilder();
        Translate.DevicePlan plan;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            plan = Translate.DevicePlan.Choose(settings);
            log.AppendLine($"장치 {plan.Tier}  모델 {Path.GetFileName(plan.Ja.Path)}");
            try { await engine.EnsureAsync(plan.Ja, CancellationToken.None); break; }
            catch (Translate.DeviceStartException d) when (Translate.DevicePlan.Lower(plan.Tier, d.GpuUnusable) is { } lower)
            {
                // 앱과 같은 흐름: 이유 안내 → 한 단계 내림 (창은 그림으로 남긴다)
                log.AppendLine($"실패 ({sw.ElapsedMilliseconds}ms): {d.Reason}\n→ 한 단계 내림: {lower}");
                DeviceFallbackWindow.RenderPng(d.Reason, Translate.DevicePlan.Describe(plan.Tier),
                    Translate.DevicePlan.Describe(lower), output + $".{plan.Tier}.png");
                settings.Device = lower;
                sw.Restart();
            }
        }
        var tr = new Translate.LocalTranslator(engine, plan.Ja, plan.En, plan.Label);
        log.AppendLine($"모델 불러오기 {sw.ElapsedMilliseconds}ms, 동시 {plan.Ja.Parallel}");
        // 앱은 시작할 때 모델을 미리 올려 두므로, 처음 한 번의 예열 시간은 빼고 잰다
        sw.Restart();
        await tr.TranslateAsync(["予熱です。", "準備中", "テスト"], (_, _) => { }, CancellationToken.None);
        log.AppendLine($"예열 {sw.ElapsedMilliseconds}ms");
        foreach (var info in infoJsons)
        {
            var texts = new List<string>();
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(info)))
                foreach (var b in doc.RootElement.GetProperty("blocks").EnumerateArray())
                    texts.Add(b.GetProperty("source").GetString()!);
            var outs = new string[texts.Count];
            sw.Restart();
            long first = -1;
            await tr.TranslateAsync(texts, (i, t) => { if (first < 0) first = sw.ElapsedMilliseconds; outs[i] = t; }, CancellationToken.None);
            log.AppendLine($"\n## {Path.GetFileName(info)}: 말풍선 {texts.Count}개, 첫 결과 {first}ms, 전체 {sw.ElapsedMilliseconds}ms");
            for (var i = 0; i < texts.Count; i++) log.AppendLine($"- {texts[i].Replace('\n', ' ')} → {outs[i]}");
        }
        File.WriteAllText(output, log.ToString());
    }

    /// <summary>
    /// ScreenLens.exe --bench-pipeline 출력.txt 장치 원본1.png 원본2.png …
    /// 고정 영역이 페이지 변화를 알아챈 뒤 하는 일(만화 인식 → 번역)을 앱과 같은 순서로 하고 단계별 시간을 잰다.
    /// 번역 기억(캐시)은 페이지마다 지워서 처음 보는 페이지로 잰다.
    /// </summary>
    public static async Task BenchPipelineAsync(string output, string device, IEnumerable<string> images)
    {
        var ct = CancellationToken.None;
        var settings = AppSettings.Load();
        settings.Device = device;
        using var manga = new MangaReader(settings.MangaDir);
        var plan = Translate.DevicePlan.Choose(settings);
        using var engine = new Translate.LocalEngine(settings.LocalServer);
        var tr = new Translate.LocalTranslator(engine, plan.Ja, plan.En, plan.Label);
        await engine.EnsureAsync(plan.Ja, ct);
        var log = new System.Text.StringBuilder(
            $"{tr.DisplayName} {Path.GetFileName(plan.Ja.Path)} 동시 {plan.Ja.Parallel}, 만화 인식 {(manga.OnGpu ? "GPU" : "CPU")}\n");
        var imgs = images.Select(p => (Name: Path.GetFileName(p), Img: Load(p))).ToList();

        var texts = new System.Text.StringBuilder();
        var missed = new System.Text.StringBuilder();
        async Task<(long Ocr, long First, long Total, int Count, string Prof)> One(PixelBuffer img)
        {
            Translate.LocalTranslator.ClearCache();
            var prefetched = new HashSet<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // 앱과 같이: 말풍선 하나를 다 읽을 때마다 번역을 먼저 시작 (SCREENLENS_NOPREFETCH=1이면 끔, 비교용)
            var prefetch = Environment.GetEnvironmentVariable("SCREENLENS_NOPREFETCH") == "1" ? null
                : (Action<string>)(t => { lock (prefetched) prefetched.Add(t); tr.Prefetch(t, ct); });
            bool SameInterior(Rect a, Rect c) => Overlay.MangaTypeset.Connected(img, a, c);
            var found = await manga.ReadAsync(img, ct, prefetch, SameInterior);
            var blocks = found.Select(SourceBlock.FromManga).OrderBy(b => b.Box.Top).ThenByDescending(b => b.Box.Right).ToList();
            SourceBlock.SplitSharedBubbles(blocks, SameInterior);
            // 미리 번역한 글과 최종 대사가 같은지 (개발용: 다르면 그 대사는 다 읽은 뒤에야 번역이 시작된다)
            if (Environment.GetEnvironmentVariable("SCREENLENS_PREFETCHLOG") == "1")
                lock (prefetched) foreach (var b in blocks) if (!prefetched.Contains(b.Text)) missed.AppendLine("  미리 번역 못 함: " + b.Text.Replace('\n', ' '));
            var ocr = sw.ElapsedMilliseconds;
            foreach (var b in blocks) texts.AppendLine("  " + b.Text.Replace('\n', ' '));
            long first = -1;
            await tr.TranslateAsync(blocks.Select(b => b.Text).ToList(), (_, _) => { if (first < 0) first = sw.ElapsedMilliseconds; }, ct);
            return (ocr, first, sw.ElapsedMilliseconds, blocks.Count, manga.LastProfile);
        }

        await One(imgs[0].Img); // 예열 (앱은 미리 불러 둔다)
        long sum = 0;
        for (var round = 1; round <= 2; round++)
            foreach (var (name, img) in imgs)
            {
                var r = await One(img);
                if (round == 2) sum += r.Total;
                log.AppendLine($"[{round}] {name}: 말풍선 {r.Count}개 · 인식 {r.Ocr}ms · 첫 번역 {r.First}ms · 전체 {r.Total}ms\n      인식 내역: {r.Prof}");
            }
        log.AppendLine($"2회차 평균 {sum / imgs.Count}ms/페이지");
        if (missed.Length > 0) log.Append("\n미리 번역과 다른 대사 (3회 합계)\n").Append(missed);
        File.WriteAllText(output, log.ToString());
        File.WriteAllText(output + ".texts.txt", texts.ToString()); // 읽은 글자 (방식 비교용)
    }

    public static async Task RunAsync(string output, IEnumerable<string> images)
    {
        var settings = AppSettings.Load();
        using var manga = MangaReader.FilesExist(settings.MangaDir) ? new MangaReader(settings.MangaDir) : null;
        var ocr = new OcrService();
        using var w = new StreamWriter(output);
        w.WriteLine($"manga={(manga == null ? "없음" : manga.OnGpu ? "GPU" : "CPU")} dir={settings.MangaDir}");
        foreach (var path in images)
        {
            var img = Load(path);
            w.WriteLine($"== {Path.GetFileName(path)} ({img.W}x{img.H})");
            if (manga != null)
            {
                await manga.ReadAsync(img, CancellationToken.None); // 첫 실행 준비 시간 제외
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var found = await manga.ReadAsync(img, CancellationToken.None);
                w.WriteLine($"-- 만화 인식 {sw.ElapsedMilliseconds}ms, {found.Count}개");
                var det = await manga.DetectAsync(img, CancellationToken.None);
                var vertical = det.Free.Count(f => f.Box.Height > f.Box.Width * 1.2);
                var horizontal = det.Free.Count(f => f.Box.Width > f.Box.Height * 1.2);
                var auto = MangaReader.LooksLikeManga(det.Texts, det.Free, MangaReader.MangaThreshold);
                w.WriteLine($"-- 자동 판정: 말풍선 글자 {det.Texts.Count}, 바깥 글자 {det.Free.Count}(세로 {vertical}, 가로 {horizontal}), 말풍선 {det.Bubbles.Count} → {(auto ? "만화" : "일반")}"
                    + (det.Texts.Count < MangaReader.MangaThreshold && auto ? " (예전 기준이면 일반)" : ""));
                foreach (var b in found.Select(SourceBlock.FromManga).OrderBy(b => b.Box.Top).ThenByDescending(b => b.Box.Right))
                    w.WriteLine($"  [{(int)b.Box.X},{(int)b.Box.Y},{(int)b.Box.Width},{(int)b.Box.Height}] 글자{b.LineHeight:F0} {b.Text}");
            }
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            var lines = await ocr.RecognizeAsync(img, CancellationToken.None);
            w.WriteLine($"-- Windows OCR {sw2.ElapsedMilliseconds}ms");
            foreach (var b in BlockGrouper.Group(lines)) w.WriteLine("  " + b.Text.Replace("\n", " / "));
        }
    }

    /// <summary>
    /// ScreenLens.exe --replay-render 결과.png 원본.png 정보.json
    /// 저장된 원본을 만화 인식으로 다시 읽고, 정보.json의 번역(같은 원문)으로 식자해서 이미지로 남긴다.
    /// </summary>
    public static async Task RenderAsync(string output, string original, string infoJson)
    {
        var settings = AppSettings.Load();
        using var manga = new MangaReader(settings.MangaDir);
        var img = Load(original);
        var found = await manga.ReadAsync(img, CancellationToken.None);
        var blocks = found.Select(SourceBlock.FromManga).OrderBy(b => b.Box.Top).ThenByDescending(b => b.Box.Right).ToList();
        SourceBlock.SplitSharedBubbles(blocks, (a, c) => Overlay.MangaTypeset.Connected(img, a, c));

        var known = new Dictionary<string, string>();
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(infoJson)))
            foreach (var b in doc.RootElement.GetProperty("blocks").EnumerateArray())
                if (b.GetProperty("translation").GetString() is { Length: > 0 } tr) known[b.GetProperty("source").GetString()!] = tr;
        // 저장할 때 아직 번역이 안 왔거나 다시 읽은 원문이 달라진 덩어리: SCREENLENS_REPLAY_MT(이미 떠 있는 llama-server 주소)가 있으면 거기서 번역
        if (Environment.GetEnvironmentVariable("SCREENLENS_REPLAY_MT") is { Length: > 0 } mt)
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            foreach (var b in blocks.Where(b => !known.ContainsKey(b.Text)))
            {
                var body = new System.Text.Json.Nodes.JsonObject
                {
                    ["messages"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = $"Translate the following segment into Korean, without additional explanation.\n\n{b.Text.Trim()}",
                    }),
                    ["max_tokens"] = b.Text.Length * 3 + 32, ["temperature"] = 0,
                };
                using var r = await http.PostAsync(mt.TrimEnd('/') + "/v1/chat/completions",
                    new System.Net.Http.StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
                var node = System.Text.Json.Nodes.JsonNode.Parse(await r.Content.ReadAsStringAsync());
                if (node?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() is { } ko)
                    known[b.Text] = Translate.LocalTranslator.NormalizeKo(ko.Trim());
            }
        }

        var region = new Native.Win32.RECT { Left = 0, Top = 0, Right = img.W, Bottom = img.H };
        var overlay = new Overlay.TranslationOverlay(region, IntPtr.Zero);
        var specs = blocks.Select(b => LensController.MakeOverlayBlock(img, b)).ToList();
        LensController.SeparateAreas(blocks, specs);
        LensController.EvenSizes(blocks, specs);
        // 개발용: 지우개가 메운 자리를 원본 위에 자홍색으로 칠해 남긴다 (SCREENLENS_DUMPMASK=1)
        if (Environment.GetEnvironmentVariable("SCREENLENS_DUMPMASK") == "1") DumpMask(img, specs, output + "_mask.png");
        string Typeset(int i)
        {
            if (specs[i].Eraser == null || !known.TryGetValue(blocks[i].Text, out var ko)) return "";
            var p = Overlay.MangaTypeset.Fit(ko, specs[i].Box.Width, specs[i].Box.Height, specs[i].Shape, specs[i].LineHeight, specs[i].Rows);
            var where = double.IsNaN(p.Top) ? "" : $" top={p.Top:F0}" + (p.Centers is { } cs ? " x=" + string.Join(",", cs.Select(c => c.ToString("F0"))) : "");
            return $" | fs={p.Size:F1}{where} {p.Text.Replace("\n", " / ")}";
        }
        File.WriteAllLines(output + "_debug.txt", blocks.Select((b, i) =>
            $"{b.Text} | box {R(b.Box)} | bubble {(b.Bubble is { } bb ? R(bb) : "-")} | override {(b.AreaOverride is { } o ? R(o) : "-")} | area {R(specs[i].Box)} shape={specs[i].Shape} max={specs[i].LineHeight:F0} char={b.LineHeight:F0} | {specs[i].Note}{Typeset(i)}"));
        overlay.SetBlocks(specs);
        for (var i = 0; i < blocks.Count; i++)
            overlay.SetText(i, known.TryGetValue(blocks[i].Text, out var t) ? t : "(번역 없음) " + blocks[i].Text);
        Overlay.SnapshotSaver.Save(overlay, new Overlay.SnapshotSaver.Record(img, blocks.SelectMany(b => b.Lines).ToList(), blocks,
            blocks.Select(b => known.GetValueOrDefault(b.Text)).ToArray(), "replay"), output);
    }

    private static string R(Rect r) => $"{r.X:F0},{r.Y:F0} {r.Width:F0}x{r.Height:F0}";

    private static void DumpMask(PixelBuffer img, List<Overlay.OverlayBlock> specs, string path)
    {
        var px = new byte[img.W * img.H * 4];
        for (var y = 0; y < img.H; y++)
            for (var x = 0; x < img.W; x++)
            {
                var (B, G, R) = img.At(x, y); var o = (y * img.W + x) * 4;
                px[o] = B; px[o + 1] = G; px[o + 2] = R; px[o + 3] = 255;
            }
        foreach (var s in specs)
        {
            if (s.Eraser is not BitmapSource e) continue;
            var src = e.Format == PixelFormats.Bgra32 ? e : new FormatConvertedBitmap(e, PixelFormats.Bgra32, null, 0);
            int pw = src.PixelWidth, ph = src.PixelHeight;
            var p = new byte[pw * ph * 4];
            src.CopyPixels(p, pw * 4, 0);
            int ox = (int)Math.Round(s.EraserBox.X), oy = (int)Math.Round(s.EraserBox.Y);
            for (var y = 0; y < ph; y++)
                for (var x = 0; x < pw; x++)
                {
                    var a = p[(y * pw + x) * 4 + 3];
                    int gx = ox + x, gy = oy + y;
                    if (a == 0 || gx < 0 || gy < 0 || gx >= img.W || gy >= img.H) continue;
                    var o = (gy * img.W + gx) * 4;
                    px[o] = (byte)((px[o] + 255) / 2); px[o + 1] = (byte)(px[o + 1] / 2); px[o + 2] = (byte)((px[o + 2] + 255) / 2);
                }
        }
        var bmp = BitmapSource.Create(img.W, img.H, 96, 96, PixelFormats.Bgra32, null, px, img.W * 4);
        using var fs = File.Create(path);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        enc.Save(fs);
    }

    private static PixelBuffer Load(string path)
    {
        var src = new FormatConvertedBitmap(BitmapFrame.Create(new Uri(Path.GetFullPath(path))), PixelFormats.Bgra32, null, 0);
        var buf = new byte[src.PixelWidth * src.PixelHeight * 4];
        src.CopyPixels(buf, src.PixelWidth * 4, 0);
        return new PixelBuffer(src.PixelWidth, src.PixelHeight, buf);
    }
}
