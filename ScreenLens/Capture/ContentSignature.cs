namespace ScreenLens.Capture;

/// <summary>
/// 화면 영역의 "지문": 영역을 작은 칸으로 나눠 칸마다 평균 밝기를 기록한다.
/// 번역한 순간의 지문과 지금 지문을 비교해서, 탭 전환·스크롤 등으로 내용이 바뀌었는지 판단한다.
/// </summary>
public sealed class ContentSignature
{
    private const int Cols = 48;
    private readonly byte[] _cells;
    private readonly int _rows;

    private ContentSignature(byte[] cells, int rows) { _cells = cells; _rows = rows; }

    public static ContentSignature Of(PixelBuffer img)
    {
        var rows = Math.Clamp((int)Math.Round(Cols * (double)img.H / img.W), 6, 48);
        var cells = new byte[Cols * rows];
        var cw = img.W / (double)Cols; var ch = img.H / (double)rows;
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < Cols; c++)
            {
                int x0 = (int)(c * cw), x1 = Math.Max(x0 + 1, (int)((c + 1) * cw));
                int y0 = (int)(r * ch), y1 = Math.Max(y0 + 1, (int)((r + 1) * ch));
                var sx = Math.Max(1, (x1 - x0) / 6); var sy = Math.Max(1, (y1 - y0) / 6);
                long sum = 0; var n = 0;
                for (var y = y0; y < y1; y += sy)
                    for (var x = x0; x < x1; x += sx)
                    {
                        var (b, g, rr) = img.At(x, y);
                        sum += (rr * 77 + g * 150 + b * 29) >> 8;
                        n++;
                    }
                cells[r * Cols + c] = (byte)(sum / Math.Max(1, n));
            }
        return new ContentSignature(cells, rows);
    }

    /// <summary>밝기가 눈에 띄게 달라진 칸의 비율 (0~1).</summary>
    public double ChangedFraction(ContentSignature other)
    {
        if (other._rows != _rows) return 1;
        var changed = 0;
        for (var i = 0; i < _cells.Length; i++)
            if (Math.Abs(_cells[i] - other._cells[i]) > 14) changed++;
        return changed / (double)_cells.Length;
    }
}
