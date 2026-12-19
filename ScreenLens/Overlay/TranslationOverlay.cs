using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using ScreenLens.Native;

namespace ScreenLens.Overlay;

/// <summary>덮어쓸 블록 하나: 영역(오버레이 기준 픽셀), 배경색, 글자색, 원문 줄 높이.</summary>
public sealed record OverlayBlock(Rect Box, Color Background, Color Foreground, double LineHeight)
{
    /// <summary>만화 식자용: 원문 글자 픽셀만 지우는 이미지와 그 위치. 있으면 상자를 덮지 않고 Box 안에 가운데 정렬로 쓴다.</summary>
    public BitmapSource? Eraser { get; init; }
    public Rect EraserBox { get; init; }
    /// <summary>식자 영역 모양 (MangaTypeset.Fit의 shape): 0 = 사각형, 3 = 말풍선(통통한 타원), 6 = 둥근 네모 칸.
    /// 0보다 크면 줄마다 그 높이의 폭에 맞춰 넣는다.</summary>
    public double Shape { get; init; }
    /// <summary>말풍선 안쪽을 이미지에서 잰 모양: Box 위에서부터 픽셀 줄마다 쓸 수 있는 가로 구간 (Box 왼쪽 기준). 있으면 Shape 대신 쓴다.</summary>
    public (double L, double R)[]? Rows { get; init; }
    /// <summary>만화 식자 글자 테두리 색과 굵기 (글자 크기에 대한 비율, 0이면 테두리 없음).</summary>
    public Color Halo { get; init; }
    public double HaloFrac { get; init; }
    /// <summary>개발용 기록 (지우개 방식 등).</summary>
    public string? Note { get; init; }
}

/// <summary>
/// 원문 글자 자리에 한국어를 덮어 그리는 투명 창.
/// 클릭이 아래 앱으로 그대로 통과하고, 화면 캡처에서 제외되어 다시 인식되지 않는다.
/// 내부 좌표는 화면 물리 픽셀 그대로 쓴다 (배율만큼 줄이는 변환을 루트에 건다).
/// </summary>
internal sealed class TranslationOverlay : Window
{
    private static readonly FontFamily Font = new("Malgun Gothic");
    private static readonly Typeface Face = new(Font, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly CultureInfo Ko = CultureInfo.GetCultureInfo("ko-KR");

    private Win32.RECT _region;
    private readonly Canvas _root = new();
    private readonly System.Windows.Threading.DispatcherTimer _track = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private Win32.RECT _targetRect;

    // 내용 변화 감지: 번역한 순간의 화면 지문과 지금 화면을 비교한다.
    // 오버레이 자신은 캡처에서 제외되므로, 지금 화면에는 원래 창 내용만 찍힌다.
    private Capture.ContentSignature? _original;
    private int _tick, _mismatch, _match;
    private bool _contentHidden;
    private const double HideAbove = 0.04, ShowBelow = 0.02;

    /// <summary>번역한 글자가 있던 원래 창. 오버레이는 이 창에 붙어서 창 순서와 위치를 따라간다.</summary>
    public IntPtr Target { get; }
    public Win32.RECT Region => _region;
    private readonly Border _badge;
    private readonly TextBlock _badgeText;
    private readonly List<(OverlayBlock Spec, FrameworkElement Box, TextBlock? Text, Image? Eraser)> _blocks = new();
    private DispatcherTimerLite? _hideBadge;

    public TranslationOverlay(Win32.RECT region, IntPtr target)
    {
        _region = region;
        Target = target;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = target == IntPtr.Zero; // 붙을 창이 없을 때(바탕 화면 등)만 항상 위
        ShowActivated = false;
        Focusable = false;
        Title = "ScreenLens overlay";

        _badgeText = new TextBlock { Foreground = Brushes.White, FontFamily = Font, FontSize = 13 };
        _badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x1E, 0x88, 0xE5)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Child = _badgeText,
        };
        Content = _root;
    }

    public void ShowOverlay()
    {
        var helper = new WindowInteropHelper(this);
        // 원래 창의 "소유 창"으로 만든다: 원래 창 바로 위에만 그려지고, 다른 창을 앞으로 가져오면
        // 그 창 뒤로 함께 가려지며, 원래 창을 최소화하면 같이 숨는다.
        if (Target != IntPtr.Zero) helper.Owner = Target;
        var hwnd = helper.EnsureHandle();
        Win32.MakeClickThrough(hwnd);
        Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
        Show();
        if (Target == IntPtr.Zero) Win32.PlaceTopmost(hwnd, _region); else Win32.Place(hwnd, _region);
        var s = Win32.ScaleOf(hwnd);
        _root.RenderTransform = new ScaleTransform(1 / s, 1 / s);
        _root.Children.Add(_badge);
        PlaceBadge();

        if (Target == IntPtr.Zero || Win32.GetWindowRect(Target, out _targetRect))
        {
            _track.Tick += (_, _) => Track(hwnd);
            _track.Start();
        }
        Closed += (_, _) => _track.Stop();
    }

    /// <summary>번역에 쓴 원본 화면을 기억해 둔다. 이후 같은 자리의 내용이 바뀌면 번역을 숨긴다.</summary>
    public void WatchContent(Capture.PixelBuffer original) => _original = Capture.ContentSignature.Of(original);

    /// <summary>
    /// 탭 전환·스크롤·페이지 이동 등으로 그 자리의 내용이 바뀌면 번역을 숨기고,
    /// 원래 내용으로 돌아오면(탭을 다시 고르면) 다시 보여 준다. 깜빡임을 막기 위해 두 번 연속 같은 판정일 때만 바꾼다.
    /// </summary>
    private void CheckContent()
    {
        if (_original == null) return;
        Capture.ContentSignature now;
        try { now = Capture.ContentSignature.Of(Capture.PixelBuffer.CaptureScreen(_region)); }
        catch { return; }
        var diff = _original.ChangedFraction(now);
        if (diff > HideAbove) { _match = 0; if (++_mismatch >= 2 && !_contentHidden) SetContentVisible(false); }
        else if (diff < ShowBelow) { _mismatch = 0; if (++_match >= 2 && _contentHidden) SetContentVisible(true); }
    }

    private void SetContentVisible(bool visible)
    {
        _contentHidden = !visible;
        _root.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    /// <summary>
    /// 원래 창을 따라간다. 창이 움직이면 같이 옮기고, 창이 닫히거나 크기가 바뀌면
    /// (내용이 다시 배치되어 번역 위치가 틀어지므로) 오버레이를 닫는다.
    /// </summary>
    private void Track(IntPtr hwnd)
    {
        if (++_tick % 3 == 0 && (Target == IntPtr.Zero || !Win32.IsIconic(Target))) CheckContent(); // 약 0.25초마다
        if (Target == IntPtr.Zero) return;
        if (!Win32.IsWindow(Target)) { Close(); return; }
        if (Win32.IsIconic(Target)) return; // 최소화 중에는 소유 창이 자동으로 숨는다
        if (!Win32.GetWindowRect(Target, out var r)) return;
        if (r.Width != _targetRect.Width || r.Height != _targetRect.Height)
        {
            // 최대화 전환 등. 같은 크기로 돌아오는 경우는 드물어서 닫는다.
            Close();
            return;
        }
        var dx = r.Left - _targetRect.Left; var dy = r.Top - _targetRect.Top;
        if (dx == 0 && dy == 0) return;
        _targetRect = r;
        _region = new Win32.RECT { Left = _region.Left + dx, Top = _region.Top + dy, Right = _region.Right + dx, Bottom = _region.Bottom + dy };
        Win32.Place(hwnd, _region);
    }

    public void SetStatus(string text, bool error = false, int autoHideMs = 0)
    {
        _badgeText.Text = text;
        _badge.Background = new SolidColorBrush(error ? Color.FromArgb(0xE8, 0xC6, 0x28, 0x28) : Color.FromArgb(0xD8, 0x1E, 0x88, 0xE5));
        _badge.Opacity = 1;
        _badge.Visibility = Visibility.Visible;
        PlaceBadge();
        _hideBadge?.Stop();
        if (autoHideMs > 0)
            _hideBadge = DispatcherTimerLite.After(autoHideMs, () =>
                _badge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(400))));
    }

    private void PlaceBadge()
    {
        _badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = _region.Width;
        Canvas.SetLeft(_badge, Math.Max(0, w - _badge.DesiredSize.Width - 6));
        Canvas.SetTop(_badge, 6);
        Panel.SetZIndex(_badge, 1000);
    }

    /// <summary>
    /// 덮어쓴 내용만 화면 물리 픽셀 크기의 이미지로 그린다 (상태 표시는 빼고).
    /// 오버레이는 캡처에서 제외돼서 일반 스크린샷에 안 찍히므로, 저장 기능에서 원본 위에 합성할 때 쓴다.
    /// </summary>
    public BitmapSource RenderBlocks()
    {
        var oldTransform = _root.RenderTransform;
        var badge = _badge.Visibility;
        _root.RenderTransform = Transform.Identity;
        _badge.Visibility = Visibility.Collapsed;
        try
        {
            _root.Measure(new Size(_region.Width, _region.Height));
            _root.Arrange(new Rect(0, 0, _region.Width, _region.Height));
            _root.UpdateLayout();
            var rtb = new RenderTargetBitmap(Math.Max(1, _region.Width), Math.Max(1, _region.Height), 96, 96, PixelFormats.Pbgra32);
            rtb.Render(_root);
            rtb.Freeze();
            return rtb;
        }
        finally
        {
            _root.RenderTransform = oldTransform;
            _badge.Visibility = badge;
            _root.UpdateLayout();
        }
    }

    /// <summary>번역 대기 중인 블록들을 원문 위에 반투명하게 깔아 둔다.</summary>
    public void SetBlocks(IReadOnlyList<OverlayBlock> specs)
    {
        foreach (var b in _blocks) { _root.Children.Remove(b.Box); if (b.Eraser != null) _root.Children.Remove(b.Eraser); }
        _blocks.Clear();
        foreach (var spec in specs)
        {
            if (spec.Eraser != null)
            {
                // 만화 식자: 번역이 도착하기 전까지는 원문을 그대로 보여 준다
                var eraser = new Image { Source = spec.Eraser, Width = spec.EraserBox.Width, Height = spec.EraserBox.Height, Visibility = Visibility.Hidden };
                Canvas.SetLeft(eraser, spec.EraserBox.X);
                Canvas.SetTop(eraser, spec.EraserBox.Y);
                Panel.SetZIndex(eraser, 0); // 지우개는 항상 모든 번역 글자 아래에
                _root.Children.Add(eraser);
                // 글자는 영역(spec.Box) 안에만 쓰고, 바깥 여백은 테두리가 잘리지 않게 둔 자리 (spec.LineHeight = 최대 글자 크기)
                var inset = Math.Ceiling(spec.LineHeight * Math.Max(0.05, spec.HaloFrac)) + 1;
                var halo = new HaloText
                {
                    Fill = Frozen(spec.Foreground), HaloBrush = Frozen(spec.Halo), Inset = inset,
                    Width = spec.Box.Width + 2 * inset, Height = spec.Box.Height + 2 * inset,
                    ClipToBounds = true, Visibility = Visibility.Hidden,
                };
                Canvas.SetLeft(halo, spec.Box.X - inset);
                Canvas.SetTop(halo, spec.Box.Y - inset);
                Panel.SetZIndex(halo, 1);
                _root.Children.Add(halo);
                _blocks.Add((spec, halo, null, eraser));
                continue;
            }

            var pad = Math.Max(2, spec.LineHeight * 0.18);
            var r = spec.Box;
            r.Inflate(pad, pad);
            var text = new TextBlock
            {
                FontFamily = Font,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(spec.Foreground),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(pad * 0.5, 0, pad * 0.5, 0),
            };
            var box = new Border
            {
                Background = new SolidColorBrush(spec.Background),
                CornerRadius = new CornerRadius(Math.Min(4, pad)),
                Width = r.Width,
                Height = r.Height,
                Opacity = 0.55,
                Child = text,
            };
            Canvas.SetLeft(box, r.X);
            Canvas.SetTop(box, r.Y);
            _root.Children.Add(box);
            _blocks.Add((spec, box, text, null));
        }
    }

    /// <summary>번역이 도착한 블록을 불투명하게 바꾸고, 영역에 맞는 가장 큰 글자 크기로 쓴다.</summary>
    public void SetText(int index, string translated)
    {
        if (index < 0 || index >= _blocks.Count) return;
        var (spec, box, text, eraser) = _blocks[index];
        if (eraser != null && box is HaloText halo)
        {
            // 번역이 비어 오면 원문을 지우지 않고 그대로 둔다 (빈 말풍선보다 원문이 낫다)
            if (string.IsNullOrWhiteSpace(translated)) return;
            // 원문보다 조금 작은 글자로, 말풍선 둘레에 여백을 남기고 (spec.LineHeight = 이 말풍선의 최대 글자 크기, MangaTypeset.Fit), 영역 밖으로는 절대 안 나가게
            var placed = MangaTypeset.Fit(translated, spec.Box.Width, spec.Box.Height, spec.Shape, spec.LineHeight, spec.Rows);
            var fs = placed.Size;
            halo.Set(placed.Text, fs, fs * MangaTypeset.LineGap, fs * spec.HaloFrac, placed.Top, placed.Centers);
            eraser.Visibility = Visibility.Visible;
            halo.Visibility = Visibility.Visible;
            return;
        }
        if (text == null) return;
        var innerW = Math.Max(10, box.Width - text.Margin.Left - text.Margin.Right);
        var size = FitFontSize(translated, innerW, box.Height, spec.LineHeight, out var neededH);
        text.FontSize = size;
        text.Text = translated;
        if (neededH > box.Height) box.Height = neededH + 2; // 아주 길면 아래로 늘린다
        box.Opacity = 1;
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static double FitFontSize(string s, double maxW, double maxH, double lineH, out double neededH)
    {
        double lo = 9, hi = Math.Clamp(lineH * 1.0, 10, 72);
        double Measure(double size) => new FormattedText(s, Ko, FlowDirection.LeftToRight, Face, size, Brushes.Black, 1.0)
        { MaxTextWidth = maxW, Trimming = TextTrimming.None }.Height;

        if (Measure(hi) <= maxH) { neededH = Measure(hi); return hi; }
        for (var i = 0; i < 12; i++)
        {
            var mid = (lo + hi) / 2;
            if (Measure(mid) <= maxH) lo = mid; else hi = mid;
        }
        neededH = Measure(lo);
        return lo;
    }
}

/// <summary>간단한 일회성 지연 실행 (UI 스레드).</summary>
internal sealed class DispatcherTimerLite
{
    private readonly System.Windows.Threading.DispatcherTimer _t;
    private DispatcherTimerLite(int ms, Action a)
    {
        _t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        _t.Tick += (_, _) => { _t.Stop(); a(); };
        _t.Start();
    }
    public static DispatcherTimerLite After(int ms, Action a) => new(ms, a);
    public void Stop() => _t.Stop();
}
