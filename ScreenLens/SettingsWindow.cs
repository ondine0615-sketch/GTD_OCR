using ScreenLens.Translate;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ScreenLens.Settings;

namespace ScreenLens;

/// <summary>
/// 설정 창 (시안 2026-12-19): 왼쪽 메뉴로 페이지를 나누고, 번역 엔진은 카드로, 속도는 세 단계로 고른다.
/// 세부 장치와 Claude 모델은 "고급"에 둔다. 저장 한 번으로 모든 페이지의 값을 함께 저장한다.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private static readonly Brush BgPanel = B("#1f2023"), BgLine = B("#34353a"), BgControl = B("#2a2c31"), BgEdge = B("#42434a");
    private static readonly Brush FgText = B("#ececee"), FgDim = B("#a9aab1"), Accent = B("#6ea8fe"), AccentBg = B("#263246"), OnAccent = B("#10203a");
    private static readonly Brush Warn = B("#ff8a80");

    private static readonly string[] PageNames = ["번역", "글자 읽기", "단축키", "용어집", "구성 요소"];
    private readonly Dictionary<string, UIElement> _pages = new();
    private readonly Dictionary<string, Border> _navs = new();

    public SettingsWindow(AppSettings s, Action onSaved, Action openPrereqs)
    {
        Title = "ScreenLens 설정";
        Width = 720;
        Height = 720;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Malgun Gothic");
        FontSize = 13;
        Background = BgPanel;
        Foreground = FgText;
        // 드롭다운과 입력 칸이 밝은 기본 색으로 나오지 않도록, 이 창 안에서만 시스템 색을 어둡게 바꾼다
        Resources.Add(SystemColors.WindowBrushKey, BgControl);
        Resources.Add(SystemColors.WindowTextBrushKey, FgText);
        Resources.Add(SystemColors.ControlBrushKey, BgControl);
        Resources.Add(SystemColors.ControlTextBrushKey, FgText);
        Resources.Add(SystemColors.HighlightBrushKey, AccentBg);
        Resources.Add(SystemColors.HighlightTextBrushKey, FgText);

        // 저장 전까지 바뀌는 값. 저장할 때 설정 파일에 옮긴다.
        var provider = s.Provider;
        var device = s.Device;
        var fastModel = s.ClaudeModel == AppSettings.ModelFast;
        var keyBoxes = new Dictionary<string, PasswordBox>();
        var keyProblem = new TextBlock { Foreground = Warn, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        // 아래 지역 함수들이 쓰는 칸은 먼저 만들어 둔다 (지역 함수 호출 전에 할당돼야 한다)
        var keyPanels = new Dictionary<string, UIElement>();
        // 속도 설명은 창 아래쪽(저장 버튼 위)에 둔다. 번역 페이지에서만 보인다.
        var speedNote = Note("");
        speedNote.Margin = new Thickness(0);
        var speedDesc = new Border
        {
            Background = BgControl, BorderBrush = BgEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(24, 0, 24, 14), Child = speedNote,
        };
        // 선택지는 드롭다운 대신 카드 목록으로 보인다 (기본 드롭다운은 테마 때문에 어두운 창에서 글자가 안 보인다)
        var devList = new StackPanel { Margin = new Thickness(0, 2, 0, 10) };
        var devCards = new Dictionary<string, Border>();
        var ocrList = new StackPanel { Margin = new Thickness(0, 4, 0, 12) };
        var ocrCards = new Dictionary<string, Border>();
        var ocrSel = s.OcrMode;
        var curPage = "번역";
        // 위치는 아래에서 채운다 (엔진 카드를 만들 때 바로 보이기 설정을 적용하므로 먼저 있어야 한다)
        var speedSection = new StackPanel();
        var claudeModelBlock = new StackPanel();

        var gpuGb = DevicePlan.NvidiaVramGb();
        var autoPick = DevicePlan.Choose(new AppSettings { Device = AppSettings.DeviceAuto }).Label;
        var hwText = (gpuGb > 0 ? $"이 PC: NVIDIA GPU {gpuGb:0.#}GB" : "이 PC: NVIDIA GPU 없음")
                     + $", CPU {Environment.ProcessorCount}스레드 → 자동이면 '{autoPick}'";

        // ===== 번역 페이지: 엔진 카드, API 키, 속도 세 단계, 고급 =====
        var engineRow = new UniformGrid { Columns = 4 };
        var engineCards = new Dictionary<string, Border>();
        void AddEngine(string tag, string name, string sub)
        {
            var card = Card(name, sub);
            card.MouseLeftButtonUp += (_, _) => { provider = tag; RefreshEngine(); };
            engineCards[tag] = card;
            engineRow.Children.Add(card);
        }
        AddEngine(AppSettings.ProviderLocal, "내장 번역", "무료, 오프라인");
        AddEngine(AppSettings.ProviderClaude, "Claude", "API 키 필요");
        AddEngine(AppSettings.ProviderGpt, "GPT", "API 키 필요");
        AddEngine(AppSettings.ProviderGemini, "Gemini", "API 키 필요");

        // 고른 번역 회사의 키 칸만 보인다
        StackPanel KeyBlock(string id, string site, string url)
        {
            var box = new PasswordBox
            {
                Margin = new Thickness(0, 4, 0, 4), Padding = new Thickness(6, 4, 6, 4),
                Background = BgControl, Foreground = FgText, BorderBrush = BgEdge,
            };
            keyBoxes[id] = box;
            var hint = Note(string.IsNullOrWhiteSpace(s.KeyFor(id))
                ? $"{url} 에서 발급한 API 키를 붙여 넣으세요."
                : "저장된 키가 있어요. 바꾸려면 새 키를 입력하세요.");
            var panel = new StackPanel { Children = { new TextBlock { Text = $"{site} API 키", FontWeight = FontWeights.SemiBold }, box, hint } };
            keyPanels[id] = panel;
            return panel;
        }
        var keyArea = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        keyArea.Children.Add(KeyBlock(AppSettings.ProviderClaude, "Claude", "platform.claude.com/settings/keys"));
        keyArea.Children.Add(KeyBlock(AppSettings.ProviderGpt, "GPT (OpenAI)", "platform.openai.com/api-keys"));
        keyArea.Children.Add(KeyBlock(AppSettings.ProviderGemini, "Gemini (Google)", "aistudio.google.com/apikey"));

        // 속도와 품질: 자동 / 가장 빠르게 / 최고 품질 (고품질 모델 파일이 있을 때만)
        var hasBig = Translate.DevicePlan.HasBigModels(s);
        if (!hasBig && device == AppSettings.DeviceGpu) device = AppSettings.DeviceAuto;
        var speedRow = new UniformGrid { Columns = hasBig ? 3 : 2 };
        var speedSegs = new Dictionary<string, Border>();
        void AddSpeed(string tag, string label)
        {
            var seg = new Border
            {
                Tag = tag, Cursor = Cursors.Hand, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 9, 8, 9), Margin = new Thickness(0, 0, 6, 0),
                Child = new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Center },
            };
            seg.MouseLeftButtonUp += (_, _) => { device = tag; RefreshSpeed(); };
            speedSegs[tag] = seg;
            speedRow.Children.Add(seg);
        }
        AddSpeed(AppSettings.DeviceAuto, "자동 (추천)");
        AddSpeed(AppSettings.DeviceGpuFast, "가장 빠르게");
        if (hasBig) AddSpeed(AppSettings.DeviceGpu, "최고 품질");

        // 고급: 장치 여섯 가지와 Claude 모델
        var advToggle = new TextBlock { Text = "고급 설정 ▸", Foreground = FgDim, Cursor = Cursors.Hand, Margin = new Thickness(0, 12, 0, 8) };
        var advBody = new StackPanel { Visibility = Visibility.Collapsed };
        foreach (var (tag, label) in new[]
                 {
                     (AppSettings.DeviceAuto, "자동 — GPU가 있으면 GPU, 없으면 CPU"),
                     (AppSettings.DeviceGpuSmall, "GPU · 빠른 모델 (추천)"),
                     (AppSettings.DeviceGpuFast, "GPU · 빠른 모델 가벼운 버전 (가장 빠르게)"),
                     (AppSettings.DeviceGpu, "GPU · 고품질 모델 (느림)"),
                     (AppSettings.DeviceCpuFast, "CPU · 빠른 모델 가벼운 버전"),
                     (AppSettings.DeviceCpu, "CPU · 빠른 모델 (품질 우선)"),
                 })
        {
            if (tag == AppSettings.DeviceGpu && !hasBig) continue;
            var c = Card(label, "");
            c.Margin = new Thickness(0, 0, 0, 6);
            c.Padding = new Thickness(12, 7, 12, 7);
            c.MouseLeftButtonUp += (_, _) => { device = tag; RefreshSpeed(); };
            devCards[tag] = c;
            devList.Children.Add(c);
        }
        var claudeRow = new UniformGrid { Columns = 2 };
        var claudeAcc = Card("정확 우선", "Claude Opus 5.5");
        var claudeFast = Card("속도 우선", "Claude Haiku 5.5 (더 싸고 빠름)");
        claudeAcc.MouseLeftButtonUp += (_, _) => { fastModel = false; RefreshClaude(); };
        claudeFast.MouseLeftButtonUp += (_, _) => { fastModel = true; RefreshClaude(); };
        claudeRow.Children.Add(claudeAcc);
        claudeRow.Children.Add(claudeFast);
        advBody.Children.Add(Note("번역 장치 (내장 번역)"));
        advBody.Children.Add(devList);
        claudeModelBlock.Margin = new Thickness(0, 4, 0, 0);
        claudeModelBlock.Children.Add(new TextBlock { Text = "Claude 모델", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 6) });
        claudeModelBlock.Children.Add(claudeRow);

        advToggle.MouseLeftButtonUp += (_, _) =>
        {
            var open = advBody.Visibility != Visibility.Visible;
            advBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            advToggle.Text = open ? "고급 설정 ▾" : "고급 설정 ▸";
        };

        var enginePage = new StackPanel();
        enginePage.Children.Add(Heading("번역 엔진"));
        enginePage.Children.Add(engineRow);
        enginePage.Children.Add(new Border { Height = 12 });
        enginePage.Children.Add(keyArea);
        enginePage.Children.Add(claudeModelBlock);
        speedSection.Children.Add(Heading("속도와 품질"));
        speedSection.Children.Add(speedRow);
        speedSection.Children.Add(advToggle);
        speedSection.Children.Add(advBody);
        enginePage.Children.Add(speedSection);
        _pages["번역"] = enginePage;

        // ===== 글자 읽기 페이지 =====
        foreach (var (tag, label) in new[]
                 {
                     (AppSettings.OcrAuto, "자동 — 말풍선이 보이면 만화 전용, 아니면 일반 화면용"),
                     (AppSettings.OcrManga, "항상 만화 전용 (일본어 만화)"),
                     (AppSettings.OcrScreen, "항상 일반 화면용 (Windows OCR)"),
                 })
        {
            var c = Card(label, "");
            c.Margin = new Thickness(0, 0, 0, 6);
            c.MouseLeftButtonUp += (_, _) => { ocrSel = tag; RefreshOcr(); };
            ocrCards[tag] = c;
            ocrList.Children.Add(c);
        }
        _pages["글자 읽기"] = new StackPanel
        {
            Children =
            {
                Heading("글자 읽기 방식"),
                Note("화면에서 글자를 찾아 읽는 방식이에요. 자동을 권장해요."),
                ocrList,
            },
        };

        // ===== 단축키 페이지 =====
        var kRegion = KeyBox(s.KeyRegion, keyProblem);
        var kPin = KeyBox(s.KeyPin, keyProblem);
        var kClear = KeyBox(s.KeyClear, keyProblem);
        var kSave = KeyBox(s.KeySave, keyProblem);
        var kFull = KeyBox(s.KeyFull, keyProblem);
        var full = new CheckBox { Content = "전체 화면 번역 사용", IsChecked = s.FullScreenEnabled, VerticalAlignment = VerticalAlignment.Center, Foreground = FgText };
        var resetKeys = Btn("기본값으로 되돌리기");
        resetKeys.Margin = new Thickness(0, 10, 0, 0);
        resetKeys.HorizontalAlignment = HorizontalAlignment.Left;
        resetKeys.MouseLeftButtonUp += (_, _) =>
        {
            foreach (var (box, k) in new[]
                     {
                         (kRegion, AppSettings.DefaultKeyRegion), (kPin, AppSettings.DefaultKeyPin), (kClear, AppSettings.DefaultKeyClear),
                         (kSave, AppSettings.DefaultKeySave), (kFull, AppSettings.DefaultKeyFull),
                     })
                SetKey(box, k);
            keyProblem.Text = "";
        };
        _pages["단축키"] = new StackPanel
        {
            Children =
            {
                Heading("단축키"),
                Note("칸을 누르고 원하는 키를 누르세요. Delete = 사용 안 함, Esc = 취소. 여기 넣은 키는 ScreenLens가 켜져 있는 동안 다른 프로그램에서는 작동하지 않아요."),
                new Border { Height = 8 },
                KeyRow(new TextBlock { Text = "영역을 골라 번역", ToolTip = "번역은 그 창에 붙어서 유지돼요" }, kRegion),
                KeyRow(new TextBlock { Text = "영역 고정 — 페이지 넘기면 자동 번역", ToolTip = "한 번 더 누르면 고정이 풀려요" }, kPin),
                KeyRow(new TextBlock { Text = "앞에 있는 창의 번역 지우기" }, kClear),
                KeyRow(new TextBlock { Text = "번역 화면 저장", ToolTip = "일반 스크린샷에는 번역이 안 찍혀요" }, kSave),
                KeyRow(full, kFull),
                keyProblem,
                resetKeys,
            },
        };

        // ===== 용어집 · 구성 요소 페이지 =====
        var glossBtn = Btn("용어집 열기");
        glossBtn.HorizontalAlignment = HorizontalAlignment.Left;
        glossBtn.Margin = new Thickness(0, 10, 0, 0);
        glossBtn.MouseLeftButtonUp += (_, _) =>
        {
            Glossary.EnsureFile();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", Glossary.FilePath) { UseShellExecute = false });
        };
        _pages["용어집"] = new StackPanel
        {
            Children =
            {
                Heading("용어집"),
                Note("번역할 때 참고할 이름과 용어를 '일본어=한국어' 형식으로 한 줄씩 적어요. 파일을 고치면 다음 번역부터 반영돼요."),
                glossBtn,
            },
        };

        var prereqBtn = Btn("구성 요소 확인");
        prereqBtn.HorizontalAlignment = HorizontalAlignment.Left;
        prereqBtn.Margin = new Thickness(0, 10, 0, 0);
        prereqBtn.MouseLeftButtonUp += (_, _) => openPrereqs();
        _pages["구성 요소"] = new StackPanel
        {
            Children =
            {
                Heading("구성 요소"),
                Note("OCR 언어팩과 번역 모델이 준비됐는지 확인하고, 없으면 설치해요."),
                prereqBtn,
            },
        };

        // ===== 왼쪽 메뉴와 페이지 전환 =====
        void ShowPage(string name)
        {
            foreach (var (n, el) in _pages) el.Visibility = n == name ? Visibility.Visible : Visibility.Collapsed;
            curPage = name;
            RefreshVisibility();
            foreach (var (n, item) in _navs) NavMark(item, n == name);
        }

        var navPanel = new StackPanel { Margin = new Thickness(10, 14, 10, 10) };
        foreach (var name in PageNames)
        {
            var item = new Border
            {
                Cursor = Cursors.Hand, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(0, 0, 0, 2),
                Child = new TextBlock { Text = name },
            };
            item.MouseLeftButtonUp += (_, _) => ShowPage(name);
            _navs[name] = item;
            navPanel.Children.Add(item);
        }
        var nav = new Border { Width = 160, BorderBrush = BgLine, BorderThickness = new Thickness(0, 0, 1, 0), Child = navPanel };

        var pageHost = new Grid();
        foreach (var page in _pages.Values) pageHost.Children.Add(page);
        var scroll = new ScrollViewer
        {
            Content = pageHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(24, 16, 24, 16),
        };

        // ===== 저장 =====
        void Save()
        {
            // 같은 키를 두 기능에 넣으면 하나만 등록되므로 저장 전에 막는다
            var keys = new[] { ("영역 번역", kRegion), ("영역 고정", kPin), ("번역 지우기", kClear), ("번역 화면 저장", kSave), ("전체 화면 번역", kFull) }
                .Select(x => (Name: x.Item1, Value: (string)x.Item2.Tag)).Where(x => x.Value.Length > 0).ToList();
            if (keys.GroupBy(x => x.Value).FirstOrDefault(g => g.Count() > 1) is { } dup)
            {
                keyProblem.Text = $"{dup.Key} 키가 {string.Join(", ", dup.Select(x => x.Name))}에 같이 들어 있어요. 하나만 남겨 주세요.";
                ShowPage("단축키");
                return;
            }
            s.KeyRegion = (string)kRegion.Tag; s.KeyPin = (string)kPin.Tag; s.KeyClear = (string)kClear.Tag;
            s.KeySave = (string)kSave.Tag; s.KeyFull = (string)kFull.Tag;
            foreach (var (keyTag, box) in keyBoxes)
                if (!string.IsNullOrWhiteSpace(box.Password)) s.SetKey(keyTag, box.Password);
            s.Provider = provider;
            s.OcrMode = ocrSel;
            s.Device = device;
            s.ClaudeModel = fastModel ? AppSettings.ModelFast : AppSettings.ModelAccurate;
            s.FullScreenEnabled = full.IsChecked == true;
            s.Save();
            onSaved();
            Close();
        }

        var cancel = Btn("취소");
        cancel.MouseLeftButtonUp += (_, _) => Close();
        var save = Btn("저장", primary: true);
        save.MouseLeftButtonUp += (_, _) => Save();
        var footer = new Border
        {
            BorderBrush = BgLine, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(18, 12, 18, 12),
            Child = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } },
        };

        // 처음 화면 상태
        void RefreshEngine()
        {
            foreach (var (tag, card) in engineCards) Mark(card, tag == provider);
            foreach (var (tag, panel) in keyPanels) panel.Visibility = tag == provider ? Visibility.Visible : Visibility.Collapsed;
            RefreshVisibility();
        }
        void RefreshSpeed()
        {
            foreach (var (tag, seg) in speedSegs) Mark(seg, tag == device);
            speedNote.Text = device switch
            {
                AppSettings.DeviceAuto => hwText,
                AppSettings.DeviceGpuFast => "빠른 모델의 가벼운 버전을 GPU로 돌려요. 번역이 약 30% 빨라지고 품질은 조금 낮아요.",
                AppSettings.DeviceGpu => "고품질 모델을 GPU로 돌려요. 약 5배 느려요. NVIDIA 8GB 이상이 필요해요.",
                AppSettings.DeviceGpuSmall => "빠른 모델을 GPU로 돌려요. 빠르고 품질도 괜찮아요.",
                AppSettings.DeviceCpuFast => "GPU 없이 CPU로 돌려요. 빠른 모델의 가벼운 버전이라 CPU에서도 빠른 편이에요.",
                AppSettings.DeviceCpu => "GPU 없이 CPU로 돌려요. 빠른 모델의 원래 버전이라 품질은 더 좋지만, 가벼운 버전보다 약 1.5배 느려요.",
                _ => "",
            };
            foreach (var (tag, c) in devCards) Mark(c, tag == device);
        }
        void RefreshClaude()
        {
            Mark(claudeAcc, !fastModel);
            Mark(claudeFast, fastModel);
        }
        RefreshEngine();
        RefreshSpeed();
        // 내장 번역일 때만 속도와 장치, 설명을 보이고, Claude일 때만 Claude 모델을 보인다
        void RefreshVisibility()
        {
            var local = provider == AppSettings.ProviderLocal;
            speedSection.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            speedDesc.Visibility = local && curPage == "번역" ? Visibility.Visible : Visibility.Collapsed;
            claudeModelBlock.Visibility = provider == AppSettings.ProviderClaude ? Visibility.Visible : Visibility.Collapsed;
        }
        void RefreshOcr()
        {
            foreach (var (tag, c) in ocrCards) Mark(c, tag == ocrSel);
        }
        RefreshClaude();
        RefreshOcr();
        ShowPage("번역");

        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(nav, Dock.Left);
        root.Children.Add(footer);
        DockPanel.SetDock(speedDesc, Dock.Bottom);
        root.Children.Add(speedDesc);
        root.Children.Add(nav);
        root.Children.Add(scroll);
        Content = root;
    }

    private static Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    private static TextBlock Heading(string t) => new() { Text = t, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };

    private static TextBlock Note(string t) => new()
    {
        Text = t, Foreground = FgDim, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
    };

    /// <summary>선택 가능한 카드 하나 (엔진, Claude 모델).</summary>
    private static Border Card(string title, string sub) => new()
    {
        Cursor = Cursors.Hand, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
        Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 8, 0),
        Child = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = sub, FontSize = 12, Foreground = FgDim, TextWrapping = TextWrapping.Wrap },
            },
        },
    };

    private static void Mark(Border b, bool on)
    {
        b.BorderBrush = on ? Accent : BgEdge;
        b.Background = on ? AccentBg : BgControl;
    }

    private static void NavMark(Border b, bool on)
    {
        b.Background = on ? AccentBg : Brushes.Transparent;
        if (b.Child is TextBlock tb) tb.Foreground = on ? FgText : FgDim;
    }

    /// <summary>파란 주요 버튼 또는 기본 버튼.</summary>
    private static Border Btn(string text, bool primary = false) => new()
    {
        Cursor = Cursors.Hand, CornerRadius = new CornerRadius(6), Padding = new Thickness(16, 6, 16, 6),
        Margin = new Thickness(8, 0, 0, 0), BorderThickness = new Thickness(1),
        Background = primary ? Accent : BgControl, BorderBrush = primary ? Accent : BgEdge,
        Child = new TextBlock
        {
            Text = text, Foreground = primary ? OnAccent : FgText,
            FontWeight = primary ? FontWeights.Medium : FontWeights.Normal,
        },
    };

    private static DockPanel KeyRow(FrameworkElement left, TextBox box)
    {
        left.VerticalAlignment = VerticalAlignment.Center;
        if (left is TextBlock tb) tb.TextTrimming = TextTrimming.CharacterEllipsis;
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        DockPanel.SetDock(box, Dock.Right);
        row.Children.Add(box);
        row.Children.Add(left);
        return row;
    }

    private static string ShowKey(string? k) => string.IsNullOrWhiteSpace(k) ? "(사용 안 함)" : k;

    /// <summary>칸에 단축키 값을 넣는다. 실제 값은 Tag에 두고(빈 글자 = 사용 안 함), 칸에는 보기 좋은 글자를 보인다.</summary>
    private static void SetKey(TextBox box, string? k)
    {
        box.Tag = k ?? "";
        box.Text = ShowKey(k);
    }

    /// <summary>
    /// 단축키 입력 칸: 칸을 누르고 원하는 키(보조 키와 함께도)를 누르면 그 키가 들어간다.
    /// Delete/Backspace = 사용 안 함, Esc = 원래대로, Tab = 다음 칸.
    /// </summary>
    internal static TextBox KeyBox(string? current, TextBlock problem)
    {
        var box = new TextBox
        {
            IsReadOnly = true, IsReadOnlyCaretVisible = false, Width = 150, Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(8, 0, 0, 0), Cursor = System.Windows.Input.Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = BgControl, Foreground = FgText, BorderBrush = BgEdge, BorderThickness = new Thickness(1),
        };
        var parsed = Native.Hotkey.Parse(current);
        SetKey(box, parsed?.ToString() ?? "");
        box.PreviewKeyDown += (_, e) =>
        {
            var k = e.Key switch { Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, _ => e.Key };
            if (k == Key.Tab) return;
            e.Handled = true;
            var mods = Keyboard.Modifiers;
            if (k is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            {
                // 보조 키만 누른 상태: 무엇이 눌렸는지 보여 주고 다음 키를 기다린다
                box.Text = new Native.Hotkey(mods, Key.None).ToString().Replace("None", "…");
                return;
            }
            if (k == Key.Escape) { box.Text = ShowKey((string)box.Tag); problem.Text = ""; return; }
            if (k is Key.Delete or Key.Back && mods == ModifierKeys.None) { SetKey(box, ""); problem.Text = ""; return; }
            var hk = new Native.Hotkey(mods, k);
            if (hk.Problem() is { } why) { problem.Text = why; box.Text = ShowKey((string)box.Tag); return; }
            SetKey(box, hk.ToString());
            problem.Text = "";
        };
        // 보조 키만 눌렀다 떼거나 칸을 벗어나면 원래 값을 다시 보인다
        box.PreviewKeyUp += (_, _) => { if (box.Text.EndsWith('…')) box.Text = ShowKey((string)box.Tag); };
        box.LostKeyboardFocus += (_, _) => { if (box.Text.EndsWith('…')) box.Text = ShowKey((string)box.Tag); };
        return box;
    }
}
