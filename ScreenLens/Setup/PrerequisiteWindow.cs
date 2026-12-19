using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScreenLens.Settings;

namespace ScreenLens.Setup;

/// <summary>
/// 구성 요소 확인 화면. 항목마다 상태(설치됨/없음), 필요한 이유, 설치 링크, 자동 설치 버튼을 보여 준다.
/// </summary>
internal sealed class PrerequisiteWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Action _openSettings;
    private readonly StackPanel _list = new();
    private readonly TextBlock _summary = new() { FontSize = 13, Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap };
    private static readonly FontFamily Font = new("Malgun Gothic");

    /// <summary>창을 닫을 때 모든 필수 항목이 갖춰져 있었는지.</summary>
    public bool AllOk { get; private set; }

    public PrerequisiteWindow(AppSettings settings, Action openSettings)
    {
        _settings = settings;
        _openSettings = openSettings;
        Title = "ScreenLens · 구성 요소 확인";
        Width = 620;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = Font;

        var recheck = new Button { Content = "다시 확인", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        recheck.Click += (_, _) => Refresh();
        var close = new Button { Content = "계속", Padding = new Thickness(18, 6, 18, 6), IsDefault = true };
        close.Click += (_, _) => Close();
        Closed += (_, _) => _download?.Cancel(); // 받던 파일은 '.part'로 남아 다음에 이어서 받는다

        // 번역 방식: 내장 번역은 파일을 내려받고, 내 API 키로 번역하면 번역 모델을 받지 않는다
        var local = new RadioButton { GroupName = "provider", IsChecked = settings.Provider == AppSettings.ProviderLocal, Margin = new Thickness(0, 0, 0, 6) };
        var api = new RadioButton { GroupName = "provider", IsChecked = settings.Provider != AppSettings.ProviderLocal };
        local.Content = Choice("내장 번역 (무료, 인터넷 없이)",
            "처음 한 번만 받아요. NVIDIA GPU가 있으면 GPU용 약 2.7GB, 없으면 CPU용 약 1.2GB를 받아요.\n" +
            "한 페이지 번역은 GPU 약 1.5초, CPU 약 4초(3~8초) 걸려요.");
        api.Content = Choice("내 API 키로 번역 (Claude · GPT · Gemini)",
            "번역 파일을 받지 않아요. 번역할 때 인터넷이 필요하고 사용한 만큼 요금이 나가요. 회사는 설정 > 번역 엔진에서 고르세요.");
        void Pick(string provider)
        {
            if (_settings.Provider == provider || _downloading) return;
            _settings.Provider = provider;
            _settings.Save();
            Refresh();
        }
        local.Checked += (_, _) => Pick(AppSettings.ProviderLocal);
        // API를 누르면 아직 내장 번역이던 경우에만 Claude로 바꾸고, 이미 고른 회사(GPT·Gemini)는 그대로 둔다
        api.Checked += (_, _) => { if (_settings.Provider == AppSettings.ProviderLocal) Pick(AppSettings.ProviderClaude); };
        _choice = new StackPanel { Children = { local, api } };

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = "번역 방식", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) },
                _choice,
                new TextBlock { Text = "필요한 구성 요소", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) },
                _summary,
                _progress,
                _list,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 16, 0, 0),
                    Children = { recheck, close },
                },
            },
        };
        Activated += (_, _) => Refresh(); // 설정 창이나 Windows 설정에서 돌아오면 자동으로 다시 확인
        Refresh();
    }

    private static UIElement Choice(string title, string why) => new StackPanel
    {
        Children =
        {
            new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold },
            new TextBlock { Text = why, FontSize = 12, Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, MaxWidth = 540 },
        },
    };

    private readonly StackPanel _choice;
    private readonly ProgressBar _progress = new() { Height = 8, Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed, Maximum = 1 };
    private CancellationTokenSource? _download;
    private bool _downloading;

    /// <summary>항목의 파일들을 내려받는다. 같은 버튼을 다시 누르면 멈춘다 (다음에 이어서 받는다).</summary>
    private async void Download(string[] packs)
    {
        if (_downloading) { _download?.Cancel(); return; }
        // 어느 '내려받기'를 눌러도 지금 설정에 필요한 파일(만화 인식 + 내장 번역)을 한 번에 받는다.
        // 하나만 받고 다른 하나를 빠뜨리면, 만화 인식 모델이 없을 때처럼 조용히 예전 방식으로 돌아가 버린다.
        packs = packs.Concat(Downloads.MangaPacks(_settings)).Concat(Downloads.TranslatePacks(_settings)).Distinct().ToArray();
        var files = Downloads.Missing(_settings, packs);
        if (files.Count == 0) { Refresh(); return; }
        _downloading = true;
        _download = new CancellationTokenSource();
        _choice.IsEnabled = false;
        _progress.Visibility = Visibility.Visible;
        _progress.Value = 0;
        _summary.Text = $"내려받는 중… 0 / {Downloads.Gb(Downloads.Bytes(files))}";
        Refresh(keepSummary: true);
        try
        {
            var progress = new Progress<(long done, long total)>(p =>
            {
                _progress.Value = p.total == 0 ? 1 : (double)p.done / p.total;
                _summary.Text = $"내려받는 중… {Downloads.Gb(p.done)} / {Downloads.Gb(p.total)} ({_progress.Value:P0}) · 버튼을 다시 누르면 멈춰요";
            });
            await Downloads.DownloadAsync(_settings, files, progress, _download.Token);
            _downloading = false;
            Downloaded?.Invoke();
        }
        catch (OperationCanceledException) { _downloading = false; }
        catch (Exception e)
        {
            _downloading = false;
            MessageBox.Show(this, "내려받지 못했어요: " + e.Message + "\n\n인터넷 연결을 확인하고 다시 눌러 주세요. 받은 부분부터 이어서 받아요.",
                "ScreenLens", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _downloading = false;
            _choice.IsEnabled = true;
            _progress.Visibility = Visibility.Collapsed;
            Refresh();
        }
    }

    /// <summary>내려받기를 마쳤을 때 (앱이 새 파일로 번역 모델·만화 모델을 다시 불러오게).</summary>
    public event Action? Downloaded;

    private void Refresh() => Refresh(keepSummary: false);

    private void Refresh(bool keepSummary)
    {
        if (_installing) return; // 설치 중 안내 문구를 덮어쓰지 않는다
        if (_downloading && !keepSummary) return;
        var items = Prerequisites.Check(_settings);
        var required = items.Where(i => i.Required).ToList();
        var optional = items.Where(i => !i.Required).ToList();
        AllOk = required.All(i => i.Ok);
        var missing = required.Count(i => !i.Ok);
        if (!keepSummary) _summary.Text = missing == 0
            ? (Native.Hotkey.Parse(_settings.KeyRegion) is { } rk
                ? $"준비됐어요. {rk} 키로 화면을 번역할 수 있어요."
                : "준비됐어요. 트레이 아이콘 메뉴로 화면을 번역할 수 있어요.")
            : $"{missing}개가 더 필요해요. 아래 안내대로 설치한 뒤 '다시 확인'을 눌러 주세요.";

        _list.Children.Clear();
        _adminShown = false;
        foreach (var item in required) _list.Children.Add(Row(item));
        if (optional.Count > 0) _list.Children.Add(OptionalSection(optional));
    }

    private bool _adminShown; // 관리자 설치 버튼은 목록에서 한 번만 보여 준다 (누르면 빠진 언어팩을 모두 설치)

    /// <summary>선택 항목은 접어 두고, 펼치면 상태와 설명을 보여 준다.</summary>
    private UIElement OptionalSection(List<Prereq> optional)
    {
        var inner = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var o in optional) inner.Children.Add(Row(o));
        var missingCount = optional.Count(o => !o.Ok);
        return new Expander
        {
            Header = missingCount == 0 ? "선택 항목 (모두 준비됨)" : $"선택 항목 ({missingCount}개 없음)",
            FontSize = 13,
            Margin = new Thickness(0, 4, 0, 0),
            Content = inner,
        };
    }

    private UIElement Row(Prereq p)
    {
        var mark = new TextBlock
        {
            Text = p.Ok ? "✔" : "✖",
            FontSize = 15,
            Width = 24,
            Foreground = new SolidColorBrush(p.Ok ? Color.FromRgb(0x2E, 0x7D, 0x32) : Color.FromRgb(0xC6, 0x28, 0x28)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var text = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = p.Title, FontSize = 13, FontWeight = p.Ok ? FontWeights.Normal : FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
            },
        };

        // 설명은 준비된 항목에도 항상 보여 준다 (이 구성 요소가 무엇을 하는지)
        text.Children.Add(new TextBlock { Text = p.Why, FontSize = 12, Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });

        if (!p.Ok)
        {
            var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            if (p.DownloadPacks is { } packs)
                buttons.Children.Add(Btn(_downloading ? "멈추기" : "내려받기", () => Download(packs)));
            if (p.AdminFixCommand != null && !_adminShown)
            {
                _adminShown = true;
                buttons.Children.Add(Btn("언어팩 자동 설치 (관리자)", () => RunAdmin(p.AdminFixCommand)));
            }
            if (p.OffersRestart)
                buttons.Children.Add(Btn("지금 다시 시작", RestartWindows));
            if (p.OpensSettings)
                buttons.Children.Add(Btn("키 입력하기", _openSettings));
            if (p.HelpUrl != null)
                buttons.Children.Add(Btn(p.HelpLabel ?? "설치 안내", () => Open(p.HelpUrl)));
            text.Children.Add(buttons);
        }

        var grid = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(mark, Dock.Left);
        grid.Children.Add(mark);
        grid.Children.Add(text);
        return grid;
    }

    private static Button Btn(string label, Action a)
    {
        var b = new Button { Content = label, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0), FontSize = 12 };
        b.Click += (_, _) => a();
        return b;
    }

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show("링크를 열지 못했어요: " + e.Message); }
    }

    private bool _installing;

    /// <summary>
    /// 빠진 언어팩을 관리자 PowerShell 한 번으로 모두 설치한다. 결과(성공·재시작 필요·오류)는 임시 파일에 받아서
    /// 창이 닫혀도 사용자에게 정확히 알려 준다.
    /// </summary>
    private async void RunAdmin(string _)
    {
        if (_installing) return;
        var commands = Prerequisites.Check(_settings).Where(i => !i.Ok && i.AdminFixCommand != null).SelectMany(i => i.AdminFixCommand!.Split("; ")).ToList();
        if (commands.Count == 0) { Refresh(); return; }

        var log = Path.Combine(Path.GetTempPath(), $"screenlens_install_{Guid.NewGuid():N}.txt");
        var script = new StringBuilder();
        script.AppendLine("$ErrorActionPreference = 'Stop'; $out = @()");
        foreach (var c in commands)
        {
            script.AppendLine("try { $r = " + c + "; $out += ('OK ' + $r.RestartNeeded) } catch { $out += ('ERR ' + $_.Exception.Message) }");
        }
        script.AppendLine($"$out | Out-File -FilePath '{log}' -Encoding utf8");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));

        _installing = true;
        _summary.Text = "언어팩을 내려받아 설치하는 중이에요… (1~3분 걸릴 수 있어요)";
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}")
            {
                UseShellExecute = true,
                Verb = "runas", // Windows가 관리자 권한 확인 창을 띄운다
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var proc = Process.Start(psi);
            if (proc != null) await proc.WaitForExitAsync();

            var lines = File.Exists(log) ? File.ReadAllLines(log).Where(l => l.Length > 0).ToList() : [];
            try { File.Delete(log); } catch { }
            Refresh();

            var errors = lines.Where(l => l.StartsWith("ERR")).Select(l => l[4..]).ToList();
            var stillMissing = Prerequisites.Check(_settings).Any(i => !i.Ok && i.AdminFixCommand != null);
            if (errors.Count > 0)
            {
                MessageBox.Show(this, "설치 중 오류가 났어요:\n\n" + string.Join("\n", errors) +
                    "\n\nWindows 업데이트를 마치고(재시작 포함) 다시 시도해 보세요.", "ScreenLens", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (stillMissing)
            {
                var restartNeeded = lines.Any(l => l.Contains("True")) || Prerequisites.RebootPending();
                if (restartNeeded &&
                    MessageBox.Show(this, "언어팩 설치는 접수됐지만 Windows를 다시 시작해야 마무리돼요.\n지금 다시 시작할까요? (열려 있는 작업을 먼저 저장하세요)",
                        "ScreenLens", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                    RestartNow();
                else if (!restartNeeded)
                    MessageBox.Show(this, "설치는 끝났지만 아직 인식되지 않아요. ScreenLens를 종료했다가 다시 실행해 보세요.", "ScreenLens");
            }
        }
        catch (Win32Exception) { /* 사용자가 관리자 권한 확인을 취소함 */ }
        catch (Exception e) { MessageBox.Show(this, "설치를 시작하지 못했어요: " + e.Message, "ScreenLens"); }
        finally { _installing = false; Refresh(); }
    }

    private void RestartWindows()
    {
        if (MessageBox.Show(this, "Windows를 지금 다시 시작할까요?\n열려 있는 작업을 먼저 저장하세요.", "ScreenLens",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            RestartNow();
    }

    private static void RestartNow() =>
        Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 5 /c \"ScreenLens: 언어팩 설치를 마무리하기 위해 다시 시작합니다.\"")
        { UseShellExecute = false, CreateNoWindow = true });
}
