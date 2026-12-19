using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ScreenLens.Overlay;

/// <summary>
/// 테두리(외곽선)를 두른 가운데 정렬 글자. 만화 식자용: 말풍선 밖 글자는 그림·톤 위에 쓰이므로
/// 번역본처럼 글자 둘레에 바탕색 테두리를 둘러야 읽힌다. 말풍선 안에서는 얇게 둘러서 지우고 남은 점을 가린다.
/// 글자 모양(Geometry)으로 그려서 테두리와 글자가 정확히 겹친다.
/// </summary>
internal sealed class HaloText : FrameworkElement
{
    private static readonly CultureInfo Ko = CultureInfo.GetCultureInfo("ko-KR");
    private string _text = "";
    private double _size = 12, _lineHeight = 14, _halo, _top = double.NaN;
    private double[]? _centers;

    public Brush Fill { get; init; } = Brushes.Black;
    public Brush HaloBrush { get; init; } = Brushes.White;

    /// <summary>테두리가 잘리지 않도록 둔 바깥 여백. 글자는 이만큼 안쪽 영역에 가운데 정렬한다.</summary>
    public double Inset { get; init; }

    /// <summary>
    /// 줄바꿈까지 끝난 글(줄마다 '\n'), 글자 크기, 줄 간격, 테두리 두께(글자 바깥으로 나가는 폭).
    /// top: 글 덩어리 윗변 (Inset 안쪽 영역 위에서부터, NaN이면 세로 가운데). centers: 줄마다 가로 가운데 (영역 왼쪽에서부터, null이면 가운데 정렬).
    /// </summary>
    public void Set(string text, double size, double lineHeight, double halo, double top = double.NaN, double[]? centers = null)
    {
        _text = text; _size = size; _lineHeight = lineHeight; _halo = halo; _top = top; _centers = centers;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_text.Length == 0) return;
        // 장평: 글자를 가로로 MangaTypeset.Condense만큼 좁혀 그린다 (줄바꿈은 Fit이 그 폭으로 이미 정했다)
        var c = MangaTypeset.Condense;
        Geometry geo;
        if (_centers == null)
        {
            var ft = new FormattedText(_text, Ko, FlowDirection.LeftToRight, MangaTypeset.Face, _size, Fill, 1.0)
            {
                TextAlignment = TextAlignment.Center,
                MaxTextWidth = Math.Max(1, (ActualWidth - 2 * Inset) / c),
                LineHeight = _lineHeight,
            };
            geo = ft.BuildGeometry(new Point(0, double.IsNaN(_top) ? (ActualHeight - ft.Height) / 2 : Inset + _top));
            geo.Transform = new MatrixTransform(c, 0, 0, 1, Inset, 0);
        }
        else
        {
            // 말풍선 모양을 잰 식자: 줄마다 정해 준 자리에 (모양이 비뚤어진 말풍선은 줄마다 가로 자리가 다를 수 있다)
            var lines = _text.Split('\n');
            var top = double.IsNaN(_top) ? (ActualHeight - lines.Length * _lineHeight) / 2 : Inset + _top;
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            for (var i = 0; i < lines.Length; i++)
            {
                var ft = new FormattedText(lines[i], Ko, FlowDirection.LeftToRight, MangaTypeset.Face, _size, Fill, 1.0) { LineHeight = _lineHeight };
                var g = ft.BuildGeometry(new Point(0, 0));
                var cx = i < _centers.Length ? _centers[i] : (ActualWidth - 2 * Inset) / 2;
                g.Transform = new MatrixTransform(c, 0, 0, 1, Inset + cx - ft.Width * c / 2, top + i * _lineHeight);
                group.Children.Add(g);
            }
            geo = group;
        }
        // 테두리 선은 글자 윤곽을 가운데로 양쪽에 걸치므로 두 배 굵기로 그리고, 안쪽 절반은 글자가 덮는다
        if (_halo > 0)
            dc.DrawGeometry(null, new Pen(HaloBrush, _halo * 2) { LineJoin = PenLineJoin.Round }, geo);
        dc.DrawGeometry(Fill, null, geo);
    }
}
