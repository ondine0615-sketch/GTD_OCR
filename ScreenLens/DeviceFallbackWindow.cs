using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScreenLens;

/// <summary>
/// 번역 장치를 띄우지 못했을 때 이유를 설명하고, 한 단계 낮은 장치로 내린다고 알리는 창.
/// 확인을 누르면 호출한 쪽이 설정을 한 단계 내리고 다시 번역한다.
/// </summary>
internal sealed class DeviceFallbackWindow : Window
{
    private DeviceFallbackWindow(string reason, string from, string to)
    {
        Title = "ScreenLens — 번역 장치";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = true;
        FontFamily = new FontFamily("Malgun Gothic");

        var ok = new Button
        {
            Content = "확인", IsDefault = true, Width = 90, Padding = new Thickness(0, 5, 0, 5),
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0),
        };
        ok.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = $"{from}(으)로 번역하지 못했어요", FontSize = 15, FontWeight = FontWeights.Bold },
                new TextBlock { Text = "이유", Foreground = Brushes.Gray, Margin = new Thickness(0, 14, 0, 4) },
                new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF4)),
                    CornerRadius = new CornerRadius(4), Padding = new Thickness(10),
                    Child = new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap },
                },
                new TextBlock
                {
                    Text = $"한 단계 내립니다: {from} → {to}",
                    FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 2), TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock
                {
                    Text = "확인을 누르면 바꾼 장치로 바로 다시 번역해요. 나중에 설정의 '번역 장치'에서 다시 올릴 수 있어요.",
                    Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                },
                ok,
            },
        };
    }

    public static void ShowFor(string reason, string from, string to) =>
        new DeviceFallbackWindow(reason, from, to).ShowDialog();

    /// <summary>개발용: 창을 띄우지 않고 그림 파일로 저장한다.</summary>
    public static void RenderPng(string reason, string from, string to, string path)
    {
        var w = new DeviceFallbackWindow(reason, from, to);
        var root = (FrameworkElement)w.Content;
        w.Content = null;
        var host = new Border { Background = Brushes.White, Width = 460, Child = root };
        host.Measure(new Size(460, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(460, (int)host.DesiredSize.Height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(host);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var f = System.IO.File.Create(path);
        enc.Save(f);
        w.Close();
    }
}
