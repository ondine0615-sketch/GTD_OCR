using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenLens.Capture;

namespace ScreenLens.Overlay;

/// <summary>
/// 만화 식자: 사람이 번역본을 만들 때처럼
/// 1) 원문 글자 획만 지우고 (깨끗한 바탕은 바탕색으로, 톤·그림 바탕은 둘레 색으로 메워서. 네모로 덮지 않는다)
/// 2) 한국어를 말풍선 가운데에 어절 단위로 짧게 줄바꿈해서 가운데 정렬로, 테두리를 둘러 쓴다.
/// </summary>
internal static class MangaTypeset
{
    public static readonly FontFamily Font = new("Malgun Gothic");
    internal static readonly Typeface Face = new(Font, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly CultureInfo Ko = CultureInfo.GetCultureInfo("ko-KR");
    private static readonly Color Ink = Color.FromRgb(0x14, 0x14, 0x14);

    /// <summary>지우개 결과: 원문 위에 덮을 그림과 그 자리, 바탕색·글자색·글자 테두리색. Note는 개발용 기록.</summary>
    public sealed record Erase(BitmapSource Patch, Rect PatchBox, Color Bg, Color Fg, Color Halo, string Note)
    {
        /// <summary>지운 픽셀 (PatchBox 안, 한 줄씩). 말풍선 안쪽 모양을 잴 때 글자 자리를 바탕으로 보려고.</summary>
        public bool[]? Mask { get; init; }
    }

    /// <summary>
    /// 원문 글자 지우개. 글자 획(과 흰 테두리 글자면 그 테두리)만 골라 그 자리만 메운다. 말풍선 테두리·그림·톤은 그대로 남는다.
    /// 글자 둘레가 깨끗하면(흰 말풍선·해설 칸·민무늬 바탕) 바탕색으로 칠하고, 톤·그림 위면 둘레 색으로 부드럽게 메운다.
    /// region: 글자를 찾는 범위 (검출 상자보다 조금 넓게), textBox: 검출된 글자 상자.
    /// </summary>
    public static Erase BuildEraser(PixelBuffer img, Rect region, Rect textBox, double charSize, Rect? bubble, bool boxy)
    {
        int x0 = Math.Clamp((int)Math.Floor(region.Left), 0, img.W - 1), y0 = Math.Clamp((int)Math.Floor(region.Top), 0, img.H - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(region.Right), x0 + 1, img.W), y1 = Math.Clamp((int)Math.Ceiling(region.Bottom), y0 + 1, img.H);
        int w = x1 - x0, h = y1 - y0, n = w * h;
        var rs = new byte[n]; var gs = new byte[n]; var bs = new byte[n];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var (B, G, R) = img.At(x0 + x, y0 + y);
                var i = y * w + x; rs[i] = R; gs[i] = G; bs[i] = B;
            }
        // 바탕색은 영역 안 픽셀의 중앙값 (글자는 영역의 일부라서 중앙값은 바탕이 된다)
        var bg = Color.FromRgb(Median(rs), Median(gs), Median(bs));
        int D(int i) => Math.Abs(rs[i] - bg.R) + Math.Abs(gs[i] - bg.G) + Math.Abs(bs[i] - bg.B);
        double L(int i) => 0.299 * rs[i] + 0.587 * gs[i] + 0.114 * bs[i];
        var bgL = Luma(bg);

        // 글자 상자(+조금). 이 안에 걸친 덩어리는 크기와 상관없이 지운다. 예전에는 말풍선을 타원으로 보고 타원 밖은 안 지웠는데,
        // 네모난 해설 칸과 통통한 말풍선에서 모서리 쪽 글자가 남았다 (2026-12-14 사용자 페이지).
        var m1 = Math.Max(2, charSize * 0.15);
        double cl = textBox.Left - m1 - x0, ct = textBox.Top - m1 - y0, cr = textBox.Right + m1 - x0, cb = textBox.Bottom + m1 - y0;

        // 글자 후보: 바탕보다 어두운 픽셀 (어두운 바탕이면 밝은 픽셀) 중 바탕과 글자 상자 안 가장 짙은 색의 중간보다 짙은 것.
        // 밝은 쪽·어두운 쪽을 다 고르거나 문턱이 낮으면 흰 테두리 글자에서 흰 테두리·검은 획·옆의 회색 그림이 한 덩어리로 이어져
        // 글자 크기 덩어리가 안 나오고, 그러면 하나도 못 지운다 (2026-12-14 사용자 페이지: 포스터 위 「うふっう…」)
        var darkInk = bgL >= 128;
        var hist = new int[256]; var coreN = 0;
        for (var y = Math.Max(0, (int)ct); y < Math.Min(h, (int)Math.Ceiling(cb)); y++)
            for (var x = Math.Max(0, (int)cl); x < Math.Min(w, (int)Math.Ceiling(cr)); x++) { hist[(int)L(y * w + x)]++; coreN++; }
        double inkL = bgL;
        if (coreN > 0)
        {
            // 가장 짙은 2% (어두운 바탕이면 가장 밝은 2%)의 밝기
            var want = Math.Max(1, coreN / 50); var acc = 0;
            for (var k = 0; k < 256; k++)
            {
                var v = darkInk ? k : 255 - k;
                acc += hist[v];
                if (acc >= want) { inkL = v; break; }
            }
        }
        var thr = darkInk ? Math.Min(bgL - 25, (bgL + inkL) / 2) : Math.Max(bgL + 25, (bgL + inkL) / 2);
        bool IsInk(double lum, int d) => d > 60 && (darkInk ? lum < thr : lum > thr);
        var mark = new bool[n];
        for (var i = 0; i < n; i++) mark[i] = IsInk(L(i), D(i));
        var (label, comps) = Components(mark, w, h);

        var inShape = bubble is { } bb ? ShapeOf(bb, boxy) : null;
        // 영역 테두리에 닿은 덩어리가 영역 밖으로 이어지는지 (바로 바깥 픽셀도 바탕과 다른지).
        // 말풍선 밖 글자의 영역은 검출 상자에 여유를 둔 것이라, 글자는 테두리에 닿지 않는다. 닿아서 밖으로 이어지면 그림이다
        // (2026-12-14 사용자 페이지: 「衣装さん」 옆 소매의 영역 안쪽 조각이 글자 크기라 지워짐)
        var cont = new bool[comps.Count];
        void Probe(int i, int gx, int gy)
        {
            var l = label[i];
            if (l < 0 || cont[l] || gx < 0 || gy < 0 || gx >= img.W || gy >= img.H) return;
            var (B, G, R) = img.At(gx, gy);
            if (IsInk(0.299 * R + 0.587 * G + 0.114 * B,Math.Abs(R - bg.R) + Math.Abs(G - bg.G) + Math.Abs(B - bg.B))) cont[l] = true;
        }
        for (var x = 0; x < w; x++) { Probe(x, x0 + x, y0 - 1); Probe((h - 1) * w + x, x0 + x, y1); }
        for (var y = 0; y < h; y++) { Probe(y * w, x0 - 1, y0 + y); Probe(y * w + w - 1, x1, y0 + y); }

        // 덩어리마다 픽셀 수와 그중 글자 상자(+조금) 안에 든 수
        var tot = new int[comps.Count]; var inside = new int[comps.Count]; var inBubble = new int[comps.Count];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var l = label[y * w + x];
                if (l < 0) continue;
                tot[l]++;
                if (x >= cl && x <= cr && y >= ct && y <= cb) inside[l]++;
                if (inShape != null && inShape(x0 + x, y0 + y)) inBubble[l]++;
            }
        var erase = new bool[comps.Count]; var erased = 0;
        for (var c = 0; c < comps.Count; c++)
        {
            var k = comps[c];
            double spanW = k.MaxX - k.MinX, spanH = k.MaxY - k.MinY;
            // 영역 밖으로 길게 이어지는 것(말풍선·칸 테두리, 그림 선)은 남긴다. 말풍선 밖 글자면 짧아도 밖으로 이어지면 그림이다
            if (k.Edge && (spanW > charSize * 1.3 || spanH > charSize * 1.3 || (inShape == null && cont[c]))) continue;
            // 말풍선 안 글자: 영역 가장자리에 닿고 밖으로 이어지면 울퉁불퉁한 말풍선 테두리 조각이다 (글자는 영역 안에서 끝난다)
            // (2026-12-14 사용자 페이지: 테두리가 글자 상자 모서리 가까이 파고든 말풍선에서 테두리가 지워져 흰 틈이 남음)
            if (inShape != null && k.Edge && cont[c]) continue;
            var big = spanW > charSize * 2.2 || spanH > charSize * 2.2;
            var inCore = k.MaxX >= cl && k.MinX <= cr && k.MaxY >= ct && k.MinY <= cb;
            // 말풍선 밖 글자: 글자 상자에 걸쳐도 픽셀 대부분이 상자 밖이면 글자 옆에 닿은 그림(소매·화살표·머리카락)이다.
            // 상자 밖 덩어리로 본다. 지우면 그림에 흰 구멍이 난다 (2026-12-14 사용자 페이지: 「衣装さん」 옆 소매가 지워짐).
            // 말풍선 안은 글자뿐이라 상자에 걸친 것은 다 지운다 (모서리 글자가 남던 문제).
            if (inShape == null && inCore && inside[c] < tot[c] * 0.5) inCore = false;
            if (!inCore)
            {
                // 검출 상자 밖: 검출이 빠뜨린 말줄임표·느낌표·후리가나만. 말풍선 안이면 말풍선 안쪽에 있는 글자만 한 덩어리,
                // 말풍선 밖 글자면 주변이 그림이라 글자 하나 크기 이하만 지운다.
                if (big) continue;
                if (inShape != null ? !inShape(x0 + (k.MinX + k.MaxX) / 2.0, y0 + (k.MinY + k.MaxY) / 2.0)
                                    : spanW > charSize * 1.3 || spanH > charSize * 1.3) continue;
            }
            else if (big && inside[c] < tot[c] * 0.6) continue;
            erase[c] = true; erased++;
        }
        // 개발용: SCREENLENS_ERASEDEBUG=x,y 이면 그 점을 품은 글자 상자의 덩어리 판정을 파일로 남긴다
        if (Environment.GetEnvironmentVariable("SCREENLENS_ERASEDEBUG") is { Length: > 0 } dbg && dbg.Split(',') is [var dx, var dy]
            && textBox.Contains(double.Parse(dx), double.Parse(dy)))
            System.IO.File.WriteAllLines(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "screenlens_erase.txt"), comps.Select((k, c) =>
                $"#{c} x{x0 + k.MinX}-{x0 + k.MaxX} y{y0 + k.MinY}-{y0 + k.MaxY} edge={k.Edge} cont={cont[c]} tot={tot[c]} inside={inside[c]} inBubble={inBubble[c]} erase={erase[c]}")
                .Prepend($"region {x0},{y0} {w}x{h} core {cl + x0:F0}-{cr + x0:F0} {ct + y0:F0}-{cb + y0:F0} cs={charSize:F1} bg={bgL:F0} thr={thr:F0}"));
        // 톤(망점) 바탕: 글자 수에 비해 고른 덩어리가 지나치게 많으면 망점까지 골라진 것이다 (작은 글씨가 빽빽한 공지문도
        // 획이 많아 덩어리가 글자 수의 5~6배까지 나오니 그보다 훨씬 많을 때만). 획이라 하기엔 작은 점은 빼고 획만 지운다.
        var expected = Math.Max(1, textBox.Width * textBox.Height / (charSize * charSize));
        var noisy = erased > expected * 8 + 20;
        if (noisy)
            for (var c = 0; c < comps.Count; c++)
            {
                var k = comps[c];
                if (erase[c] && Math.Max(k.MaxX - k.MinX, k.MaxY - k.MinY) + 1 < charSize * 0.3 && tot[c] < charSize * charSize * 0.05)
                {
                    erase[c] = false; erased--;
                }
            }
        var em = new bool[n];
        for (var i = 0; i < n; i++) if (label[i] >= 0 && erase[label[i]]) em[i] = true;

        // 글자색: 지울 픽셀 중 바탕과 밝기가 크게 다른 것의 평균 (흰 테두리 글자에서 테두리는 빼고 글자 몸통만)
        double fr = 0, fgS = 0, fb = 0; var fn = 0;
        for (var i = 0; i < n; i++)
        {
            if (!em[i]) continue;
            var l = 0.299 * rs[i] + 0.587 * gs[i] + 0.114 * bs[i];
            if (bgL >= 128 ? l < bgL - 80 : l > bgL + 80) { fr += rs[i]; fgS += gs[i]; fb += bs[i]; fn++; }
        }
        var fg = fn > 0 ? Color.FromRgb((byte)(fr / fn), (byte)(fgS / fn), (byte)(fb / fn)) : Contrast(bg);
        if (Math.Abs(Luma(fg) - bgL) < 90) fg = Contrast(bg);
        // 글자 픽셀 평균은 가장자리의 흐린 픽셀까지 섞여 회색이 된다: 무채색이면 먹색/흰색으로 또렷하게 (색 글자는 그대로)
        if (Math.Max(fg.R, Math.Max(fg.G, fg.B)) - Math.Min(fg.R, Math.Min(fg.G, fg.B)) < 40)
            fg = Luma(fg) < bgL ? Ink : Colors.White;

        // 지울 자리: 고른 글자 획 + 가장자리의 흐린 픽셀.
        // 예전에는 바탕이 톤·그림이면 글자 칸 전체를 네모로 흐리게 덮었는데, 그림과 말풍선 테두리까지 네모로 뭉개졌다
        // (2026-12-14 사용자 요청: 일본어가 쓰인 부분만 지우고 원본은 건드리지 말 것). 이제는 어떤 바탕이든 글자 자리만 메운다.
        var mask = Dilate(em, w, h, Math.Clamp((int)Math.Round(charSize * 0.08), 1, 4));
        // 흰 테두리 글자(그림·톤 위 글자): 획 바로 둘레는 거의 흰색인데 그 바깥(그림·톤)은 희지 않으면 흰 테두리까지 글자로 보고 함께 메운다.
        // 테두리를 남기면 일본어 모양의 흰 자국이 남는다. 흰 종이 위 글자는 바로 둘레도 그 바깥도 희어서 해당 없다.
        var halo = false;
        if (darkInk && em.Any(v => v))
        {
            var near = Dilate(mask, w, h, Math.Clamp((int)Math.Round(charSize * 0.15), 2, 6));
            var far = Dilate(mask, w, h, Math.Clamp((int)Math.Round(charSize * 0.5), 4, 18));
            long rn = 0, rl = 0, fN = 0, fl = 0;
            for (var i = 0; i < n; i++)
            {
                if (mask[i] || (inShape != null && !inShape(x0 + i % w, y0 + i / w))) continue;
                if (near[i]) { rn++; if (L(i) >= 190) rl++; }
                else if (far[i]) { fN++; if (L(i) >= 190) fl++; }
            }
            if (rn > 0 && rl >= rn * 0.6 && fN > 0 && fl < fN * 0.6)
            {
                halo = true;
                var reach = Dilate(mask, w, h, Math.Clamp((int)Math.Round(charSize * 0.4), 3, 14));
                for (var i = 0; i < n; i++) if (reach[i] && L(i) >= 170) mask[i] = true;
                mask = Dilate(mask, w, h, 1);
            }
        }
        // 획 안에 갇힌 작은 빈자리(口 안쪽, 흰 테두리 덩어리 속 획)도 함께 메운다
        FillHoles(mask, w, h, charSize * charSize * 0.8);

        // 메우기. 지울 자리 바로 둘레가 거의 바탕색이면(흰 말풍선·민무늬 바탕) 바탕색으로 칠하고,
        // 톤·그림 위면 지울 자리만 둘레 색으로 부드럽게 메운다 (말풍선이면 말풍선 안쪽 색만 쓴다). 나머지는 원본 그대로.
        var band = Dilate(mask, w, h, Math.Clamp((int)Math.Round(charSize * 0.12), 2, 4));
        long bandN = 0, bandNear = 0;
        for (var i = 0; i < n; i++)
        {
            if (!band[i] || mask[i] || (inShape != null && !inShape(x0 + i % w, y0 + i / w))) continue;
            bandN++;
            if (D(i) <= 45) bandNear++;
        }
        var flat = bandN == 0 || bandNear >= bandN * 0.9;
        bool tiled = false, grain = false;
        var pr = new float[n]; var pg = new float[n]; var pb = new float[n];
        if (flat) { Array.Fill(pr, bg.R); Array.Fill(pg, bg.G); Array.Fill(pb, bg.B); }
        else
        {
            var wt = new float[n]; var known = 0;
            for (var i = 0; i < n; i++)
            {
                pr[i] = rs[i]; pg[i] = gs[i]; pb[i] = bs[i];
                if (!mask[i] && (inShape == null || inShape(x0 + i % w, y0 + i / w))) { wt[i] = 1; known++; }
            }
            if (known == 0) { Array.Fill(pr, bg.R); Array.Fill(pg, bg.G); Array.Fill(pb, bg.B); }
            else
            {
                var isKnown = new bool[n];
                for (var i = 0; i < n; i++) isKnown[i] = wt[i] > 0;
                PushPull(pr, pg, pb, wt, w, h);
                // 톤(망점)·빗금처럼 일정하게 반복되는 바탕: 반복 간격만큼 떨어진 원본 픽셀을 그대로 옮겨 와 무늬를 잇는다
                // (둘레 색 평균으로 메우면 무늬 속에 밋밋한 회색 얼룩이 남는다: 2026-12-14 사용자 페이지의 톤 말풍선·책 표지)
                var per = Period(L, isKnown, w, h);
                if (per == null) grain = AddGrain(rs, gs, bs, isKnown, mask, band, pr, pg, pb, w, h);
                else
                {
                    tiled = true;
                    for (var i = 0; i < n; i++)
                    {
                        if (!mask[i]) continue;
                        int x = i % w, y = i / w;
                        for (var k = 1; k <= 14; k++)
                        {
                            var found = -1;
                            foreach (var (ddx, ddy) in per)
                            {
                                int qx = x + ddx * k, qy = y + ddy * k;
                                if (qx < 0 || qy < 0 || qx >= w || qy >= h || !isKnown[qy * w + qx]) continue;
                                found = qy * w + qx; break;
                            }
                            if (found < 0) continue;
                            pr[i] = rs[found]; pg[i] = gs[found]; pb[i] = bs[found];
                            break;
                        }
                    }
                }
            }
        }

        var px = new byte[n * 4];
        double sr = 0, sg = 0, sb = 0; long masked = 0;
        for (var i = 0; i < n; i++)
        {
            if (!mask[i]) continue;
            px[i * 4] = (byte)Math.Clamp(pb[i], 0, 255); px[i * 4 + 1] = (byte)Math.Clamp(pg[i], 0, 255);
            px[i * 4 + 2] = (byte)Math.Clamp(pr[i], 0, 255); px[i * 4 + 3] = 255;
            sr += pr[i]; sg += pg[i]; sb += pb[i]; masked++;
        }
        var patch = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        patch.Freeze();
        var note = $"bg={bgL:F0}{(darkInk ? "" : " light-ink")} mask={masked * 100.0 / n:F0}% ring={(bandN == 0 ? 1 : (double)bandNear / bandN):F2} erase={erased}/{comps.Count} exp={expected:F0}"
                   + (noisy ? " tone" : "") + (halo ? " halo" : "") + (flat ? " flat" : tiled ? " tile" : grain ? " grain" : " fill");
        // 말풍선 안: 글자색 그대로, 테두리는 말풍선 바탕색(지우고 남은 점만 가리는 얇은 테두리)
        if (bubble != null) return new Erase(patch, new Rect(x0, y0, w, h), bg, fg, bg, note) { Mask = mask };
        // 말풍선 밖: 원문이 흰 테두리 글자였거나 메운 자리가 밝으면 검은 글자에 흰 테두리, 어두우면 흰 글자에 검은 테두리
        var fill = masked > 0 ? Color.FromRgb((byte)Math.Clamp(sr / masked, 0, 255), (byte)Math.Clamp(sg / masked, 0, 255), (byte)Math.Clamp(sb / masked, 0, 255)) : bg;
        var light = halo || Luma(fill) >= 110;
        return new Erase(patch, new Rect(x0, y0, w, h), fill, light ? Ink : Colors.White, light ? Colors.White : Ink, note) { Mask = mask };
    }

    /// <summary>개발용: MeasureInterior가 마지막으로 null을 돌려준 이유 (같은 스레드).</summary>
    [ThreadStatic] public static string? InteriorFail;

    /// <summary>
    /// 말풍선의 실제 안쪽 모양을 이미지에서 잰다. 글자 한가운데의 세로선에서 픽셀 줄마다 왼쪽·오른쪽으로, 테두리 선(바탕과 많이 다른 픽셀)에
    /// 닿을 때까지 나아가 그 줄의 안쪽 폭을 잰다. 검출 상자 밖으로는 나가지 않는다: 만화는 말풍선이 칸 사이 흰 여백과 이어져 테두리가
    /// 끊긴 경우가 많아서, 이어진 바탕을 채워 나가는 방식은 바깥으로 샌다. 지운 글자 픽셀(mask, maskBox 안)과 작은 잔점은 바탕으로 본다.
    /// 검출 상자에 맞춘 타원은 실제 말풍선과 어긋날 때가 많다 (울퉁불퉁한 말풍선을 겹친 두 상자로 잡거나, 꼬리까지 상자에 넣거나):
    /// 2026-12-14 사용자 페이지에서 글자가 말풍선 테두리에 닿거나 밖으로 나갔다.
    /// 돌려주는 것: 식자 상자와, 상자 위에서부터 픽셀 줄마다 쓸 수 있는 가로 구간 [L, R) (상자 왼쪽 기준, 테두리와 띄울 여백을 뺀).
    /// 안쪽을 제대로 못 재면(가운데가 막힘, 너무 작음) null: 그럴 땐 상자에 맞춘 타원으로 본다.
    /// </summary>
    public static (Rect Box, (double L, double R)[] Rows)? MeasureInterior(PixelBuffer img, Rect bubble, Rect text, Color bg, bool[]? mask, Rect maskBox, double charSize)
    {
        var r = bubble; r.Inflate(2, 2);
        r.Intersect(new Rect(0, 0, img.W, img.H));
        if (r.IsEmpty) { InteriorFail = "empty"; return null; }
        int x0 = (int)Math.Floor(r.Left), y0 = (int)Math.Floor(r.Top);
        int x1 = Math.Min(img.W, (int)Math.Ceiling(r.Right)), y1 = Math.Min(img.H, (int)Math.Ceiling(r.Bottom));
        int w = x1 - x0, h = y1 - y0, n = w * h;
        if (w < 12 || h < 12) { InteriorFail = "tiny box"; return null; }
        int mx = (int)Math.Round(maskBox.X), my = (int)Math.Round(maskBox.Y), mw = (int)Math.Round(maskBox.Width), mh = (int)Math.Round(maskBox.Height);
        if (mask != null && mask.Length != mw * mh) mask = null;
        var wall = new bool[n];
        // 바탕과의 차이 (지운 글자 자리는 바탕)
        var d = new int[n];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                int gx = x0 + x, gy = y0 + y, u = gx - mx, v = gy - my;
                if (mask != null && u >= 0 && v >= 0 && u < mw && v < mh && mask[v * mw + u]) continue; // 지운 글자 자리
                var (B, G, R) = img.At(gx, gy);
                d[y * w + x] = Math.Abs(R - bg.R) + Math.Abs(G - bg.G) + Math.Abs(B - bg.B);
            }
        // 원문 글자가 있던 자리는 말풍선 안이 확실하다: 거기서 회색 톤이 넓게 깔린 곳은 아주 진한 선만 벽으로 본다.
        // 말풍선 안 톤(구름 말풍선 한쪽의 그러데이션 등)을 벽으로 보면 안쪽이 반쪽만 잡혀 글자가 아주 작아졌다 (2026-12-14 사용자 페이지).
        // 흰 바탕의 가는 선(흐린 테두리, 육각 틀)은 둘레 평균이 낮아 그대로 벽: 거기까지 풀면 글자가 테두리를 넘었다
        var tm = charSize * 0.15;
        int tx0 = (int)Math.Floor(text.Left - tm) - x0, tx1 = (int)Math.Ceiling(text.Right + tm) - x0;
        int ty0 = (int)Math.Floor(text.Top - tm) - y0, ty1 = (int)Math.Ceiling(text.Bottom + tm) - y0;
        // 톤 = 둘레(9x9)의 대부분이 바탕보다 어두운 곳. 가는 선은 겹선이라도 둘레의 절반쯤만 덮는다
        var cnt = new int[(w + 1) * (h + 1)];
        for (var y = 0; y < h; y++)
            for (int x = 0, row = 0; x < w; x++)
            {
                if (d[y * w + x] > 45) row++;
                cnt[(y + 1) * (w + 1) + x + 1] = cnt[y * (w + 1) + x + 1] + row;
            }
        const int TR = 4;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var dv = d[y * w + x];
                if (dv <= 180) continue;
                if (dv <= 450 && x >= tx0 && x < tx1 && y >= ty0 && y < ty1)
                {
                    int ax = Math.Max(0, x - TR), ay = Math.Max(0, y - TR), bx = Math.Min(w, x + TR + 1), by = Math.Min(h, y + TR + 1);
                    var c = cnt[by * (w + 1) + bx] - cnt[ay * (w + 1) + bx] - cnt[by * (w + 1) + ax] + cnt[ay * (w + 1) + ax];
                    if (c >= 0.75 * (bx - ax) * (by - ay)) continue; // 톤
                }
                wall[y * w + x] = true;
            }
        // 작은 잔점(못 지운 글자 조각, 후리가나, 톤 점)은 벽이 아니다: 상자 가장자리에 안 닿고 글자 하나보다 작은 덩어리
        var (label, comps) = Components(wall, w, h);
        var size = new int[comps.Count];
        foreach (var l in label) if (l >= 0) size[l]++;
        for (var i = 0; i < n; i++)
        {
            var l = label[i];
            if (l < 0) continue;
            var k = comps[l];
            if (!k.Edge && size[l] < charSize * charSize * 0.6 && k.MaxX - k.MinX < charSize * 1.6 && k.MaxY - k.MinY < charSize * 1.6) wall[i] = false;
        }
        // 흐린 테두리 선의 한 픽셀 틈으로 빠져나가지 않게 벽을 한 픽셀 두껍게
        wall = Dilate(wall, w, h, 1);

        // 글자 한가운데 세로선에서 위아래로 벽에 닿기 전까지가 말풍선 안쪽의 높이
        int sx = Math.Clamp((int)Math.Round((text.Left + text.Right) / 2) - x0, 0, w - 1);
        int sy = Math.Clamp((int)Math.Round((text.Top + text.Bottom) / 2) - y0, 0, h - 1);
        if (wall[sy * w + sx]) { InteriorFail = "center blocked"; return null; }
        int top = sy, bottom = sy;
        while (top > 0 && !wall[(top - 1) * w + sx]) top--;
        while (bottom < h - 1 && !wall[(bottom + 1) * w + sx]) bottom++;
        if (bottom - top + 1 < text.Height * 0.6) { InteriorFail = $"blocked {bottom - top + 1}/{text.Height:F0}"; return null; }
        // 줄마다 그 세로선에서 좌우로 벽까지 (벽 바로 안쪽 픽셀까지가 안쪽)
        var lo = new int[h]; var hi = new int[h];
        for (var y = top; y <= bottom; y++)
        {
            int a = sx, b = sx;
            while (a > 0 && !wall[y * w + a - 1]) a--;
            while (b < w - 1 && !wall[y * w + b + 1]) b++;
            lo[y] = a; hi[y] = b + 1;
        }

        // 테두리에서 pad 이상 떨어진 자리만 쓴다: 위아래 pad 줄 안에서 가장 안쪽인 왼쪽·오른쪽 끝에서 pad씩 더 들인다
        // (네모 칸의 위아래 변에도 붙지 않게). 예전 타원 방식도 테두리에서 3~5픽셀쯤 띄웠다: 더 띄우면 글자가 작아진다
        var pad = (int)Math.Ceiling(Math.Max(2, charSize * 0.1));
        var left = new double[h]; var right = new double[h]; double maxW = 0;
        for (var y = 0; y < h; y++)
        {
            double l = double.MinValue, rr = double.MaxValue;
            for (var t = y - pad; t <= y + pad; t++)
            {
                if (t < top || t > bottom) { l = 0; rr = 0; break; }
                l = Math.Max(l, lo[t]); rr = Math.Min(rr, hi[t]);
            }
            left[y] = l + pad; right[y] = Math.Max(left[y], rr - pad);
            maxW = Math.Max(maxW, right[y] - left[y]);
        }
        // 개발용: SCREENLENS_INNERDEBUG=x,y 이면 그 점을 품은 말풍선의 벽(검정)·쓸 자리(자홍)를 %TEMP%\screenlens_inner.png로
        if (Environment.GetEnvironmentVariable("SCREENLENS_INNERDEBUG") is { } dbg && dbg.Split(',') is [var sxs, var sys]
            && int.TryParse(sxs, out var dx) && int.TryParse(sys, out var dy) && bubble.Contains(dx, dy))
        {
            var px = new byte[n * 4];
            for (var i = 0; i < n; i++)
            {
                int x = i % w, y = i / w;
                var (B, G, R) = img.At(x0 + x, y0 + y);
                var use = x >= left[y] && x < right[y];
                (px[i * 4], px[i * 4 + 1], px[i * 4 + 2], px[i * 4 + 3]) = use ? ((byte)255, (byte)0, (byte)255, (byte)255)
                    : wall[i] ? ((byte)0, (byte)0, (byte)0, (byte)255) : (B, G, R, (byte)255);
            }
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4)));
            using var fs = System.IO.File.Create(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "screenlens_inner.png"));
            enc.Save(fs);
            System.IO.File.WriteAllLines(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "screenlens_inner.txt"),
                new[] { $"box {x0},{y0} {w}x{h} text {text} sx={sx} sy={sy} top={top} bottom={bottom} pad={pad} bg={bg}" }
                .Concat(Enumerable.Range(0, h).Select(y => $"{y}: lo={lo[y]} hi={hi[y]} use={left[y]:F0}..{right[y]:F0} "
                    + new string(Enumerable.Range(0, w).Select(x => wall[y * w + x] ? '#' : label[y * w + x] >= 0 ? '+' : '.').ToArray()))));
        }
        if (maxW < charSize) { InteriorFail = $"narrow {maxW:F0}"; return null; }
        // 글자 줄들에서 잰 안쪽 폭이 글자 상자 폭의 절반도 안 되면 잘못 잰 것 (톤 점이 이어져 벽이 됨 등).
        // 말풍선 상자 넓이와 비교하면 안 된다: 아래쪽이 홀쭉한 말풍선처럼 실제로 상자보다 많이 작은 말풍선이 있다 (2026-12-14 사용자 페이지)
        int ta = Math.Max(top, (int)Math.Floor(text.Top) - y0), tb = Math.Min(bottom, (int)Math.Ceiling(text.Bottom) - y0 - 1);
        double runSum = 0; var runN = 0;
        for (var y = ta; y <= tb; y++) { runSum += hi[y] - lo[y]; runN++; }
        if (runN == 0 || runSum / runN < text.Width * 0.5) { InteriorFail = $"small {(runN == 0 ? 0 : runSum / runN):F0}/{text.Width:F0}"; return null; }
        // 위아래 끝의 아주 좁은 줄(꼬리, 뾰족한 끝)은 뺀다: 글줄이 못 들어간다
        var minW = Math.Max(charSize * 0.8, maxW * 0.2);
        top = 0; bottom = h - 1;
        while (top < h && right[top] - left[top] < minW) top++;
        while (bottom > top && right[bottom] - left[bottom] < minW) bottom--;
        if (bottom - top + 1 < charSize) { InteriorFail = $"short {bottom - top + 1}"; return null; }
        double minL = double.MaxValue, maxR = 0;
        for (var y = top; y <= bottom; y++)
            if (right[y] > left[y]) { minL = Math.Min(minL, left[y]); maxR = Math.Max(maxR, right[y]); }
        var rows = new (double L, double R)[bottom - top + 1];
        for (var k = 0; k < rows.Length; k++)
            rows[k] = right[top + k] > left[top + k] ? (left[top + k] - minL, right[top + k] - minL) : (0, 0);
        return (new Rect(x0 + minL, y0 + top, maxR - minL, rows.Length), rows);
    }

    /// <summary>
    /// 두 글자 상자 사이가 테두리 선을 넘지 않고 바탕으로 이어지는지 (같은 말풍선 안의 두 열인지).
    /// 겹쳐 그린 두 말풍선은 앞 말풍선의 테두리가 가로막아 이어지지 않는다.
    /// </summary>
    public static bool Connected(PixelBuffer img, Rect a, Rect b)
    {
        var r = Rect.Union(a, b);
        var m = Math.Max(6, Math.Min(r.Width, r.Height) * 0.1);
        r.Inflate(m, m);
        r.Intersect(new Rect(0, 0, img.W, img.H));
        if (r.IsEmpty) return true;
        int x0 = (int)Math.Floor(r.Left), y0 = (int)Math.Floor(r.Top);
        int x1 = Math.Min(img.W, (int)Math.Ceiling(r.Right)), y1 = Math.Min(img.H, (int)Math.Ceiling(r.Bottom));
        int w = x1 - x0, h = y1 - y0, n = w * h;
        if (w < 2 || h < 2) return true;
        // 바탕색: a 안 픽셀의 중앙값 (글자 획은 일부라서 중앙값은 바탕)
        var bg = MedianColor(img, (int)a.Left, (int)a.Top, (int)Math.Ceiling(a.Right) - 1, (int)Math.Ceiling(a.Bottom) - 1);
        var wall = new bool[n];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var (B, G, R) = img.At(x0 + x, y0 + y);
                wall[y * w + x] = Math.Abs(R - bg.R) + Math.Abs(G - bg.G) + Math.Abs(B - bg.B) > 120;
            }
        // 한 점만 닿아도 이어졌다고 보면, 글자 상자 모서리가 옆 말풍선이나 바깥 여백에 걸칠 때 다른 말풍선끼리 합쳐진다.
        // 그래서 두 상자 모두 바탕의 절반 이상이 한 덩어리에 들어 있을 때만 이어진 것으로 본다
        // (저장한 59쪽의 후보 81쌍: 같은 말풍선은 0.87 이상, 다른 말풍선은 0.05 이하).
        bool In(Rect q, int i) { int x = x0 + i % w, y = y0 + i / w; return x >= q.Left && x < q.Right && y >= q.Top && y < q.Bottom; }
        int openA = 0, openB = 0;
        for (var i = 0; i < n; i++)
            if (!wall[i]) { if (In(a, i)) openA++; if (In(b, i)) openB++; }
        if (openA == 0 || openB == 0) return false;
        var seen = new bool[n]; var queue = new Queue<int>();
        for (var start = 0; start < n; start++)
        {
            if (wall[start] || seen[start] || !In(a, start)) continue;
            int inA = 0, inB = 0;
            seen[start] = true; queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var i = queue.Dequeue(); int x = i % w, y = i / w;
                if (In(a, i)) inA++;
                if (In(b, i)) inB++;
                if (x > 0 && !wall[i - 1] && !seen[i - 1]) { seen[i - 1] = true; queue.Enqueue(i - 1); }
                if (x < w - 1 && !wall[i + 1] && !seen[i + 1]) { seen[i + 1] = true; queue.Enqueue(i + 1); }
                if (y > 0 && !wall[i - w] && !seen[i - w]) { seen[i - w] = true; queue.Enqueue(i - w); }
                if (y < h - 1 && !wall[i + w] && !seen[i + w]) { seen[i + w] = true; queue.Enqueue(i + w); }
            }
            if (inA * 2 >= openA) return inB * 2 >= openB; // a의 바탕이 든 가장 큰 덩어리
        }
        return false;
    }

    /// <summary>
    /// 반복은 아니지만 자글자글한 바탕(모래 톤, 연필 결): 부드럽게 메운 색(pr/pg/pb)에, 지울 자리 둘레(band)의 아는 픽셀이
    /// 주변 평균에서 벗어난 만큼(결)을 섞어 넣는다. 결이 거의 없으면(밋밋한 바탕) 아무것도 안 하고 false.
    /// 선 같은 큰 벗어남은 잘라서 넣는다 (그림 선 조각이 점점이 박히지 않게).
    /// </summary>
    private static bool AddGrain(byte[] rs, byte[] gs, byte[] bs, bool[] known, bool[] mask, bool[] band,
                                 float[] pr, float[] pg, float[] pb, int w, int h)
    {
        const int r = 3;
        var n = w * h;
        // 아는 픽셀만의 이동 평균 (적분 영상)
        var sR = new double[(w + 1) * (h + 1)]; var sG = new double[sR.Length]; var sB = new double[sR.Length]; var sC = new double[sR.Length];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x; var k = known[i] ? 1 : 0; var o = (y + 1) * (w + 1) + x + 1;
                sR[o] = sR[o - 1] + sR[o - w - 1] - sR[o - w - 2] + rs[i] * k;
                sG[o] = sG[o - 1] + sG[o - w - 1] - sG[o - w - 2] + gs[i] * k;
                sB[o] = sB[o - 1] + sB[o - w - 1] - sB[o - w - 2] + bs[i] * k;
                sC[o] = sC[o - 1] + sC[o - w - 1] - sC[o - w - 2] + k;
            }
        double Box(double[] s, int x, int y)
        {
            int xa = Math.Max(0, x - r), ya = Math.Max(0, y - r), xb = Math.Min(w, x + r + 1), yb = Math.Min(h, y + r + 1);
            return s[yb * (w + 1) + xb] - s[ya * (w + 1) + xb] - s[yb * (w + 1) + xa] + s[ya * (w + 1) + xa];
        }
        var src = new List<(float R, float G, float B)>();
        var mags = new List<double>();
        for (var i = 0; i < n; i++)
        {
            if (!band[i] || mask[i] || !known[i]) continue;
            int x = i % w, y = i / w;
            var c = Box(sC, x, y);
            if (c < 8) continue;
            float dr = (float)(rs[i] - Box(sR, x, y) / c), dg = (float)(gs[i] - Box(sG, x, y) / c), db = (float)(bs[i] - Box(sB, x, y) / c);
            src.Add((dr, dg, db));
            mags.Add(Math.Abs(0.299 * dr + 0.587 * dg + 0.114 * db));
        }
        if (src.Count < 30) return false;
        mags.Sort();
        var typical = mags[mags.Count / 2];
        if (typical < 5) return false; // 밋밋한 바탕
        var cap = (float)(typical * 3);
        var seed = 12345u;
        for (var i = 0; i < n; i++)
        {
            if (!mask[i]) continue;
            seed = seed * 1664525u + 1013904223u;
            var (dr, dg, db) = src[(int)(seed >> 8) % src.Count];
            pr[i] += Math.Clamp(dr, -cap, cap); pg[i] += Math.Clamp(dg, -cap, cap); pb[i] += Math.Clamp(db, -cap, cap);
        }
        return true;
    }

    /// <summary>
    /// 바탕이 일정한 간격으로 반복되는 무늬(톤 망점, 빗금)인지 보고, 그렇다면 반복 간격(옮겨 올 방향) 네 개(±두 방향)를 돌려준다.
    /// 아는 픽셀끼리 (dx, dy)만큼 떨어진 쌍의 밝기 차 평균이, 다른 간격들의 중앙값보다 훨씬 작은 간격을 찾는다.
    /// 무늬가 없거나(밋밋함) 반복이 아니면(그림) null.
    /// </summary>
    private static (int, int)[]? Period(Func<int, double> lum, bool[] known, int w, int h)
    {
        const int R = 12;
        var score = new Dictionary<(int, int), double>();
        for (var dy = 0; dy <= R; dy++)
            for (var dx = -R; dx <= R; dx++)
            {
                if (dy == 0 && dx <= 0) continue;          // 반대 방향은 같은 값
                if (Math.Max(Math.Abs(dx), dy) < 2) continue; // 바로 옆 픽셀은 어떤 그림이든 비슷하다
                double sum = 0; var cnt = 0;
                for (var y = 0; y + dy < h; y += 2)
                    for (var x = Math.Max(0, -dx); x < w && x + dx < w; x += 2)
                    {
                        var i = y * w + x; var j = (y + dy) * w + x + dx;
                        if (!known[i] || !known[j]) continue;
                        sum += Math.Abs(lum(i) - lum(j)); cnt++;
                    }
                if (cnt >= 200) score[(dx, dy)] = sum / cnt;
            }
        if (score.Count < 20) return null;
        var sorted = score.Values.Order().ToList();
        var median = sorted[sorted.Count / 2];
        if (median < 8) return null; // 밋밋한 바탕: 평균으로 메워도 티가 안 난다
        var best = score.MinBy(kv => kv.Value);
        if (best.Value > median * 0.4) return null;
        // 두 번째 방향: 첫 방향과 나란하지 않은 것 중 가장 작은 것 (빗금처럼 한 방향만 반복이면 첫 방향만)
        var (ax, ay) = best.Key;
        var second = score.Where(kv => Math.Abs(kv.Key.Item1 * ay - kv.Key.Item2 * ax) >= Math.Max(Math.Abs(ax), ay) * 2)
                          .OrderBy(kv => kv.Value).FirstOrDefault();
        return second.Value > 0 && second.Value <= median * 0.4
            ? [(ax, ay), (-ax, -ay), second.Key, (-second.Key.Item1, -second.Key.Item2)]
            : [(ax, ay), (-ax, -ay)];
    }

    /// <summary>표시된 자리에 둘러싸여 영역 가장자리에서 닿을 수 없는 빈자리 중 maxArea 이하인 것을 표시한다 (글자 획 안쪽).</summary>
    private static void FillHoles(bool[] m, int w, int h, double maxArea)
    {
        var seen = new bool[m.Length]; var st = new Stack<int>();
        void Seed(int i) { if (!m[i] && !seen[i]) { seen[i] = true; st.Push(i); } }
        void Flood(List<int>? into)
        {
            while (st.Count > 0)
            {
                var i = st.Pop(); into?.Add(i);
                int x = i % w, y = i / w;
                if (x > 0) Seed(i - 1);
                if (x < w - 1) Seed(i + 1);
                if (y > 0) Seed(i - w);
                if (y < h - 1) Seed(i + w);
            }
        }
        for (var x = 0; x < w; x++) { Seed(x); Seed((h - 1) * w + x); }
        for (var y = 0; y < h; y++) { Seed(y * w); Seed(y * w + w - 1); }
        Flood(null);
        var hole = new List<int>();
        for (var s = 0; s < m.Length; s++)
        {
            if (m[s] || seen[s]) continue;
            hole.Clear(); Seed(s); Flood(hole);
            if (hole.Count <= maxArea) foreach (var i in hole) m[i] = true;
        }
    }

    /// <summary>
    /// 구멍(가중치 0) 자리를 둘레 색으로 부드럽게 채운다: 해상도를 반씩 줄이며 아는 색만 평균 내고,
    /// 다시 키우면서 모르는 자리를 굵은 단계의 색으로 메운다 (push-pull).
    /// </summary>
    private static void PushPull(float[] r, float[] g, float[] b, float[] wt, int w, int h)
    {
        if (w <= 1 && h <= 1) return;
        int w2 = (w + 1) / 2, h2 = (h + 1) / 2;
        var r2 = new float[w2 * h2]; var g2 = new float[w2 * h2]; var b2 = new float[w2 * h2]; var wt2 = new float[w2 * h2];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x; var a = wt[i];
                if (a <= 0) continue;
                var j = y / 2 * w2 + x / 2;
                r2[j] += r[i] * a; g2[j] += g[i] * a; b2[j] += b[i] * a; wt2[j] += a;
            }
        for (var j = 0; j < wt2.Length; j++)
            if (wt2[j] > 0) { r2[j] /= wt2[j]; g2[j] /= wt2[j]; b2[j] /= wt2[j]; wt2[j] = Math.Min(1, wt2[j]); }
        PushPull(r2, g2, b2, wt2, w2, h2);
        for (var y = 0; y < h; y++)
        {
            var fy = Math.Clamp((y + 0.5) / 2 - 0.5, 0, h2 - 1);
            int iy = (int)fy, jy = Math.Min(iy + 1, h2 - 1); var ty = fy - iy;
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x; var a = wt[i];
                if (a >= 1) continue;
                var fx = Math.Clamp((x + 0.5) / 2 - 0.5, 0, w2 - 1);
                int ix = (int)fx, jx = Math.Min(ix + 1, w2 - 1); var tx = fx - ix;
                int p00 = iy * w2 + ix, p01 = iy * w2 + jx, p10 = jy * w2 + ix, p11 = jy * w2 + jx;
                float Bl(float[] v) => (float)((v[p00] * (1 - tx) + v[p01] * tx) * (1 - ty) + (v[p10] * (1 - tx) + v[p11] * tx) * ty);
                r[i] = a * r[i] + (1 - a) * Bl(r2); g[i] = a * g[i] + (1 - a) * Bl(g2); b[i] = a * b[i] + (1 - a) * Bl(b2);
                wt[i] = 1;
            }
        }
    }

    /// <summary>말풍선 안쪽인지 (화면 좌표). 네모난 해설 칸은 사각형, 그 밖은 타원으로 본다.</summary>
    private static Func<double, double, bool> ShapeOf(Rect bb, bool boxy)
    {
        double cx = bb.X + bb.Width / 2, cy = bb.Y + bb.Height / 2;
        if (boxy)
        {
            // 둥근 네모: 지수 6 초타원 (모서리 끝만 조금 깎인 사각형)
            double qx = Math.Max(1, bb.Width / 2 - Math.Max(3, bb.Width * 0.03)), qy = Math.Max(1, bb.Height / 2 - Math.Max(3, bb.Height * 0.03));
            return (x, y) => Math.Pow(Math.Abs(x - cx) / qx, 6) + Math.Pow(Math.Abs(y - cy) / qy, 6) <= 1;
        }
        double rx = Math.Max(1, bb.Width / 2 - Math.Max(4, bb.Width * 0.04)), ry = Math.Max(1, bb.Height / 2 - Math.Max(4, bb.Height * 0.04));
        return (x, y) => { double ex = (x - cx) / rx, ey = (y - cy) / ry; return ex * ex + ey * ey <= 1.1; };
    }

    /// <summary>
    /// 말풍선이 네모난 해설 칸인지. 네 변 중 셋 이상을 따라 테두리 선이 거의 끝까지 이어지고 (타원은 변 가운데에서만 상자에 닿는다),
    /// 네 모서리 안쪽 중 둘 이상이 칸 안쪽 바탕색이면 네모로 본다 (타원 말풍선의 모서리 쪽은 말풍선 밖이다).
    /// </summary>
    public static bool IsBoxy(PixelBuffer img, Rect bb)
    {
        int L = (int)Math.Round(bb.Left), T = (int)Math.Round(bb.Top), R = (int)Math.Round(bb.Right) - 1, B = (int)Math.Round(bb.Bottom) - 1;
        int W = R - L + 1, H = B - T + 1;
        if (W < 24 || H < 24) return false;
        var bg = MedianColor(img, L + W * 3 / 10, T + H * 3 / 10, L + W * 7 / 10, T + H * 7 / 10);
        int D(int x, int y)
        {
            var (b0, g0, r0) = img.At(Math.Clamp(x, 0, img.W - 1), Math.Clamp(y, 0, img.H - 1));
            return Math.Abs(r0 - bg.R) + Math.Abs(g0 - bg.G) + Math.Abs(b0 - bg.B);
        }
        bool Dark(int xa, int ya, int xb, int yb)
        {
            for (var y = ya; y <= yb; y++)
                for (var x = xa; x <= xb; x++)
                    if (D(x, y) > 150) return true;
            return false;
        }
        double Frac(int a0, int a1, Func<int, bool> hit)
        {
            int c = 0, t = 0;
            for (var a = a0; a <= a1; a++) { t++; if (hit(a)) c++; }
            return t == 0 ? 0 : (double)c / t;
        }
        int dy = Math.Clamp((int)(H * 0.08), 3, 14), dx = Math.Clamp((int)(W * 0.08), 3, 14);
        int xs = L + W * 12 / 100, xe = R - W * 12 / 100, ys = T + H * 12 / 100, ye = B - H * 12 / 100;
        var sides = 0;
        if (Frac(xs, xe, x => Dark(x, T - 2, x, T + dy)) >= 0.85) sides++;
        if (Frac(xs, xe, x => Dark(x, B - dy, x, B + 2)) >= 0.85) sides++;
        if (Frac(ys, ye, y => Dark(L - 2, y, L + dx, y)) >= 0.85) sides++;
        if (Frac(ys, ye, y => Dark(R - dx, y, R + 2, y)) >= 0.85) sides++;
        if (sides < 3) return false;
        var s = Math.Max(2, Math.Min(W, H) / 25);
        var corners = 0;
        foreach (var (px, py) in new[] { (L + W / 10, T + H / 10), (R - W / 10, T + H / 10), (L + W / 10, B - H / 10), (R - W / 10, B - H / 10) })
        {
            int ok = 0, all = 0;
            for (var y = py - s; y <= py + s; y++)
                for (var x = px - s; x <= px + s; x++) { all++; if (D(x, y) <= 60) ok++; }
            if (ok >= all * 0.6) corners++;
        }
        return corners >= 2;
    }

    private static Color MedianColor(PixelBuffer img, int xa, int ya, int xb, int yb)
    {
        xa = Math.Clamp(xa, 0, img.W - 1); xb = Math.Clamp(xb, xa, img.W - 1);
        ya = Math.Clamp(ya, 0, img.H - 1); yb = Math.Clamp(yb, ya, img.H - 1);
        var cnt = (xb - xa + 1) * (yb - ya + 1);
        var rs = new byte[cnt]; var gs = new byte[cnt]; var bs = new byte[cnt]; var k = 0;
        for (var y = ya; y <= yb; y++)
            for (var x = xa; x <= xb; x++) { var (B, G, R) = img.At(x, y); rs[k] = R; gs[k] = G; bs[k] = B; k++; }
        return Color.FromRgb(Median(rs), Median(gs), Median(bs));
    }

    public const double LineGap = 1.18;

    /// <summary>
    /// 번역 글자 크기 = 원문 글자 크기 × 이 값. 일본어 세로쓰기 글자를 같은 크기의 한글 가로쓰기로 바꾸면 훨씬 커 보이고
    /// 말풍선을 꽉 채워 답답했다 (2026-12-16 사용자: "말풍선을 가득 채우기보다 가독성"). 한국어 번역판 식자처럼 원문보다 조금 작게.
    /// </summary>
    public const double ReadScale = 0.8;
    /// <summary>말풍선 글은 안쪽 영역을 가로·세로로 이만큼만(가운데 기준) 쓴다. 둘레에 여백이 남고 글 덩어리가 말풍선 모양을 따른다.</summary>
    public const double Inner = 0.78;
    /// <summary>여백 때문에 이 크기(픽셀)보다 작아지면 여백을 포기하고 안쪽 전체에 맞춘다 (작은 말풍선).</summary>
    public const double ReadableMin = 16;

    /// <summary>안쪽 영역을 가운데 기준으로 Inner만큼 좁힌다. rows는 길이(높이)를 그대로 두고 위아래 띠는 비우고, 줄마다 구간을 좁힌다
    /// (그래서 결과 좌표를 옮길 필요가 없다).</summary>
    private static (double W, double H, (double L, double R)[]? Rows) Shrink(double w, double h, (double L, double R)[]? rows)
    {
        if (rows == null) return (w * Inner, h * Inner, null);
        var n = rows.Length; var cut = n * (1 - Inner) / 2;
        var r2 = new (double L, double R)[n];
        for (var y = 0; y < n; y++)
        {
            if (y < cut || y >= n - cut) { r2[y] = (0, 0); continue; }
            var (l, r) = rows[y]; var c = (l + r) / 2; var half = Math.Max(0, r - l) * Inner / 2;
            r2[y] = (c - half, c + half);
        }
        return (w, h, r2);
    }

    /// <summary>
    /// 말풍선(shape &gt; 0 또는 rows)은 먼저 좁힌 안쪽에 맞춰 여백을 남기고, 그러면 ReadableMin보다 작아질 때만 안쪽 전체에 맞춘다
    /// (그때도 ReadableMin까지만 키운다). 말풍선 밖 글(사각형)은 원래 글자 상자 그대로.
    /// </summary>
    public static Placed Fit(string text, double areaW, double areaH, double shape, double maxSize, (double L, double R)[]? rows = null)
    {
        maxSize = Math.Clamp(maxSize, 8, 72);
        if (shape <= 0 && rows == null) return FitIn(text, areaW, areaH, shape, maxSize, rows);
        var (w2, h2, r2) = Shrink(areaW, areaH, rows);
        var inner = FitIn(text, w2, h2, shape, maxSize, r2);
        var floor = Math.Min(maxSize, ReadableMin);
        if (inner.Size >= floor) return inner;
        return FitIn(text, areaW, areaH, shape, floor, rows);
    }

    /// <summary>
    /// 영역 안에 들어가는 가장 큰 글자 크기(maxSize 이하)와 줄바꿈을 찾는다.
    /// shape &gt; 0이면 영역을 초타원(|x|^p + |y|^p ≤ 1, p = shape)으로 보고, 각 줄이 그 높이에서의 폭 안에 들어가는지 확인한다
    /// (가운데 줄은 길게, 위아래 줄은 짧게 — 사람이 말풍선에 식자하는 모양). 말풍선은 3, 둥근 네모 칸은 6, 0은 사각형.
    /// 줄은 어절(띄어쓰기) 단위로, 길이가 고르게 나눈다 (마지막 줄에 한 어절만 덩그러니 남지 않게).
    /// 어절은 자르면 글자가 훨씬 커질 때만, 그것도 「감사/합니다」「친구/예요」처럼 말이 나뉘는 자리에서 두 글자 이상씩만 자른다
    /// (2026-12-14 사용자 페이지: 「감사합니 / 다」「1500 / 엔이 / 에요」「너무 / 에로 / 틱해 / 요!」가 어색함).
    /// 어떤 경우에도 영역 밖으로 나가지 않는다.
    /// rows가 있으면(말풍선 안쪽을 이미지에서 잰 것, MeasureInterior) shape 대신 그것을 쓴다: rows[y] = 영역 위에서 y번째 픽셀 줄에서
    /// 쓸 수 있는 가로 구간. 그때는 글 덩어리를 세로로 옮겨 볼 수 있고(아래가 홀쭉한 말풍선은 넓은 쪽에), 줄마다 가로 자리도 정해 준다.
    /// </summary>
    private static Placed FitIn(string text, double areaW, double areaH, double shape, double maxSize, (double L, double R)[]? rows)
    {
        Placed? Best(int level, double floor)
        {
            var atoms = Atoms(text, level);
            for (var size = maxSize; size >= floor; size -= 0.5)
                if (Layout(atoms, areaW, areaH, shape, size, rows) is { } ok) return new Placed(ok.Text, size) { Top = ok.Top, Centers = ok.Centers };
            return null;
        }
        // 1) 띄어쓰기·괄호 자리에서만 2) 말이 나뉘는 자리(조사·어미 앞)까지: 글자가 조금(15%)이라도 커지면
        // 3) 아무 자리(두 글자 이상씩)까지: 글자가 훨씬(50%) 커질 때만
        var best = Best(0, 7);
        if (best is { } b0 && b0.Size >= maxSize * 0.8) return b0;
        if (Best(1, best is { } b1 ? b1.Size * 1.15 : 7) is { } natural)
        {
            if (natural.Size >= maxSize * 0.8) return natural;
            best = natural;
        }
        if (Best(2, best is { } b2 ? b2.Size * 1.5 : 7) is { } any) return any;
        if (best is { } found) return found;
        // 어떻게 해도 안 들어가면 가장 작은 글자로 글자 단위로 자른다 (영역 밖은 그리는 쪽에서 잘린다)
        var lines = new List<string>(); var cur = "";
        foreach (var ch in text.Replace("\r", "").Replace('\n', ' '))
        {
            if (cur.Length > 0 && Width(cur + ch, 7) * Condense > areaW) { lines.Add(cur.Trim()); cur = ""; }
            cur += ch;
        }
        if (cur.Trim().Length > 0) lines.Add(cur.Trim());
        return new Placed(string.Join("\n", lines), 7);
    }

    /// <summary>
    /// 식자 결과: 줄바꿈한 글과 글자 크기. Top = 글 덩어리 윗변 (영역 위에서부터, NaN이면 세로 가운데),
    /// Centers = 줄마다 가로 가운데 (영역 왼쪽에서부터, null이면 모든 줄을 영역 가운데에).
    /// </summary>
    public sealed record Placed(string Text, double Size)
    {
        public double Top { get; init; } = double.NaN;
        public double[]? Centers { get; init; }
    }

    private sealed record Laid(string Text, double Top, double[]? Centers);

    /// <summary>
    /// 글자 장평(가로 폭 비율). 한국 만화 식자는 보통 글자를 조금 좁게(장평 90% 안팎) 쓴다:
    /// 좁은 세로 말풍선에 한 줄에 한두 글자 더 들어가서 글자를 덜 줄이고 어절을 덜 자른다.
    /// </summary>
    public const double Condense = 0.9;

    /// <summary>줄바꿈 단위 조각. Space: 앞 조각과 띄어쓰기로 떨어져 있음 (아니면 어절 안 조각), Penalty: 이 조각 앞에서 줄을 바꿀 때의 벌점,
    /// Hard: 원문 줄바꿈이라 반드시 이 조각에서 줄을 바꾼다.</summary>
    private sealed record Atom(string Text, bool Space, double Penalty, bool Hard);

    /// <summary>글을 줄바꿈 단위로 나눈다. level 1이면 어절을 말이 나뉘는 자리에서도, 2면 아무 자리(두 글자 이상씩)에서도 나눈다.</summary>
    private static List<Atom> Atoms(string text, int level)
    {
        var atoms = new List<Atom>();
        var paras = text.Replace("\r", "").Split('\n');
        for (var p = 0; p < paras.Length; p++)
        {
            var first = true;
            foreach (var word in paras[p].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                // 띄어쓰기가 없어도 여는 괄호 앞, 말줄임표·느낌표 뒤는 줄을 바꿔도 되는 자리다 (「해요…지역의」「쥰고라서요~(키하라」)
                var cuts = SoftCuts(word);
                if (level > 0) cuts = cuts.Concat(WordCuts(word, level > 1).Where(c => cuts.All(s => s.Pos != c.Pos))).OrderBy(c => c.Pos).ToList();
                var start = 0;
                for (var k = 0; k <= cuts.Count; k++)
                {
                    var end = k < cuts.Count ? cuts[k].Pos : word.Length;
                    var hard = k == 0 && first && p > 0 && atoms.Count > 0;
                    // 문장이 끝난 자리(…!? 뒤)의 띄어쓰기에서 바꾸는 줄은 오히려 좋다 (「OS!! / 안 돼!! / 전격!」)
                    var penalty = k > 0 ? cuts[k - 1].Penalty : !first && EndsPhrase(atoms[^1].Text) ? -0.35 : 0;
                    atoms.Add(new Atom(word[start..end], k == 0 && !first, penalty, hard));
                    start = end;
                }
                first = false;
            }
        }
        return atoms;
    }

    // 이 글자들로 시작하는 뒷부분은 앞말에 붙은 동사·서술격 조사·어미·두 글자 조사라서 그 앞에서 잘라도 자연스럽다
    // (감사/합니다, 친구/예요, 진정/되었네요, 본지/에서)
    private static readonly string[] NaturalTails =
        ["하", "해", "했", "합", "할", "한", "함", "되", "돼", "됐", "될", "된", "됨", "받", "시켜", "시키", "드려", "드리", "당하", "당했", "스러", "스럽",
         "이에", "이었", "이야", "이라", "입니", "예요", "에요", "였", "이네", "이지", "이잖", "이죠", "이군", "이구",
         "에서", "에게", "으로", "까지", "부터", "처럼", "보다", "한테", "께서", "마저", "조차", "밖에"];

    private const string Openers = "「『(（[〈《\"'";
    private const string Closers = "…!?~.,。、!?」』)）]〉》";

    /// <summary>띄어쓰기 없이 붙어 있어도 줄을 바꿔도 되는 자리: 여는 괄호 앞, 문장부호 뒤에 글자나 여는 괄호가 올 때.</summary>
    private static List<(int Pos, double Penalty)> SoftCuts(string word)
    {
        var cuts = new List<(int, double)>();
        for (var p = 1; p < word.Length; p++)
        {
            var prev = word[p - 1]; var cur = word[p];
            if (Openers.Contains(prev) || Closers.Contains(cur)) continue;
            if (!word[..p].Any(char.IsLetterOrDigit)) continue;
            if (EndsPhrase(word[..p]) && (char.IsLetterOrDigit(cur) || Openers.Contains(cur))) cuts.Add((p, -0.3));
            else if (Openers.Contains(cur) || (Closers.Contains(prev) && char.IsLetterOrDigit(cur))) cuts.Add((p, 0.05));
        }
        return cuts;
    }

    /// <summary>말줄임표·느낌표·물음표·마침표·물결로 끝나는지 (그 뒤는 새 구절이라 줄을 바꾸기 좋은 자리).</summary>
    private static bool EndsPhrase(string s) => s.Length > 0 && "…!?.~。!?".Contains(s[^1]);

    /// <summary>어절 안에서 줄을 바꿔도 되는 자리와 벌점. 양쪽이 두 글자 이상이고 문장부호로 시작하거나 여는 괄호로 끝나지 않는 자리 중
    /// 숫자·영문과 한글 사이나 동사·어미·조사 앞(벌점 작음). anyPlace면 그런 자리가 없는 네 글자 이상 어절은 아무 자리(벌점 큼)에서나.</summary>
    private static List<(int Pos, double Penalty)> WordCuts(string word, bool anyPlace)
    {
        static bool Letter(char c) => char.IsLetterOrDigit(c);
        static bool Hangul(char c) => c >= '가' && c <= '힣';
        var letters = word.Count(Letter);
        var natural = new List<(int, double)>(); var any = new List<(int, double)>();
        for (var p = 1; p < word.Length; p++)
        {
            var left = 0;
            for (var i = 0; i < p; i++) if (Letter(word[i])) left++;
            var right = letters - left;
            if (!Letter(word[p]) || Openers.Contains(word[p - 1])) continue;
            var script = Letter(word[p - 1]) && Hangul(word[p - 1]) != Hangul(word[p]);
            if (script && left >= 1 && right >= 2) { natural.Add((p, 0.15)); continue; }
            if (left < 2 || right < 2) continue;
            // 「엔이/에요」가 아니라 「엔/이에요」: '이'로 시작하는 서술격 조사 바로 뒤에서는 자르지 않는다
            var tail = Hangul(word[p]) && NaturalTails.Any(t => string.CompareOrdinal(word, p, t, 0, t.Length) == 0)
                       && !(word[p - 1] == '이' && "에었야라".Contains(word[p]));
            if (tail) natural.Add((p, 0.25));
            else any.Add((p, 0.6));
        }
        return natural.Count > 0 ? natural : anyPlace && letters >= 4 ? any : [];
    }

    /// <summary>
    /// 글자 크기 size에서 조각들을 영역 모양 안에 넣는 줄바꿈. 줄마다 남는 폭(비율)의 제곱합 + 줄 바꾸는 자리 벌점(어절 자르기는 크고,
    /// 문장부호 뒤는 오히려 이득)이 가장 작은 것을 고른다 (동적 계획법). 안 들어가면 null.
    /// </summary>
    private static Laid? Layout(List<Atom> atoms, double W, double H, double shape, double size, (double L, double R)[]? rows = null)
    {
        var shaped = shape > 0 || rows != null;
        var m = atoms.Count;
        if (m == 0) return new Laid("", double.NaN, null);
        var lineH = size * LineGap;
        var kMax = Math.Min(m, (int)Math.Floor(H / lineH + 1e-9));
        if (kMax < 1) return null;
        var scale = size / RefSize * 1.01 * Condense;
        var space = RefWidth(" ");
        // pre[j] = 조각 0..j-1의 폭과 그 앞 띄어쓰기 폭의 합. 조각 i..j-1을 한 줄에 놓으면 폭 = pre[j] - pre[i] - (i의 앞 띄어쓰기)
        var pre = new double[m + 1]; var lead = new double[m]; var hardAt = new bool[m]; var lettersPre = new int[m + 1];
        double widest = 0;
        for (var j = 0; j < m; j++)
        {
            var aw = RefWidth(atoms[j].Text);
            lead[j] = atoms[j].Space ? space : 0;
            pre[j + 1] = pre[j] + aw + lead[j];
            hardAt[j] = atoms[j].Hard;
            lettersPre[j + 1] = lettersPre[j] + atoms[j].Text.Count(char.IsLetterOrDigit);
            widest = Math.Max(widest, aw);
        }
        if (widest * scale > W) return null;
        double LineW(int i, int j) => (pre[j] - pre[i] - lead[i]) * scale;
        var chords = new double[kMax]; var lefts = new double[kMax]; var rights = new double[kMax];
        var cost = new double[kMax + 1, m + 1]; var from = new int[kMax + 1, m + 1];
        Laid? best = null; var bestCost = double.PositiveInfinity; var kFirst = -1;
        for (var k = 1; k <= kMax && (kFirst < 0 || k <= kFirst + 2); k++)
        {
            var total = k * lineH;
            // 글 덩어리의 세로 자리: 가운데부터. 잰 말풍선 모양이 있으면 lineH/4씩 위아래로 옮겨 가며 처음 들어가는 자리
            // (위가 넓고 아래가 홀쭉한 말풍선은 넓은 쪽으로. 2026-12-14 사용자 페이지에서 가운데에만 놓아 글자가 아주 작아졌다)
            var mid = (H - total) / 2;
            var offsets = new List<double> { mid };
            if (rows != null)
                for (var d = Math.Max(1, lineH / 4); d <= mid + 1e-9; d += Math.Max(1, lineH / 4)) { offsets.Add(mid - d); offsets.Add(mid + d); }
            foreach (var o in offsets)
            {
                for (var i = 0; i < k; i++)
                {
                    double chord = W, li = 0, ri = W;
                    if (rows != null)
                    {
                        // 이 줄의 글자가 차지하는 픽셀 줄들에서 모두 쓸 수 있는 구간 (줄 간격의 위아래 여백은 글자가 없으니 뺀다)
                        int ra = Math.Max(0, (int)Math.Floor(o + i * lineH + size * 0.1)), rb = Math.Min(rows.Length, (int)Math.Ceiling(o + (i + 1) * lineH - size * 0.1));
                        li = double.MinValue; ri = double.MaxValue;
                        for (var y = ra; y < rb; y++) { li = Math.Max(li, rows[y].L); ri = Math.Min(ri, rows[y].R); }
                        chord = Math.Max(0, ri - li);
                    }
                    else if (shape > 0)
                    {
                        // 줄의 위·아래 끝 중 중심에서 먼 쪽에서의 폭 (만화 말풍선은 정확한 타원보다 통통해서 지수 3으로 본다)
                        var yTop = -total / 2 + i * lineH; var yBot = yTop + lineH;
                        var y = Math.Max(Math.Abs(yTop), Math.Abs(yBot)) / (H / 2);
                        chord = y >= 1 ? 0 : W * Math.Pow(1 - Math.Pow(y, shape), 1.0 / shape);
                    }
                    chords[i] = chord; lefts[i] = li; rights[i] = ri;
                }
                if (LineW(0, m) > chords.Take(k).Sum() + space * scale * k) continue; // 폭 합이 모자라면 볼 것도 없다
                // 사각형 영역(말풍선 밖 글)은 영역 폭이 아니라 줄끼리 길이가 비슷한지를 본다 (가운데 정렬이라 짧은 줄이 많아도 괜찮다)
                var avg = Math.Max(1, (LineW(0, m) - space * scale * (k - 1)) / k);
                for (var l = 0; l <= k; l++) for (var j = 0; j <= m; j++) cost[l, j] = double.PositiveInfinity;
                cost[0, 0] = 0;
                for (var l = 1; l <= k; l++)
                    for (var j = l; j <= m - (k - l); j++)
                        for (var i = j - 1; i >= l - 1; i--)
                        {
                            if (i + 1 < j && hardAt[i + 1]) break; // 원문 줄바꿈을 넘는 줄은 안 된다 (i를 더 줄이면 계속 넘는다)
                            var lw = LineW(i, j);
                            if (lw > chords[l - 1]) break; // i를 줄이면 줄이 더 길어진다
                            if (double.IsPositiveInfinity(cost[l - 1, i])) continue;
                            // 어절 안에서 자른 줄(앞이나 뒤가 같은 어절)은 두 글자 이상이어야 한다 (괄호·문장부호 자리는 띄어쓰기와 같이 본다)
                            var cutBefore = i > 0 && !atoms[i].Space && !atoms[i].Hard && atoms[i].Penalty >= 0.1;
                            var cutAfter = j < m && !atoms[j].Space && !atoms[j].Hard && atoms[j].Penalty >= 0.1;
                            if ((cutBefore || cutAfter) && lettersPre[j] - lettersPre[i] < 2) continue;
                            var slack = shaped ? (chords[l - 1] - lw) / Math.Max(1, chords[l - 1]) : (lw - avg) / avg;
                            var c = cost[l - 1, i] + slack * slack + (i > 0 ? atoms[i].Penalty : 0);
                            if (c < cost[l, j]) { cost[l, j] = c; from[l, j] = i; }
                        }
                if (double.IsPositiveInfinity(cost[k, m])) continue;
                // 같은 크기에서 줄 수가 더 많은 배치도 비교한다 (줄 하나 늘 때마다 벌점: 문장부호 뒤에서 바꿀 수 있을 때만 이긴다).
                // 가운데에서 비켜난 자리는 조금 손해 (같으면 가운데)
                if (kFirst < 0) kFirst = k;
                var score = cost[k, m] + 0.15 * (k - kFirst) + 0.3 * Math.Abs(o - mid) / H;
                if (score < bestCost)
                {
                    bestCost = score;
                    var lines = new string[k]; var widthsOf = new double[k];
                    for (int l = k, j = m; l > 0; l--)
                    {
                        var i = from[l, j];
                        var sb = new System.Text.StringBuilder();
                        for (var t = i; t < j; t++) { if (t > i && atoms[t].Space) sb.Append(' '); sb.Append(atoms[t].Text); }
                        lines[l - 1] = sb.ToString(); widthsOf[l - 1] = LineW(i, j);
                        j = i;
                    }
                    double[]? centers = null;
                    if (rows != null)
                    {
                        // 줄들은 한 세로축에 가운데 맞춤 (구간 가운데들의 폭 가중 평균), 그 축에서 테두리에 걸리는 줄만 안쪽으로 비켜 놓는다
                        double ws = 0, cs = 0;
                        for (var i = 0; i < k; i++) { ws += chords[i]; cs += chords[i] * (lefts[i] + rights[i]) / 2; }
                        var axis = ws > 0 ? cs / ws : W / 2;
                        centers = new double[k];
                        for (var i = 0; i < k; i++)
                        {
                            double lo = lefts[i] + widthsOf[i] / 2, hi = rights[i] - widthsOf[i] / 2;
                            centers[i] = lo <= hi ? Math.Clamp(axis, lo, hi) : (lefts[i] + rights[i]) / 2;
                        }
                    }
                    best = new Laid(string.Join("\n", lines), rows != null ? o : double.NaN, centers);
                }
                break; // 이 줄 수에서는 가운데에 가장 가까운 자리 하나만
            }
        }
        return best;
    }

    /// <summary>글자별 폭 (크기 100 기준). 식자는 크기·줄 폭을 바꿔 가며 수천 번 재기 때문에 매번 FormattedText를 만들면
    /// 말풍선 하나에 10ms가 넘게 걸린다. 한글은 글자 사이 간격 조정(커닝)이 없어서 글자 폭의 합이 곧 줄 폭이다.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<char, double> Advance = new();
    private const double RefSize = 100;

    // 반올림 오차 여유 1%: 실제보다 조금 넓게 잡아야 말풍선 밖으로 절대 안 나간다 (커닝이 있는 영문은 실제가 더 좁다)
    private static double Width(string s, double size) => RefWidth(s) * size / RefSize * 1.01;

    /// <summary>크기 100에서의 폭.</summary>
    private static double RefWidth(string s)
    {
        double sum = 0;
        foreach (var c in s)
        {
            if (char.IsSurrogate(c)) return Measure(s, RefSize).WidthIncludingTrailingWhitespace; // 이모지 등은 정확히 잰다
            sum += Advance.GetOrAdd(c, ch => Measure(ch.ToString(), RefSize).WidthIncludingTrailingWhitespace);
        }
        return sum;
    }

    private static FormattedText Measure(string s, double size) =>
        new(s, Ko, FlowDirection.LeftToRight, Face, size, Brushes.Black, 1.0) { LineHeight = size * LineGap };

    private readonly record struct Comp(int MinX, int MinY, int MaxX, int MaxY, bool Edge);

    /// <summary>표시된 픽셀을 이어진 덩어리(8방향)로 나눈다. Label: 픽셀마다 덩어리 번호(-1 = 표시 안 됨), Edge: 영역 가장자리에 닿음.</summary>
    private static (int[] Label, List<Comp> Comps) Components(bool[] m, int w, int h)
    {
        var label = new int[m.Length];
        Array.Fill(label, -1);
        var comps = new List<Comp>();
        var stack = new Stack<int>();
        for (var s = 0; s < m.Length; s++)
        {
            if (!m[s] || label[s] >= 0) continue;
            var id = comps.Count;
            label[s] = id; stack.Push(s);
            int minX = w, minY = h, maxX = 0, maxY = 0; var edge = false;
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                int x = i % w, y = i / w;
                if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1) edge = true;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        var j = ny * w + nx;
                        if (m[j] && label[j] < 0) { label[j] = id; stack.Push(j); }
                    }
            }
            comps.Add(new Comp(minX, minY, maxX, maxY, edge));
        }
        return (label, comps);
    }

    private static bool[] Dilate(bool[] m, int w, int h, int r)
    {
        var tmp = new bool[m.Length]; var outp = new bool[m.Length];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                if (!m[y * w + x]) continue;
                for (var dx = Math.Max(0, x - r); dx <= Math.Min(w - 1, x + r); dx++) tmp[y * w + dx] = true;
            }
        for (var x = 0; x < w; x++)
            for (var y = 0; y < h; y++)
            {
                if (!tmp[y * w + x]) continue;
                for (var dy = Math.Max(0, y - r); dy <= Math.Min(h - 1, y + r); dy++) outp[dy * w + x] = true;
            }
        return outp;
    }

    private static byte Median(byte[] v)
    {
        var hist = new int[256];
        foreach (var b in v) hist[b]++;
        var half = v.Length / 2; var acc = 0;
        for (var i = 0; i < 256; i++) { acc += hist[i]; if (acc > half) return (byte)i; }
        return 255;
    }

    private static double Luma(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
    private static Color Contrast(Color bg) => Luma(bg) > 140 ? Color.FromRgb(0x14, 0x14, 0x14) : Colors.White;
}
