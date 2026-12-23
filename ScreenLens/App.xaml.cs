using System.Drawing;
using System.Threading;
using System.Windows;
using ScreenLens.Native;
using ScreenLens.Settings;
using ScreenLens.Setup;
using ScreenLens.Translate;
using WinForms = System.Windows.Forms;

namespace ScreenLens;

/// <summary>
/// 트레이에 상주하는 앱. 창 없이 시작하고, 단축키로 화면 번역을 띄운다.
/// 첫 실행이나 구성 요소가 빠졌을 때는 구성 요소 확인 화면을 먼저 보여 준다.
/// </summary>
public partial class App : System.Windows.Application
{
    private Mutex? _single;
    private readonly List<int> _keyIds = new();
    private WinForms.ToolStripMenuItem _regionItem = null!, _fullItem = null!, _pinItem = null!, _saveItem = null!, _stopBookItem = null!;
    private AppSettings _settings = null!;
    private HotkeyManager _hotkeys = null!;
    private LensController _lens = null!;
    private LocalEngine _local = null!;
    private WinForms.NotifyIcon _tray = null!;
    private SettingsWindow? _settingsWindow;
    private PrerequisiteWindow? _prereqWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // 처리 못 한 오류로 앱이 통째로 꺼지면 단축키가 아무 반응도 안 하게 된다 → 기록만 남기고 계속 돈다
        DispatcherUnhandledException += (_, ev) =>
        {
            LensController.DevLog("처리 못 한 오류(앱은 계속 실행): " + ev.Exception.ToString().Replace('\n', ' ').Replace('\r', ' '));
            ev.Handled = true;
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            LensController.DevLog("처리 못 한 작업 오류: " + ev.Exception.GetBaseException().Message);
            ev.SetObserved();
        };
        if (e.Args.Length == 2 && e.Args[0] == "--shot-prereq") // 개발용: 구성 요소 확인 화면을 그림 파일로
        {
            var w = new PrerequisiteWindow(AppSettings.Load(), () => { }) { Left = -3000, Top = 0, ShowActivated = false };
            w.Show();
            w.UpdateLayout();
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render((System.Windows.Media.Visual)w.Content);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var fs = System.IO.File.Create(e.Args[1])) enc.Save(fs);
            w.Close();
            Shutdown();
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--test-download") // 개발용: 지금 설정에 필요한 파일을 내려받고 결과를 기록
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var s = AppSettings.Load();
                var packs = Setup.Downloads.MangaPacks(s).Concat(Setup.Downloads.TranslatePacks(s)).ToArray();
                var miss = Setup.Downloads.Missing(s, packs);
                sb.AppendLine($"packs {string.Join(",", packs)} · missing {miss.Count} files {Setup.Downloads.Gb(Setup.Downloads.Bytes(miss))} · url {s.EffectiveDownloadUrl} · data {AppSettings.DataDir}");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await Setup.Downloads.DownloadAsync(s, miss, new Progress<(long, long)>(_ => { }), CancellationToken.None);
                sb.AppendLine($"downloaded in {sw.ElapsedMilliseconds}ms · still missing {Setup.Downloads.Missing(s, packs).Count}");
                sb.AppendLine($"server {s.LocalServer} · manga {s.MangaDir} ok={Ocr.MangaReader.FilesExist(s.MangaDir)}");
            }
            catch (Exception ex) { sb.AppendLine("ERROR " + ex); }
            System.IO.File.WriteAllText(e.Args[1], sb.ToString());
            Shutdown();
            return;
        }
        if (e.Args.Length == 4 && e.Args[0] == "--replay-render")
        {
            try { await DevReplay.RenderAsync(e.Args[1], e.Args[2], e.Args[3]); }
            catch (Exception ex) { System.IO.File.WriteAllText(e.Args[1] + ".error.txt", ex.ToString()); }
            Shutdown();
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--test-hotkeys")
        {
            try { DevReplay.TestHotkeys(e.Args[1]); }
            catch (Exception ex) { System.IO.File.AppendAllText(e.Args[1], "\nERROR " + ex); }
            Shutdown();
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--profile-decoder")
        {
            try { System.IO.File.WriteAllText(e.Args[1], Ocr.MangaReader.ProfileDecoder(Settings.AppSettings.Load().MangaDir, e.Args[1] + ".prof")); }
            catch (Exception ex) { System.IO.File.AppendAllText(e.Args[1], "\nERROR " + ex); }
            Shutdown();
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--bench-decoder")
        {
            try { System.IO.File.WriteAllText(e.Args[1], Ocr.MangaReader.BenchDecoder(Settings.AppSettings.Load().MangaDir)); }
            catch (Exception ex) { System.IO.File.AppendAllText(e.Args[1], "\nERROR " + ex); }
            Shutdown();
            return;
        }
        if (e.Args.Length >= 4 && e.Args[0] == "--bench-pipeline")
        {
            try { await DevReplay.BenchPipelineAsync(e.Args[1], e.Args[2], e.Args.Skip(3)); }
            catch (Exception ex) { System.IO.File.AppendAllText(e.Args[1], "\nERROR " + ex); }
            Shutdown();
            return;
        }
        if (e.Args.Length >= 4 && e.Args[0] == "--bench-translate")
        {
            try { await DevReplay.BenchTranslateAsync(e.Args[1], e.Args[2], e.Args.Skip(3)); }
            catch (Exception ex) { System.IO.File.AppendAllText(e.Args[1], "\nERROR " + ex); }
            Shutdown();
            return;
        }
        // 개발용: ScreenLens.exe --translate-book <폴더 또는 zip> <결과 기록 파일>  (창 없이 번역만 돌려 본다)
        if (e.Args.Length == 3 && e.Args[0] == "--translate-book")
        {
            var log = e.Args[2];
            var s = AppSettings.Load();
            var local = new LocalEngine(s.LocalServer);
            try
            {
                var lens = new LensController(s, () => true, local);
                var (done, failed, dir) = await lens.TranslateBookAsync(e.Args[1], _ => { });
                System.IO.File.WriteAllText(log, $"done={done} failed={failed} dir={dir}");
            }
            catch (Exception ex) { System.IO.File.WriteAllText(log, "ERROR " + ex); }
            local.Dispose();
            Shutdown();
            return;
        }
        if (e.Args.Length >= 3 && e.Args[0] == "--replay-ocr")
        {
            try { await DevReplay.RunAsync(e.Args[1], e.Args.Skip(2)); }
            catch (Exception ex) { System.IO.File.AppendAllText(e.Args[1], "\nERROR " + ex); }
            Shutdown();
            return;
        }
        _single = new Mutex(true, "ScreenLens.SingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("ScreenLens가 이미 실행 중이에요. 작업 표시줄 오른쪽 트레이 아이콘을 확인하세요.", "ScreenLens");
            Shutdown();
            return;
        }

        _settings = AppSettings.Load();
        _hotkeys = new HotkeyManager();
        _local = new LocalEngine(_settings.LocalServer);
        if (_settings.Provider == AppSettings.ProviderLocal) NameBook.Preload();
        _lens = new LensController(_settings, EnsureKey, _local);
        CreateTray();
        RegisterHotkeys();
        _lens.Preload();
        _lens.PreloadManga();
        if (Environment.GetEnvironmentVariable("SCREENLENS_PINTEST") is { } pin
            && pin.Split(',').Select(int.Parse).ToArray() is [var px, var py, var pw, var ph])
            _ = _lens.PinAtScreen(new Win32.RECT { Left = px, Top = py, Right = px + pw, Bottom = py + ph });

        var items = Prerequisites.Check(_settings);
        if (!_settings.PrereqAcknowledged || items.Any(i => i.Required && !i.Ok))
            ShowPrereqs();
        else
            _tray.ShowBalloonTip(2500, "ScreenLens",
                Hotkey.Parse(_settings.KeyRegion) is { } k ? $"{k} 키로 화면을 번역하세요." : "트레이 아이콘 메뉴로 화면을 번역하세요.",
                WinForms.ToolTipIcon.None);
    }

    /// <summary>설정에 적힌 단축키를 (다시) 등록한다. 설정 창을 닫을 때마다 부른다.</summary>
    private void RegisterHotkeys()
    {
        UnregisterHotkeys();
        var failed = new List<string>();
        var registered = new List<string>();
        void Reg(string? text, string name, Action action)
        {
            if (Hotkey.Parse(text) is not { } hk) return; // 빈 칸 = 사용 안 함
            var id = _hotkeys.Register(hk.Win32Modifiers, hk.VirtualKey, () =>
            {
                LensController.DevLog($"단축키 {hk} → {name}");
                action();
            });
            if (id < 0) failed.Add($"{hk} ({name})");
            else { _keyIds.Add(id); registered.Add($"{hk} ({name})"); }
        }
        Reg(_settings.KeyRegion, "영역 번역", _lens.OnRegionHotkey);
        Reg(_settings.KeyPin, "영역 고정", _lens.TogglePin);
        Reg(_settings.KeyClear, "번역 지우기", _lens.ClearActive);
        Reg(_settings.KeySave, "번역 화면 저장", _lens.SaveSnapshot);
        if (_settings.FullScreenEnabled) Reg(_settings.KeyFull, "전체 화면 번역", _lens.OnFullScreenHotkey);
        LensController.DevLog($"단축키 등록: {string.Join(", ", registered)}" + (failed.Count > 0 ? $" / 실패: {string.Join(", ", failed)}" : ""));
        UpdateTrayTexts();
        if (failed.Count > 0)
            MessageBox.Show($"다른 프로그램이 이미 쓰고 있는 단축키가 있어요:\n{string.Join("\n", failed)}\n\n"
                            + "설정에서 다른 키로 바꿔 주세요. 그동안은 트레이 아이콘 메뉴로 쓸 수 있어요.",
                "ScreenLens", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void UnregisterHotkeys()
    {
        foreach (var id in _keyIds) _hotkeys.Unregister(id);
        _keyIds.Clear();
    }

    /// <summary>메뉴 글자에 쓸 단축키 이름 (사용 안 하면 빈 글자).</summary>
    private static string KeyHint(string? text) => Hotkey.Parse(text) is { } hk ? $" ({hk})" : "";

    /// <summary>받아 둔 만화를 고르고 번역한다. 진행 상황은 트레이 아이콘 설명에, 끝나면 풍선 알림에 보인다.</summary>
    private async void PickBook(bool folder)
    {
        string path;
        if (folder)
        {
            using var fd = new WinForms.FolderBrowserDialog { Description = "번역할 만화 페이지 이미지가 든 폴더를 고르세요", UseDescriptionForTitle = true };
            if (fd.ShowDialog() != WinForms.DialogResult.OK) return;
            path = fd.SelectedPath;
        }
        else
        {
            var od = new Microsoft.Win32.OpenFileDialog { Filter = "만화 압축 파일|*.zip;*.cbz", Title = "번역할 압축 파일을 고르세요" };
            if (od.ShowDialog() != true) return;
            path = od.FileName;
        }
        _tray.ShowBalloonTip(2000, "ScreenLens", "만화 번역을 시작했어요. 진행 상황은 트레이 아이콘에 보여요.", WinForms.ToolTipIcon.None);
        var (done, failed, dir) = await _lens.TranslateBookAsync(path, msg => _tray.Text = msg.Length <= 60 ? msg : msg[..60]);
        UpdateTrayTexts();
        if (dir.Length == 0) return; // 준비가 안 됐다 (안내 창은 이미 떴다)
        _tray.ShowBalloonTip(5000, "ScreenLens", $"만화 번역 끝: {done}쪽 완료, {failed}쪽 실패\n{dir}", WinForms.ToolTipIcon.Info);
    }
    private void UpdateTrayTexts()
    {
        if (_tray == null) return;
        _regionItem.Text = "영역 번역" + KeyHint(_settings.KeyRegion);
        _fullItem.Text = "전체 화면 번역" + KeyHint(_settings.KeyFull);
        _pinItem.Text = (_lens.IsPinned ? "영역 고정 해제" : "영역 고정 — 바뀌면 자동 번역") + KeyHint(_settings.KeyPin);
        _saveItem.Text = "번역 화면 저장" + KeyHint(_settings.KeySave);
        _tray.Text = _lens.IsPinned ? "ScreenLens — 영역 고정 중" : "ScreenLens" + (Hotkey.Parse(_settings.KeyRegion) is { } k ? $" — {k}로 번역" : "");
    }

    private void CreateTray()
    {
        var menu = new WinForms.ContextMenuStrip();
        _regionItem = new WinForms.ToolStripMenuItem("영역 번역", null, (_, _) => _lens.OnRegionHotkey());
        menu.Items.Add(_regionItem);
        _fullItem = new WinForms.ToolStripMenuItem("전체 화면 번역", null, (_, _) => _lens.OnFullScreenHotkey());
        menu.Items.Add(_fullItem);
        _pinItem = new WinForms.ToolStripMenuItem("영역 고정 — 바뀌면 자동 번역", null, (_, _) => _lens.TogglePin());
        menu.Items.Add(_pinItem);
        _lens.PinChanged += () =>
        {
            UpdateTrayTexts();
            if (!_lens.IsPinned) _tray.ShowBalloonTip(1500, "ScreenLens", "영역 고정을 해제했어요.", WinForms.ToolTipIcon.None);
        };
        _saveItem = new WinForms.ToolStripMenuItem("번역 화면 저장", null, (_, _) => _lens.SaveSnapshot());
        menu.Items.Add(_saveItem);
        menu.Items.Add("저장 폴더 열기", null, (_, _) =>
        {
            System.IO.Directory.CreateDirectory(Overlay.SnapshotSaver.Folder);
            System.Diagnostics.Process.Start("explorer.exe", Overlay.SnapshotSaver.Folder);
        });
        menu.Items.Add("번역 모두 지우기", null, (_, _) => _lens.ClearAll());
        menu.Items.Add("만화 폴더 번역…", null, (_, _) => PickBook(folder: true));
        menu.Items.Add("만화 zip·cbz 번역…", null, (_, _) => PickBook(folder: false));
        _stopBookItem = new WinForms.ToolStripMenuItem("만화 번역 중지", null, (_, _) => _lens.CancelBook()) { Visible = false };
        menu.Items.Add(_stopBookItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("설정", null, (_, _) => ShowSettings());
        menu.Items.Add("구성 요소 확인", null, (_, _) => ShowPrereqs());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => Quit());
        menu.Opening += (_, _) =>
        {
            _fullItem.Visible = _settings.FullScreenEnabled;
            _stopBookItem.Visible = _lens.IsBookRunning;
        };

        _tray = new WinForms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "ScreenLens",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowSettings();
        UpdateTrayTexts();
    }

    /// <summary>API 키가 없으면 설정 창을 띄우고 false.</summary>
    private bool EnsureKey()
    {
        if (!string.IsNullOrWhiteSpace(_settings.CurrentApiKey)) return true;
        ShowSettings();
        return false;
    }

    private void ShowSettings()
    {
        if (_settingsWindow != null) { _settingsWindow.Activate(); return; }
        // 설정 창이 열려 있는 동안은 단축키를 잠시 풀어 둔다: 단축키 칸에 F1 같은 키를 눌러 넣을 수 있게
        // (전역 단축키로 잡혀 있으면 그 키가 창까지 오지 않는다). 창을 닫으면 설정대로 다시 등록한다.
        UnregisterHotkeys();
        _settingsWindow = new SettingsWindow(_settings, () =>
        {
            // 번역 장치·방식을 바꿔서 아직 받지 않은 파일이 필요해지면 내려받기 화면을 띄운다
            if (Setup.Downloads.Missing(_settings, Setup.Downloads.TranslatePacks(_settings).Concat(Setup.Downloads.MangaPacks(_settings))).Count > 0)
                Dispatcher.BeginInvoke(ShowPrereqs);
            _lens.Preload(); _lens.PreloadManga();
        }, ShowPrereqs);
        _settingsWindow.Closed += (_, _) => { _settingsWindow = null; RegisterHotkeys(); };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ShowPrereqs()
    {
        if (_prereqWindow != null) { _prereqWindow.Activate(); return; }
        _prereqWindow = new PrerequisiteWindow(_settings, ShowSettings);
        _prereqWindow.Downloaded += () => { _lens.ReloadOcr(); _lens.Preload(); _lens.PreloadManga(); };
        _prereqWindow.Closed += (_, _) =>
        {
            _settings.PrereqAcknowledged = true;
            _settings.Save();
            _lens.ReloadOcr(); // 방금 설치한 언어팩을 반영
            _prereqWindow = null;
        };
        _prereqWindow.Show();
        _prereqWindow.Activate();
    }

    private void Quit()
    {
        _lens.Unpin();
        _lens.ClearAll();
        _tray.Visible = false;
        _tray.Dispose();
        _hotkeys.Dispose();
        _local.Dispose();
        Shutdown();
    }

    /// <summary>트레이 아이콘: 파란 사각형에 흰 글자 "번".</summary>
    private static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var bg = new SolidBrush(System.Drawing.Color.FromArgb(0x1E, 0x88, 0xE5));
            g.FillRectangle(bg, 1, 1, 30, 30);
            using var font = new Font("Malgun Gothic", 15, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            var size = g.MeasureString("번", font);
            g.DrawString("번", font, System.Drawing.Brushes.White, (32 - size.Width) / 2, (32 - size.Height) / 2);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
