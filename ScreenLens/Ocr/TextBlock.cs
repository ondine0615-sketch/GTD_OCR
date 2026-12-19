using System.Windows;

namespace ScreenLens.Ocr;

/// <summary>
/// 화면에서 한 덩어리로 보이는 글자 묶음(문단, 메뉴 목록, 만화 말풍선 등).
/// 줄 단위로 번역하면 문장이 끊기므로, 가까운 줄을 묶어서 번역하고 그 자리에 한 번에 덮어쓴다.
/// </summary>
public sealed class SourceBlock
{
    public required List<OcrLine> Lines { get; init; }
    public Rect Box { get; set; }

    /// <summary>세로쓰기(만화 말풍선 등). 줄 = 세로 열이고, 오른쪽 열부터 읽는다.</summary>
    public bool Vertical { get; init; }

    public TextLang Lang => Lines.GroupBy(l => l.Lang).OrderByDescending(g => g.Count()).First().Key;

    /// <summary>만화 모드처럼 줄 정보 없이 영역 통째로 읽었을 때 추정한 글자 크기.</summary>
    public double? CharSize { get; init; }

    /// <summary>글자 한 개 크기: 가로쓰기는 줄 높이, 세로쓰기는 열 너비의 중앙값.</summary>
    public double LineHeight => CharSize ?? Lines.Select(l => Vertical ? l.Box.Width : l.Box.Height).OrderBy(h => h).ElementAt(Lines.Count / 2);

    /// <summary>
    /// 만화 모드 결과를 덩어리로 만든다. 덮개는 글자 영역보다 조금 넓게, 말풍선이 있으면 말풍선 안쪽 여백까지 넓혀서
    /// 한국어(가로쓰기)가 들어갈 자리를 만든다. 말풍선 테두리는 가리지 않도록 안쪽으로만 넓힌다.
    /// </summary>
    public static SourceBlock FromManga(MangaText t)
    {
        var len = Math.Max(1, t.Text.Length);
        var charSize = Math.Clamp(Math.Sqrt(t.Box.Width * t.Box.Height / len) * 0.85, 9, 64);
        return new SourceBlock
        {
            Lines = [new OcrLine(t.Text, t.Box, TextLang.Japanese)],
            Box = t.Box,
            Vertical = t.Box.Height > t.Box.Width * 1.2,
            CharSize = charSize,
            Bubble = t.Bubble,
            FreeText = t.FreeText,
            IsManga = true,
        };
    }

    // 만화 모드에서만 쓰는 정보
    public bool IsManga { get; init; }
    public Rect? Bubble { get; init; }
    public bool FreeText { get; init; }

    /// <summary>
    /// 만화 식자 영역: 말풍선이 있으면 타원 말풍선 안에 들어가는 사각형(가장자리 약 13% 안쪽),
    /// 없으면 글자 영역보다 조금 넓게. 한국어 가로쓰기는 일본어 세로쓰기보다 옆으로 넓게 퍼지므로 말풍선 폭을 쓴다.
    /// </summary>
    /// <summary>한 말풍선에 대사가 여러 개일 때 이 대사에 나눠 준 몫.</summary>
    public Rect? AreaOverride { get; set; }

    /// <summary>
    /// 말풍선 하나에 대사가 둘 이상 잡히면(세로쓰기 두 덩어리 등) 말풍선 폭을 대사 위치에 따라 나눠 가진다.
    /// 그러지 않으면 번역문이 같은 자리에 겹쳐 찍힌다.
    /// </summary>
    private static Point Center(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    /// <summary>두 사각형이 겹친 넓이 ÷ 작은 쪽 넓이.</summary>
    private static double Overlap(Rect a, Rect b)
    {
        var i = Rect.Intersect(a, b);
        return i.IsEmpty ? 0 : i.Width * i.Height / Math.Max(1, Math.Min(a.Width * a.Height, b.Width * b.Height));
    }

    /// <summary>
    /// 검출기가 말풍선 하나 속 세로쓰기 열들을 따로 잡으면(울퉁불퉁한 말풍선은 겹친 두 개로 잡기도 한다) 한 대사로 합친다.
    /// 오른쪽 열부터 읽는다. 따로 번역하면 이어지는 문장이 끊기고, 식자도 말풍선을 나눠 쓰느라 좁아져
    /// 말풍선 밖으로 나가거나 서로 겹쳤다 (2026-12-14 사용자 페이지).
    /// </summary>
    public static void MergeSharedBubbles(List<SourceBlock> blocks, Func<Rect, Rect, bool>? sameInterior = null)
    {
        // 말풍선 상자가 많이 겹치거나, 조금이라도 겹치면서 두 글자 사이가 테두리 없이 이어지면 (큰 구름 말풍선을 두 상자로 잡은 경우,
        // 2026-12-14 사용자 페이지: 한 말풍선의 두 문장이 서로 다른 말풍선으로 잡혀 번역이 맞붙었다)
        bool Same(SourceBlock a, SourceBlock c) =>
            a.IsManga && c.IsManga && a.Vertical && c.Vertical && a.Bubble is { } ba && c.Bubble is { } bc
            && (ba == bc || Overlap(ba, bc) >= (sameInterior == null ? 0.25 : 0.05))
            // 옆으로 나란한 열: 위아래로 꽤 겹치고, 옆 간격이 글자 두 개 이하
            && Math.Min(a.Box.Bottom, c.Box.Bottom) - Math.Max(a.Box.Top, c.Box.Top) > Math.Min(a.Box.Height, c.Box.Height) * 0.3
            && Math.Max(a.Box.Left, c.Box.Left) - Math.Min(a.Box.Right, c.Box.Right) < Math.Max(a.LineHeight, c.LineHeight) * 2
            // 겹쳐 그린 두 말풍선이면 따로 둔다: 두 글자 사이를 테두리 선이 가로막는지 이미지로 확인
            && (sameInterior == null || sameInterior(a.Box, c.Box));
        for (var merged = true; merged;)
        {
            merged = false;
            for (var i = 0; i < blocks.Count && !merged; i++)
                for (var j = i + 1; j < blocks.Count && !merged; j++)
                {
                    var (a, c) = (blocks[i], blocks[j]);
                    if (!Same(a, c)) continue;
                    var main = a.Text.Length >= c.Text.Length ? a : c;
                    blocks[i] = new SourceBlock
                    {
                        Lines = a.Lines.Concat(c.Lines).OrderByDescending(l => l.Box.Right).ToList(),
                        Box = Rect.Union(a.Box, c.Box), Vertical = true, CharSize = main.CharSize,
                        Bubble = Rect.Union(a.Bubble!.Value, c.Bubble!.Value), FreeText = false, IsManga = true,
                    };
                    blocks.RemoveAt(j);
                    merged = true;
                }
        }
    }

    /// <summary>개발용 비교 스위치: SCREENLENS_NOMERGE=1 이면 말풍선 속 열을 합치지 않는다.</summary>
    internal static bool MergeEnabled => Environment.GetEnvironmentVariable("SCREENLENS_NOMERGE") != "1";

    public static void SplitSharedBubbles(List<SourceBlock> blocks, Func<Rect, Rect, bool>? sameInterior = null)
    {
        if (MergeEnabled) MergeSharedBubbles(blocks, sameInterior);
        // 같은 말풍선이거나, 한 대사의 식자 영역이 다른 대사 글자를 덮으면 한 무리로 묶는다
        var n = blocks.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        var areas = blocks.Select(b => b.TypesetArea()).ToList();
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
            {
                var (a, c) = (blocks[i], blocks[j]);
                bool group;
                // 서로 다른 말풍선은 각자 쓴다. 다만 검출기가 울퉁불퉁한 말풍선 하나를 겹친 두 개로 잡으면(작은 쪽의 1/4 이상 겹침)
                // 한 말풍선으로 본다 (2026-12-14 사용자 페이지: 한 말풍선 속 「い…いやいや!」와 작은 「友人です」 번역이 겹쳐 찍힘)
                if (a.Bubble is { } ba && c.Bubble is { } bc) group = ba == bc || Overlap(ba, bc) >= 0.25;
                else if (a.Bubble is { } ab) group = ab.Contains(Center(c.Box));                 // 말풍선 없는 대사가 그 말풍선 안에 있을 때만
                else if (c.Bubble is { } cb) group = cb.Contains(Center(a.Box));
                else group = areas[i].IntersectsWith(c.Box) || areas[j].IntersectsWith(a.Box);
                if (group)
                    parent[Find(i)] = Find(j);
            }
        foreach (var g in Enumerable.Range(0, n).GroupBy(Find).Where(g => g.Count() > 1))
        {
            var inner = g.Select(i => areas[i]).Aggregate(Rect.Union);
            var items = g.Select(i => blocks[i]).ToList();
            // 대사들이 옆으로 늘어섰으면 폭을, 위아래로 늘어섰으면 높이를 나눈다
            var spreadX = items.Max(i => i.Box.X + i.Box.Width / 2) - items.Min(i => i.Box.X + i.Box.Width / 2);
            var spreadY = items.Max(i => i.Box.Y + i.Box.Height / 2) - items.Min(i => i.Box.Y + i.Box.Height / 2);
            if (spreadX >= spreadY)
            {
                items.Sort((p, q) => (p.Box.X + p.Box.Width / 2).CompareTo(q.Box.X + q.Box.Width / 2));
                for (var k = 0; k < items.Count; k++)
                {
                    var l = k == 0 ? inner.Left : (items[k - 1].Box.Right + items[k].Box.Left) / 2;
                    var r = k == items.Count - 1 ? inner.Right : (items[k].Box.Right + items[k + 1].Box.Left) / 2;
                    items[k].AreaOverride = new Rect(l, items[k].Box.Top - items[k].LineHeight * 0.3, Math.Max(1, r - l),
                        items[k].Box.Height + items[k].LineHeight * 0.6);
                }
            }
            else
            {
                items.Sort((p, q) => p.Box.Y.CompareTo(q.Box.Y));
                for (var k = 0; k < items.Count; k++)
                {
                    var t = k == 0 ? inner.Top : (items[k - 1].Box.Bottom + items[k].Box.Top) / 2;
                    var btm = k == items.Count - 1 ? inner.Bottom : (items[k].Box.Bottom + items[k + 1].Box.Top) / 2;
                    items[k].AreaOverride = new Rect(inner.Left, t, inner.Width, Math.Max(1, btm - t));
                }
            }
        }
    }

    public Rect TypesetArea()
    {
        if (AreaOverride is { } o) return o;
        var area = Box;
        area.Inflate(LineHeight * 0.4, LineHeight * 0.2);
        if (Bubble is { } b)
        {
            var inner = b;
            inner.Inflate(-b.Width * 0.11, -b.Height * 0.11);
            if (!inner.IsEmpty) area = inner.Width >= Box.Width ? inner : Rect.Union(inner, Box);
        }
        else if (area.Width < LineHeight * 4)
        {
            // 말풍선 윤곽을 못 찾은 좁은 세로 대사: 한국어 서너 글자는 한 줄에 들어가게 양옆으로 넓힌다
            var grow = (LineHeight * 4 - area.Width) / 2;
            area.Inflate(grow, 0);
        }
        return area;
    }

    /// <summary>
    /// 가로쓰기는 줄바꿈을 그대로 둔다 (이어지는 문장인지 별개 항목인지는 번역기가 판단).
    /// 세로쓰기는 열이 바뀌어도 대부분 한 문장이라 그대로 이어 붙인다.
    /// </summary>
    public string Text => Vertical ? string.Concat(Lines.Select(l => l.Text)) : string.Join("\n", Lines.Select(l => l.Text));
}

public static class BlockGrouper
{
    public static List<SourceBlock> Group(IEnumerable<OcrLine> all)
    {
        var lines = all.ToList();
        var vertical = lines.Where(IsVertical).ToList();
        var horizontal = lines.Except(vertical).ToList();
        var blocks = GroupHorizontal(horizontal);
        blocks.AddRange(GroupVertical(vertical));
        return blocks.OrderBy(b => b.Box.Top).ThenByDescending(b => b.Vertical ? b.Box.Right : -b.Box.Left).ToList();
    }

    /// <summary>세로로 길쭉한 한자·가나 줄은 세로쓰기 열로 본다.</summary>
    internal static bool IsVertical(OcrLine l) =>
        l.Lang is TextLang.Japanese or TextLang.Chinese
        && l.Box.Height >= l.Box.Width * 1.6
        && OcrService.CountCjk(l.Text) >= 2;

    // ── 가로쓰기 ──

    private static List<SourceBlock> GroupHorizontal(IEnumerable<OcrLine> lines)
    {
        var blocks = new List<SourceBlock>();
        foreach (var line in lines.OrderBy(l => l.Box.Top).ThenBy(l => l.Box.Left))
        {
            SourceBlock? target = null;
            // 최근 블록부터 거꾸로 찾는다 (바로 위에 있는 블록일 가능성이 가장 높다).
            for (var i = blocks.Count - 1; i >= 0 && i >= blocks.Count - 12; i--)
            {
                if (FitsHorizontal(blocks[i], line)) { target = blocks[i]; break; }
            }
            if (target == null)
            {
                blocks.Add(new SourceBlock { Lines = [line], Box = line.Box });
            }
            else
            {
                target.Lines.Add(line);
                target.Box = Rect.Union(target.Box, line.Box);
            }
        }
        return blocks;
    }

    private static bool FitsHorizontal(SourceBlock block, OcrLine line)
    {
        var last = block.Lines[^1];
        var h = (last.Box.Height + line.Box.Height) / 2;
        var gap = line.Box.Top - last.Box.Bottom;
        if (gap < -0.4 * h || gap > 0.85 * h) return false;                       // 줄 간격
        var ratio = Math.Max(last.Box.Height, line.Box.Height) / Math.Max(1, Math.Min(last.Box.Height, line.Box.Height));
        if (ratio > 1.45) return false;                                            // 글자 크기가 다르면 다른 덩어리
        var overlap = Math.Min(block.Box.Right, line.Box.Right) - Math.Max(block.Box.Left, line.Box.Left);
        var leftAligned = Math.Abs(line.Box.Left - last.Box.Left) < 1.5 * h;
        return overlap > 0.3 * Math.Min(block.Box.Width, line.Box.Width) || leftAligned;
    }

    // ── 세로쓰기 (만화 말풍선) ──

    /// <summary>
    /// 오른쪽 열부터 왼쪽으로 훑으며, 바로 왼쪽에 붙어 있고 세로 범위가 겹치며 글자 크기가 비슷한 열을
    /// 같은 말풍선으로 묶는다. 말풍선 사이 간격은 보통 열 사이 간격보다 훨씬 넓다.
    /// </summary>
    private static List<SourceBlock> GroupVertical(IEnumerable<OcrLine> cols)
    {
        var blocks = new List<SourceBlock>();
        foreach (var col in cols.OrderByDescending(c => c.Box.Right))
        {
            SourceBlock? target = null;
            foreach (var b in blocks)
            {
                if (FitsVertical(b, col)) { target = b; break; }
            }
            if (target == null)
                blocks.Add(new SourceBlock { Lines = [col], Box = col.Box, Vertical = true });
            else
            {
                target.Lines.Add(col);
                target.Box = Rect.Union(target.Box, col.Box);
            }
        }
        return blocks;
    }

    private static bool FitsVertical(SourceBlock block, OcrLine col)
    {
        var last = block.Lines[^1]; // 지금까지 가장 왼쪽 열
        var w = (last.Box.Width + col.Box.Width) / 2;
        var gap = last.Box.Left - col.Box.Right;                                    // 열 사이 가로 간격
        if (gap < -0.5 * w || gap > 0.9 * w) return false;
        var ratio = Math.Max(last.Box.Width, col.Box.Width) / Math.Max(1, Math.Min(last.Box.Width, col.Box.Width));
        if (ratio > 1.5) return false;                                              // 글자 크기가 다르면 다른 말풍선
        var overlap = Math.Min(block.Box.Bottom, col.Box.Bottom) - Math.Max(block.Box.Top, col.Box.Top);
        return overlap > 0.3 * Math.Min(block.Box.Height, col.Box.Height);          // 세로 범위가 겹쳐야 함
    }
}
