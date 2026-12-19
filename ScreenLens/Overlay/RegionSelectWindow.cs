using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using ScreenLens.Capture;
using ScreenLens.Native;

namespace ScreenLens.Overlay;

/// <summary>
/// 단축키를 누른 순간의 화면을 멈춰서 보여 주고, 번역할 영역을 드래그로 고르게 한다.
/// Enter 또는 드래그 없이 클릭하면 모니터 전체, Esc 또는 오른쪽 클릭이면 취소.
/// </summary>
internal sealed class RegionSelectWindow : Window
{
    private readonly Win32.RECT _monitor;
    private readonly TaskCompletionSource<Win32.RECT?> _result = new();
    private readonly RectangleGeometry _hole = new(Rect.Empty);
    private readonly Rectangle _frame;
    private readonly Canvas _canvas = new();
    private Point? _start;
    private double _scale = 1;

    private RegionSelectWindow(PixelBuffer shot, Win32.RECT monitor)
    {
        _monitor = monitor;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        Background = Brushes.Black;
        Title = "번역할 영역 선택";

        var dim = new GeometryGroup { FillRule = FillRule.EvenOdd };
        dim.Children.Add(new RectangleGeometry(new Rect(0, 0, 100000, 100000)));
        dim.Children.Add(_hole);

        _frame = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x21, 0x96, 0xF3)),
            StrokeThickness = 2,
            Visibility = Visibility.Collapsed,
        };

        var hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x20, 0x20, 0x20)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 8, 14, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 24, 0, 0),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "드래그해서 번역할 영역을 고르세요   ·   Enter: 화면 전체   ·   Esc: 취소",
                Foreground = Brushes.White,
                FontSize = 15,
                FontFamily = new FontFamily("Malgun Gothic"),
            },
        };

        _canvas.Children.Add(_frame);
        Content = new Grid
        {
            Children =
            {
                new Image { Source = shot.ToBitmapSource(), Stretch = Stretch.Fill },
                new Path { Data = dim, Fill = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)), IsHitTestVisible = false },
                _canvas,
                hint,
            },
        };
        _canvas.Background = Brushes.Transparent; // 마우스 이벤트를 받기 위해

        MouseLeftButtonDown += OnDown;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnUp;
        MouseRightButtonDown += (_, _) => Finish(null);
        KeyDown += OnKey;
        Deactivated += (_, _) => { if (IsVisible) Finish(null); };
    }

    /// <returns>고른 영역(화면 물리 픽셀), 취소하면 null.</returns>
    public static Task<Win32.RECT?> PickAsync(PixelBuffer shot, Win32.RECT monitor)
    {
        var w = new RegionSelectWindow(shot, monitor);
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        w.Show();
        Win32.PlaceTopmost(hwnd, monitor);
        w._scale = Win32.ScaleOf(hwnd);
        w.Activate();
        w.Focus();
        return w._result.Task;
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        _start = e.GetPosition(this);
        CaptureMouse();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_start is not { } s) return;
        var r = new Rect(s, e.GetPosition(this));
        _hole.Rect = r;
        Canvas.SetLeft(_frame, r.X); Canvas.SetTop(_frame, r.Y);
        _frame.Width = r.Width; _frame.Height = r.Height;
        _frame.Visibility = Visibility.Visible;
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        ReleaseMouseCapture();
        if (_start is not { } s) return;
        _start = null;
        var r = new Rect(s, e.GetPosition(this));
        // 거의 움직이지 않았으면 클릭으로 보고 화면 전체
        if (r.Width * _scale < 8 || r.Height * _scale < 8) { Finish(_monitor); return; }
        Finish(new Win32.RECT
        {
            Left = _monitor.Left + (int)Math.Round(r.Left * _scale),
            Top = _monitor.Top + (int)Math.Round(r.Top * _scale),
            Right = _monitor.Left + (int)Math.Round(r.Right * _scale),
            Bottom = _monitor.Top + (int)Math.Round(r.Bottom * _scale),
        });
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Finish(null);
        else if (e.Key == Key.Enter) Finish(_monitor);
    }

    private void Finish(Win32.RECT? r)
    {
        if (_result.Task.IsCompleted) return;
        Hide();
        _result.TrySetResult(r);
        Close();
    }
}
