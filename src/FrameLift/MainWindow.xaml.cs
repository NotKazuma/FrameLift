using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FrameLift.Core;

namespace FrameLift;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static AppServices S => App.Svc;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly GameDetector _detector;
    private readonly Dictionary<string, CheckBox> _tweakSwitches = new();
    private readonly List<(CleanupCategory Cat, CheckBox Box, TextBlock Size)> _cleanRows = new();
    private string _tweakTab = "";
    private int _ticks;
    private bool _autoStarted, _busy, _loading = true, _polling;
    private List<AppWindow> _pickList = new();
    private int _stoppedPid, _cpuPercent, _fpsTriedPid;
    private string? _fpsProblem;
    private FrameSummary? _lastSession;
    private readonly HeatAdvice _heatAdvice = new();
    private string? _heatAdviceText;
    private readonly Dictionary<string, HealthRow> _healthRows = new();
    private int _healthRun;
    private DateTime _lastHealth = DateTime.MinValue;

    private sealed record HealthRow(Border Card, Ellipse Dot, TextBlock Message, Button Fix);

    public MainWindow()
    {
        InitializeComponent();
        _detector = new GameDetector(S.Config);
        SourceInitialized += (_, _) => UseDarkTitleBar();
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += (_, _) => { _timer.Stop(); _testTimer.Stop(); SaveSessionOnExit(); }; // runs before App.OnExit stops the FPS reader
    }

    /// <summary>The window's close button only hides it: FrameLift keeps watching for games from the tray. Quit is in the tray menu.</summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (App.Quitting) return;
        e.Cancel = true;
        HideToTray();
    }

    public void HideToTray()
    {
        Hide();
        App.Tray?.ShowFirstHideHint(S.Config, S.SaveConfig);
    }

    private bool _parked;

    /// <summary>Starts with no visible window (autostart): the window is created and shown once off-screen so its timer and
    /// automatic Game Boost run, then hidden. It is moved to the screen centre when first opened from the tray.</summary>
    public void StartHidden()
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Top = -20000;
        ShowInTaskbar = false;
        ShowActivated = false;
        _parked = true;
        Show();
        Hide();
    }

    public void ShowFromTray()
    {
        if (_parked)
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
            Top = wa.Top + Math.Max(0, (wa.Height - Height) / 2);
            ShowActivated = true;
            _parked = false;
        }
        ShowInTaskbar = true;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true; Topmost = false; // bring it in front of whatever is on top
    }

    public bool BoostIsOn => S.Boost.Active;

    /// <summary>Same as pressing the Boost button, for the tray menu.</summary>
    public void ToggleBoostFromTray() => Boost_Click(this, new RoutedEventArgs());

    private void UseDarkTitleBar()
    {
        int on = 1;
        var h = new WindowInteropHelper(this).Handle;
        // 20 is DWMWA_USE_IMMERSIVE_DARK_MODE on current Windows 10/11; 19 on early 20H1 builds.
        if (DwmSetWindowAttribute(h, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(h, 19, ref on, sizeof(int));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        NavGames.Visibility = Features.GameSettings ? Visibility.Visible : Visibility.Collapsed;
        NavScaler.Visibility = Features.Scaler ? Visibility.Visible : Visibility.Collapsed;
        AutoBoostCheck.IsChecked = S.Config.AutoBoost;
        OptEfficiency.IsChecked = S.Config.BoostEfficiency;
        OptPower.IsChecked = S.Config.BoostSwitchPowerPlan;
        OptQos.IsChecked = S.Config.BoostHighQos;
        OptPause.IsChecked = S.Config.BoostPauseServices;
        OptComms.IsChecked = S.Config.BoostKeepComms;
        OptMemory.IsChecked = S.Config.BoostPurgeMemory;
        OptHeat.IsChecked = S.Config.ThermalEaseOff;
        OptSuspend.IsChecked = S.Config.ThermalSuspendAtCritical;
        IgnoreBox.Text = string.Join(Environment.NewLine, S.Config.Ignored);
        UpdatePinUi();

        BuildTweaks();
        BuildCleanup();
        BuildStartup();
        RefreshUndoText();
        UpdateBoostUi();
        InitUpdates();
        InitPerformance();
        _loading = false;

        _timer.Tick += OnTick;
        _timer.Start();
        OnTick(null, EventArgs.Empty);
        _ = QuickScanAsync();
    }

    // ---- navigation -------------------------------------------------------------------------------------

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageDash is null) return; // fires during InitializeComponent
        PageDash.Visibility = NavDash.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageHealth.Visibility = NavHealth.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavHealth.IsChecked == true && (DateTime.UtcNow - _lastHealth).TotalSeconds > 30) _ = RunHealthAsync();
        PageProfiles.Visibility = NavProfiles.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavProfiles.IsChecked == true) BuildProfiles();
        PageCleanup.Visibility = NavCleanup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavCleanup.IsChecked == true)
        {
            if (CleanTabJunk.IsChecked != true && CleanTabSpace.IsChecked != true) CleanTabJunk.IsChecked = true;
            // Show sizes straight away: scanning only reads, so there is no reason to make the user press a button first.
            if (!_cleanAutoScanned) { _cleanAutoScanned = true; Scan_Click(this, new RoutedEventArgs()); }
        }
        PageMemory.Visibility = NavMemory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavMemory.IsChecked == true) _ = BuildMemoryAsync();
        PageTweaks.Visibility = NavTweaks.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageGames.Visibility = NavGames.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageScaler.Visibility = NavScaler.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavScaler.IsChecked == true) BuildScalerPage();
        PageStartup.Visibility = NavStartup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PagePerformance.Visibility = NavPerformance.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavPerformance.IsChecked == true) BuildPerformance();
        PageUpdates.Visibility = NavUpdates.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavGames.IsChecked == true) { _openGame = null; BuildGames(); }
        if (NavStartup.IsChecked == true) BuildStartup();
        if (NavSettings.IsChecked == true) RefreshUndoText();
    }

    private void GoCleanup_Click(object sender, RoutedEventArgs e) => NavCleanup.IsChecked = true;

    // ---- timer: stats, auto detection, boost upkeep ----------------------------------------------------

    private async void OnTick(object? sender, EventArgs e)
    {
        _ticks++;
        CpuText.Text = S.Stats.CpuPercent() + "%";
        CpuBar.Value = _cpuPercent = int.Parse(CpuText.Text.TrimEnd('%'));
        var (rp, used, total) = S.Stats.Ram();
        RamText.Text = rp + "%"; RamBar.Value = rp;
        RamDetail.Text = $"{used:0.0} of {total:0.0} GB in use";
        StatusRam.Text = rp + "%";
        if (S.Fps.Running) ShowFps();
        if (S.Scaler is { Running: true } running) ShowScalerStats(running);
        var (dp, free, dtotal) = S.Stats.SystemDrive();
        DiskText.Text = dp + "%"; DiskBar.Value = dp;
        DiskDetail.Text = $"{free:0} GB free of {dtotal:0} GB";

        // Sensors are only read while someone can see them or Boost needs them, so a hidden idle app costs nothing.
        if (_ticks % 2 == 0 && !_polling && (IsVisible || S.Boost.Active)) _ = PollTempsAsync();

        if (_busy) return;

        if (_test is not null)
        {
            // An FPS test decides when Boost is on. Only its usual upkeep runs, so the test sees Boost as it really is.
            if (S.Boost.Active && _ticks % 5 == 0)
            {
                _busy = true;
                try { await Task.Run(() => S.Boost.Tick()); } finally { _busy = false; }
            }
            return;
        }

        if (S.Boost.Active)
        {
            if (_autoStarted && !S.Boost.GameStillRunning())
            {
                await RunBoost(() => S.Boost.Stop());
                _autoStarted = false;
            }
            else if (_ticks % 5 == 0)
            {
                _busy = true;
                try { await Task.Run(() => S.Boost.Tick()); } finally { _busy = false; }
                UpdateBoostUi();
            }
        }
        else if (S.Config.AutoBoost && _ticks % 2 == 0)
        {
            var game = _detector.Choose(WindowProbe.FullscreenForeground(), DateTime.UtcNow);
            // The user's own "always boost" apps count even when they are not fullscreen. One the user just stopped by hand stays left alone.
            if (game is null && S.Config.BoostApps.Count > 0 && _ticks % 4 == 0)
            {
                var apps = S.Config.BoostApps.ToList();
                var pinned = await Task.Run(() => BoostTargets.FindPinned(BoostTargets.Snapshot(), apps));
                if (pinned is not null && pinned.Pid != _stoppedPid) game = new RunningProc(pinned.Pid, pinned.Name);
            }
            if (game is not null)
            {
                await RunBoost(() => S.Boost.Start(game));
                _autoStarted = S.Boost.Active;
            }
        }
    }

    private async Task RunBoost(Action action)
    {
        _busy = true;
        try { await Task.Run(action); }
        finally { _busy = false; }
        UpdateBoostUi();
    }

    // ---- temperature and heat protection ----------------------------------------------------------------

    /// <summary>Reads the sensors off the UI thread. While boosting, the same reading drives the heat guard.</summary>
    private async Task PollTempsAsync()
    {
        _polling = true;
        try
        {
            var reading = await Task.Run(S.Temps.Poll);
            ShowTemps(reading);
            _heatAdviceText = _heatAdvice.Observe(reading.Cpu, _cpuPercent, S.Boost.Active);
            if (S.Boost.Active)
            {
                await Task.Run(() => S.Heat.Step(reading));
                // Why is it slow? Every other poll (it spawns nvidia-smi), and only while a game is boosted.
                if (++_throttlePolls % 2 == 0 && await Task.Run(_throttleProbe.Read) is { } sample)
                    _throttleText = _throttle.Observe(sample with { CpuLoad = _cpuPercent }, S.Heat.CpuCapPercent < 100, S.Heat.GpuPercent < 100);
            }
            else { _throttle.Reset(); _throttleText = null; _throttlePolls = 0; }
            if (S.Boost.Active) _recorder.Observe(reading.Cpu, reading.Gpu, _throttleText is not null);
            ShowHeatStatus(reading);
        }
        catch (Exception ex)
        {
            HeatText.Text = "Temperature check failed: " + ex.Message;
        }
        finally { _polling = false; }
    }

    private Brush TempBrush(int? t, int warm, int hot) =>
        (Brush)FindResource(t is null ? "Muted" : t >= hot ? "Bad" : t >= warm ? "Warn" : "Text");

    private void ShowTemps(TempReading r)
    {
        var l = S.Config.Thermal;
        CpuTempText.Text = r.Cpu is int c ? c + "°C" : "--";
        GpuTempText.Text = r.Gpu is int g ? g + "°C" : "--";
        CpuTempText.Foreground = TempBrush(r.Cpu, l.CpuWarm, l.CpuHot);
        GpuTempText.Foreground = TempBrush(r.Gpu, l.GpuWarm, l.GpuHot);
        StatusCpu.Text = CpuTempText.Text; StatusCpu.Foreground = CpuTempText.Foreground;
        StatusGpu.Text = GpuTempText.Text; StatusGpu.Foreground = GpuTempText.Foreground;
    }

    private readonly SystemThrottleProbe _throttleProbe = new();
    private readonly ThrottleDiagnosis _throttle = new();
    private string? _throttleText;
    private int _throttlePolls;

    private void ShowHeatStatus(TempReading r)
    {
        var h = S.Heat;
        if (r.Blind && S.Temps.Error is string err) { HeatTitle.Text = "Heat protection is off"; HeatText.Text = err; return; }
        if (!S.Boost.Active)
        {
            if (_heatAdviceText is not null)
            {
                HeatTitle.Text = "Your CPU runs hot while idle";
                HeatText.Text = _heatAdviceText;
                return;
            }
            HeatTitle.Text = "Heat protection";
            HeatText.Text = S.Config.ThermalEaseOff
                ? "Eases off during Game Boost before the PC overheats."
                : "Turned off in Safety & undo.";
            return;
        }
        if (h.Note is string note) { HeatTitle.Text = "Heat protection"; HeatText.Text = note; return; }
        var gpu = h.GpuPercent < 100 ? $", GPU power {h.GpuPercent}%" : "";
        // FrameLift's own caps are not a laptop fault: only speak up when it is not the one holding the hardware back.
        if (_throttleText is not null && h.Level == ThermalLevel.Ok) { HeatTitle.Text = "Your laptop is throttling"; HeatText.Text = _throttleText; return; }
        switch (h.Level)
        {
            case ThermalLevel.Ok:
                HeatTitle.Text = "Heat protection: watching";
                HeatText.Text = "Temperatures are fine. CPU at full speed" + gpu + ".";
                break;
            case ThermalLevel.Critical:
                HeatTitle.Text = "Heat protection: near shutdown";
                HeatText.Text = $"CPU cut to {h.CpuCapPercent}%{gpu} until it cools. Constant heat like this usually means dust or dried thermal paste.";
                break;
            default:
                HeatTitle.Text = "Heat protection: holding";
                HeatText.Text = $"Holding about {S.Config.Thermal.CpuTarget}°C: CPU at {h.CpuCapPercent}%{gpu}.";
                break;
        }
    }

    // ---- health -----------------------------------------------------------------------------------------

    private void BuildHealthRows()
    {
        if (_healthRows.Count > 0) return;
        foreach (var check in S.HealthChecks)
        {
            var dot = new Ellipse { Width = 12, Height = 12, Fill = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 14, 0) };
            var text = Texts(check.Title, "Checking...");
            var msg = (TextBlock)text.Children[1];
            var fix = new Button { Style = (Style)FindResource("PrimaryButton"), Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center, MinWidth = 150 };
            var g = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto },
                },
            };
            g.Children.Add(dot);
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            Grid.SetColumn(fix, 2);
            g.Children.Add(fix);
            var card = Card(g);
            System.Windows.Automation.AutomationProperties.SetAutomationId(card, "Health-" + check.Id);
            HealthHost.Children.Add(card);
            _healthRows[check.Id] = new HealthRow(card, dot, msg, fix);
        }
    }

    private Brush StatusBrush(HealthStatus s) => (Brush)FindResource(s switch
    {
        HealthStatus.Good => "Good", HealthStatus.Warning => "Warn", HealthStatus.Problem => "Bad", _ => "Muted",
    });

    private readonly Dictionary<string, HealthFinding> _findings = new();

    private void ShowFinding(HealthFinding f, IHealthCheck check)
    {
        if (!_healthRows.TryGetValue(f.Id, out var row)) return;
        _findings[f.Id] = f;
        row.Dot.Fill = StatusBrush(f.Status);
        row.Message.Text = f.Message;
        row.Fix.IsEnabled = true;
        if (row.Fix.Tag is RoutedEventHandler old) row.Fix.Click -= old; // rows are reused between checks
        row.Fix.Tag = null;
        if (f.Fix is null) { row.Fix.Visibility = Visibility.Collapsed; return; }
        row.Fix.Visibility = Visibility.Visible;
        row.Fix.Content = f.Fix.Label;
        row.Fix.Style = (Style)FindResource(f.Status == HealthStatus.Problem ? "PrimaryButton" : "GhostButton");
        RoutedEventHandler h = async (_, _) => await RunFixAsync(f.Fix, check, row.Fix);
        row.Fix.Tag = h;
        row.Fix.Click += h;
    }

    private async Task RunHealthAsync()
    {
        BuildHealthRows();
        int run = ++_healthRun;
        _lastHealth = DateTime.UtcNow;
        HealthRecheck.IsEnabled = false;
        HealthSummary.Text = "Checking your PC...";
        _findings.Clear();
        foreach (var r in _healthRows.Values) { r.Dot.Fill = (Brush)FindResource("Muted"); r.Message.Text = "Checking..."; r.Fix.Visibility = Visibility.Collapsed; }

        await Task.WhenAll(S.HealthChecks.Select(async c =>
        {
            var f = await HealthRunner.RunAsync(c);
            if (run == _healthRun) ShowFinding(f, c);
        }));
        if (run != _healthRun) return;
        SummarizeHealth();
        HealthRecheck.IsEnabled = true;
    }

    private void SummarizeHealth()
    {
        int problems = _findings.Values.Count(f => f.Status == HealthStatus.Problem);
        int warnings = _findings.Values.Count(f => f.Status == HealthStatus.Warning);
        HealthSummary.Text = problems + warnings == 0
            ? "Everything checked looks fine."
            : $"{problems} problem{(problems == 1 ? "" : "s")} and {warnings} warning{(warnings == 1 ? "" : "s")} found.";
    }

    private async void HealthRecheck_Click(object sender, RoutedEventArgs e) => await RunHealthAsync();

    private async Task RunFixAsync(HealthFix fix, IHealthCheck check, Button btn)
    {
        if (fix.Kind == FixKind.OpenPage)
        {
            if (fix.Target == "cleanup") NavCleanup.IsChecked = true;
            else if (fix.Target == "startup") NavStartup.IsChecked = true;
            return;
        }

        btn.IsEnabled = false;
        try
        {
            if (!await OfferRestorePointAsync()) return;
            await Task.Run(() => S.HealthFixer.Apply(fix));
            BuildTweaks();
            RefreshUndoText();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "That fix could not be applied: " + ex.Message, "FrameLift", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { btn.IsEnabled = true; }

        ShowFinding(await HealthRunner.RunAsync(check), check); // show what is really in effect now
        SummarizeHealth();
    }

    // ---- dashboard --------------------------------------------------------------------------------------

    private async void Boost_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _test is not null) return;
        if (S.Boost.Active)
        {
            _stoppedPid = S.Boost.GamePid;
            await RunBoost(() => S.Boost.Stop());
            _autoStarted = false;
        }
        else
        {
            var app = SelectedApp();
            await RunBoost(() => S.Boost.Start(app is null ? null : new RunningProc(app.Pid, app.Name)));
            // A chosen app ends the boost when it closes, same as an automatically found game.
            _autoStarted = S.Boost.Active && app is not null;
        }
    }

    private AppWindow? SelectedApp() =>
        AppPicker.SelectedIndex >= 0 && AppPicker.SelectedIndex < _pickList.Count ? _pickList[AppPicker.SelectedIndex] : null;

    private void AppPicker_Opened(object? sender, EventArgs e)
    {
        var keep = SelectedApp()?.Pid;
        var never = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer", "applicationframehost", "textinputhost", "searchhost" };
        _pickList = BoostTargets.Candidates(BoostTargets.Snapshot(), Environment.ProcessId, never).ToList();
        AppPicker.Items.Clear();
        foreach (var w in _pickList) AppPicker.Items.Add($"{w.Name}  -  {w.Title}");
        AppPicker.SelectedIndex = keep is int k ? _pickList.FindIndex(w => w.Pid == k) : -1;
        UpdatePinUi();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        var app = SelectedApp();
        if (app is null) { PinnedText.Text = "Pick an app in the list first (open the list to refresh it)."; return; }
        var name = GameDetector.Normalize(app.Name);
        var list = S.Config.BoostApps;
        var at = list.FindIndex(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) list.RemoveAt(at); else list.Add(name);
        S.SaveConfig();
        UpdatePinUi();
    }

    // ---- memory: hogs list and Clean RAM ----------------------------------------------------------------

    private async Task BuildMemoryAsync()
    {
        MemStatus.Text = "Reading memory use...";
        var procs = await Task.Run(() => S.ProcMem.Snapshot());
        var top = MemoryHogs.Top(procs, Environment.ProcessId, S.Boost.GamePid);
        MemoryHost.Children.Clear();
        var m = await Task.Run(() => S.Memory.Read());
        var pressure = await Task.Run(() => S.Memory.Pressure());
        MemStatus.Text = m is null ? "" : $"{m.FreeMb:N0} MB free, {m.StandbyMb:N0} MB cached";

        // Health report: where the RAM is, how far the PC has overpromised, and what that means in plain words.
        if (m is not null)
        {
            var lines = new List<string> { $"{m.FreeMb:N0} MB free  ·  {m.StandbyMb:N0} MB cache Windows can reuse  ·  {m.ModifiedMb:N0} MB waiting to be written to disk" };
            if (pressure is not null)
                lines.Add($"Promised to apps: {pressure.CommittedMb:N0} of {pressure.CommitLimitMb:N0} MB ({pressure.CommitPercent}%)" +
                          (pressure.PagefileUsedMb is long pf ? $"  ·  Pagefile: {pf:N0} of {pressure.PagefileMb:N0} MB used ({pressure.PagefileUsedPercent}%)" : ""));
            var tips = MemoryAdvice.For(m, pressure);
            var report = new StackPanel();
            report.Children.Add(new TextBlock { Text = tips.Count == 0 ? "Memory health: fine" : "Memory health: needs attention", Style = (Style)FindResource("H2") });
            foreach (var l in lines) report.Children.Add(new TextBlock { Text = l, Style = (Style)FindResource("MutedText"), Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap });
            foreach (var t in tips)
                report.Children.Add(new TextBlock { Text = t, Foreground = (Brush)FindResource("Warn"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, FontSize = 14 });
            MemoryHost.Children.Add(Card(report));
        }

        if (top.Count == 0)
        {
            MemoryHost.Children.Add(new TextBlock { Text = "No big apps found. Nothing here is worth closing.", Style = (Style)FindResource("MutedText") });
            return;
        }
        long max = top[0].FootprintMb;
        foreach (var p in top)
        {
            var sub = p.Title.Length > 0 ? p.Title : "Background app";
            if (p.CommitMb > p.WorkingSetMb + 100) sub += $"  ·  {p.WorkingSetMb:N0} MB in RAM, the rest pushed to disk";
            var text = Texts(p.Name, sub);
            var bar = new ProgressBar { Style = (Style)FindResource("Gauge"), Value = 100.0 * p.FootprintMb / max, Width = 130, Margin = new Thickness(0, 0, 14, 0) };
            var mb = new TextBlock { Text = $"{p.FootprintMb:N0} MB", FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 16, Width = 84, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            var close = new Button { Content = "Ask to close", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), FontSize = 14, Tag = p };
            close.Click += MemClose_Click;
            var g = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } } };
            g.Children.Add(text);
            Grid.SetColumn(bar, 1); g.Children.Add(bar);
            Grid.SetColumn(mb, 2); g.Children.Add(mb);
            Grid.SetColumn(close, 3); g.Children.Add(close);
            MemoryHost.Children.Add(Card(g));
        }
    }

    private void MemRefresh_Click(object sender, RoutedEventArgs e) => _ = BuildMemoryAsync();

    private async void MemClose_Click(object sender, RoutedEventArgs e)
    {
        var p = (ProcMem)((Button)sender).Tag;
        if (MessageBox.Show(this, $"Ask {p.Name} to close, like pressing its X?\n\nIf it has unsaved work it will normally ask you first. It is never force-killed.",
                "FrameLift", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        bool asked = await Task.Run(() => S.ProcMem.RequestClose(p.Pid));
        MemStatus.Text = asked ? $"Asked {p.Name} to close." : $"{p.Name} has no window to close. Close it from its own tray icon.";
        await Task.Delay(1500);
        await BuildMemoryAsync();
    }

    private async void CleanRam_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        bool deep = (sender as FrameworkElement)?.Tag as string == "deep";
        CleanRamButton.IsEnabled = DeepCleanButton.IsEnabled = DashCleanRam.IsEnabled = false;
        MemStatus.Text = deep ? "Deep cleaning: writing changed memory to disk first..." : "Cleaning...";
        try
        {
            var r = await Task.Run(() => S.Cleaner.Clean(Environment.ProcessId, S.Boost.GamePid, deep));
            MemStatus.Text = $"Free memory {r.FreeBeforeMb:N0} → {r.FreeAfterMb:N0} MB. Trimmed {r.Trimmed} apps" +
                             (r.ModifiedFlushedMb > 0 ? $", wrote {r.ModifiedFlushedMb:N0} MB to disk" : "") + (r.StandbyPurged ? ", emptied the cache." : ".");
            DashCleanRam.Content = r.FreedMb > 0 ? $"Freed {r.FreedMb:N0} MB" : "Clean RAM";
            if (NavMemory.IsChecked == true)
            {
                var keep = MemStatus.Text;
                await BuildMemoryAsync();
                MemStatus.Text = keep;   // the rebuild would replace the result with the plain free-memory line
            }
        }
        catch (Exception ex) { MemStatus.Text = "Could not clean: " + ex.Message; }
        finally { CleanRamButton.IsEnabled = DeepCleanButton.IsEnabled = DashCleanRam.IsEnabled = true; }
    }

    // ---- FPS: PresentMon runs only while a game is boosted ------------------------------------------------

    private void UpdateFpsMonitor(GameBoost b)
    {
        if (_test is not null) return; // the test runs its own measurement
        if (b.Active && b.GamePid != 0)
        {
            if (!S.Fps.Running && _fpsTriedPid != b.GamePid)
            {
                _fpsTriedPid = b.GamePid;
                _fpsProblem = S.Fps.Start(b.GamePid);
                if (!_recorder.Recording) _recorder.Start(b.GameName ?? "Game", DateTime.Now);
            }
        }
        else if (S.Fps.Running || _fpsTriedPid != 0)
        {
            _lastSession = S.Fps.Session ?? _lastSession;
            EndSession();
            S.Fps.Stop();
            _fpsTriedPid = 0;
            _fpsProblem = null;
        }
        ShowFps();
    }

    private void ShowFps()
    {
        if (!S.Boost.Active || S.Boost.GamePid == 0) { StatusFps.Text = "--"; StatusFps.ToolTip = null; return; }
        if (_fpsProblem is not null)
        {
            StatusFps.Text = "off";
            StatusFps.ToolTip = MakeTip(_fpsProblem + " Open the Performance page to set it up.");
            return;
        }
        StatusFps.ToolTip = null;
        StatusFps.Text = S.Fps.Live is { } f ? $"{f.AvgFps:0}  (1% {f.Low1Fps:0})" : "...";
    }

    private void AppPicker_Changed(object sender, SelectionChangedEventArgs e) => UpdatePinUi();

    private async void Gpu_Click(object sender, RoutedEventArgs e)
    {
        var app = SelectedApp();
        if (app is null || app.Path.Length == 0) { UpdatePinUi(); return; }
        var t = GpuPreference.TweakFor(app.Path);
        GpuButton.IsEnabled = false;
        try
        {
            if (S.Tweaks.IsApplied(t.Id)) await Task.Run(() => S.Tweaks.Revert(t.Id));
            else await Task.Run(() => S.Tweaks.Apply(t));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "That change could not be made: " + ex.Message, "FrameLift", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { GpuButton.IsEnabled = true; }
        UpdatePinUi();
        BuildTweaks();
    }

    private void UpdatePinUi()
    {
        var sel = SelectedApp();
        if (sel is null) { GpuButton.IsEnabled = false; GpuButton.Content = "Run on NVIDIA GPU"; GpuText.Text = "Pick an app to choose which graphics chip it uses."; }
        else if (sel.Path.Length == 0) { GpuButton.IsEnabled = false; GpuButton.Content = "Run on NVIDIA GPU"; GpuText.Text = "Windows would not tell me where this app is stored."; }
        else
        {
            GpuButton.IsEnabled = true;
            var on = S.Tweaks.IsApplied(GpuPreference.IdFor(sel.Path));
            GpuButton.Content = on ? "Stop forcing NVIDIA GPU" : "Run on NVIDIA GPU";
            GpuText.Text = "Now: " + GpuPreference.Describe(GpuPreference.Current(S.Registry, sel.Path)) + ". Applies the next time it starts.";
        }

        var app = SelectedApp();
        var pinned = app is not null && S.Config.BoostApps.Any(n => string.Equals(n, GameDetector.Normalize(app.Name), StringComparison.OrdinalIgnoreCase));
        PinButton.Content = pinned ? "Stop auto-boost" : "Always boost";
        PinnedText.Text = S.Config.BoostApps.Count == 0
            ? "Apps you mark \"always boost\" get Game Boost automatically as soon as they open."
            : "Always boosted: " + string.Join(", ", S.Config.BoostApps);
    }

    private void AutoBoost_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.Config.AutoBoost = AutoBoostCheck.IsChecked == true;
        S.SaveConfig();
    }

    private void UpdateBoostUi()
    {
        var b = S.Boost;
        App.Tray?.SetBoost(b.Active, b.GameName);
        UpdateFpsMonitor(b);
        if (b.Active)
        {
            HeroTitle.Text = b.GameName is null ? "Game Boost is on" : $"Boosting {b.GameName}";
            HeroText.Text = $"{b.SuppressedCount} background apps slowed" +
                            (b.PausedServices > 0 ? $", {b.PausedServices} background services paused" : "") +
                            (b.FreedMb > 0 ? $", {b.FreedMb:N0} MB of standby memory freed" : "") +
                            ". Everything goes back to normal when you stop." +
                            (b.EfficiencyNote is string note ? " " + note : "");
            BoostButton.Content = "Stop Boost";
            StatusLed.Fill = (Brush)FindResource("Accent");
            StatusLed.Effect = (System.Windows.Media.Effects.Effect)FindResource("RedGlow");
            StatusState.Text = "BOOST ON";
            StatusApp.Text = b.GameName ?? "General boost";
            SidebarStatus.Text = "Boost is on";
            SidebarStatus.Foreground = (Brush)FindResource("Good");
            SidebarDetail.Text = b.GameName ?? "Manual boost";
        }
        else
        {
            HeroTitle.Text = "Game Boost is off";
            HeroText.Text = "Uses a fast power plan, puts your game first, slows background apps and frees memory. All undone when you stop." +
                            (_lastSession is { } ls ? $" Last boost: {ls.AvgFps:0} FPS average, {ls.Low1Fps:0} FPS 1% low." : "");
            BoostButton.Content = "Start Boost";
            StatusLed.Fill = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x44));
            StatusLed.Effect = null;
            StatusState.Text = "BOOST OFF";
            StatusApp.Text = "Nothing boosted";
            SidebarStatus.Text = "Boost is off";
            SidebarStatus.Foreground = (Brush)FindResource("Text");
            SidebarDetail.Text = "Nothing changed on your PC";
        }
    }

    private async Task QuickScanAsync()
    {
        var results = await Task.Run(() => CleanupCatalog.Build().Where(c => !c.RecycleBin && c.DefaultOn).Select(S.Cleanup.Scan).ToList());
        long bytes = results.Sum(r => r.Bytes);
        QuickCleanText.Text = bytes > 0
            ? $"About {Format(bytes)} of junk files can be removed."
            : "Your PC is already clean.";
    }

    // ---- cleanup ----------------------------------------------------------------------------------------

    private bool _cleanAutoScanned;

    private void CleanTab_Checked(object sender, RoutedEventArgs e)
    {
        if (CleanupScroll is null || SpaceScroll is null) return; // fires during InitializeComponent
        bool space = CleanTabSpace.IsChecked == true;
        CleanupScroll.Visibility = CleanBar.Visibility = space ? Visibility.Collapsed : Visibility.Visible;
        SpaceScroll.Visibility = space ? Visibility.Visible : Visibility.Collapsed;
        if (space && SpaceHost.Children.Count == 0) BuildSpace();
    }

    // ---- cleanup: big files and folders on every drive ----------------------------------------------------

    private void BuildSpace()
    {
        SpaceHost.Children.Clear();
        SpaceHost.Children.Add(new TextBlock
        {
            Text = "Pick a drive and press Analyze. It only reads (big drives take a few minutes) and shows what takes the space. " +
                   "Nothing is deleted until you choose a file, and then it goes to the Recycle Bin, so you can get it back.",
            Style = (Style)FindResource("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 14),
        });
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            SpaceHost.Children.Add(DriveCard(d));
    }

    private Border DriveCard(DriveInfo d)
    {
        long total = d.TotalSize, free = d.AvailableFreeSpace;
        var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : "  " + d.VolumeLabel;
        var head = Texts(d.Name.TrimEnd('\\') + label, $"{Format(free)} free of {Format(total)}");
        var bar = new ProgressBar { Style = (Style)FindResource("Gauge"), Value = total == 0 ? 0 : 100.0 * (total - free) / total, Width = 150, Margin = new Thickness(0, 0, 16, 0) };
        var btn = new Button { Content = "Analyze", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(18, 6, 18, 6), VerticalAlignment = VerticalAlignment.Center };
        var top = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } } };
        top.Children.Add(head);
        Grid.SetColumn(bar, 1); bar.VerticalAlignment = VerticalAlignment.Center; top.Children.Add(bar);
        Grid.SetColumn(btn, 2); top.Children.Add(btn);

        var status = new TextBlock { Style = (Style)FindResource("MutedText"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        var results = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        var body = new StackPanel();
        body.Children.Add(top); body.Children.Add(status); body.Children.Add(results);
        var card = Card(body);
        card.Margin = new Thickness(0, 0, 0, 14);

        CancellationTokenSource? cts = null;
        btn.Click += async (_, _) =>
        {
            if (cts is not null) { cts.Cancel(); btn.IsEnabled = false; return; }   // second press = Cancel
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            btn.Content = "Cancel";
            results.Children.Clear();
            status.Text = "Scanning...";
            var progress = new Progress<DiskProgress>(p => status.Text = $"Scanning {d.Name}: {p.Files:N0} files, {Format(p.Bytes)} so far...");
            try
            {
                var report = await Task.Run(() => DiskScanner.Scan(d.RootDirectory.FullName, 100L * 1024 * 1024, 40, 15, progress, ct, folderDepth: 4));
                status.Text = (report.Cancelled ? "Stopped early. " : "") +
                              $"Looked at {report.FilesSeen:N0} files ({Format(report.BytesSeen)}) on {d.Name.TrimEnd('\\')}. Windows' own folders are not included.";
                ShowDiskReport(results, status, report);
            }
            catch (Exception ex) { status.Text = "Scan failed: " + ex.Message; }
            finally { cts.Dispose(); cts = null; btn.Content = "Analyze"; btn.IsEnabled = true; }
        };
        return card;
    }

    private void ShowDiskReport(StackPanel host, TextBlock status, DiskReport r)
    {
        void Heading(string text) => host.Children.Add(new TextBlock
        {
            Text = text, FontSize = 12, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Accent"), Margin = new Thickness(2, 14, 0, 8),
        });

        if (r.Folders.Count > 0)
        {
            Heading("WHERE THE SPACE WENT");
            foreach (var f in r.Folders)
            {
                var name = System.IO.Path.GetFileName(f.Path);
                var row = SpaceRow(string.IsNullOrEmpty(name) ? f.Path : name, f.Path, Format(f.Bytes));
                var show = new Button { Content = "Show", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), FontSize = 14 };
                var path = f.Path;
                show.Click += (_, _) => ShowInExplorer(path, isFile: false);
                AddToRow(row, show);
                host.Children.Add(row);
            }
        }

        Heading(r.BigFiles.Count > 0 ? "BIGGEST FILES (100 MB AND UP)" : "NO FILES OVER 100 MB FOUND");
        foreach (var f in r.BigFiles)
        {
            var dir = System.IO.Path.GetDirectoryName(f.Path) ?? "";
            var note = Recycler.IsInstalledSoftware(f.Path) ? "   ·   part of an installed program or game: uninstall it instead" : $"   ·   changed {f.Modified:yyyy-MM-dd}";
            var row = SpaceRow(System.IO.Path.GetFileName(f.Path), dir + note, Format(f.Bytes));
            var show = new Button { Content = "Show", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), FontSize = 14 };
            var file = f;
            show.Click += (_, _) => ShowInExplorer(file.Path, isFile: true);
            AddToRow(row, show);
            if (!Recycler.IsProtected(f.Path))
            {
                var del = new Button { Content = "Recycle", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), FontSize = 14, Margin = new Thickness(8, 0, 0, 0) };
                del.Click += async (_, _) =>
                {
                    if (MessageBox.Show(this, $"Move this file to the Recycle Bin?\n\n{file.Path}\n{Format(file.Bytes)}\n\nYou can restore it from the Recycle Bin. The space comes back when the bin is emptied.",
                            "FrameLift", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    try
                    {
                        bool ok = await Task.Run(() => Recycler.Send(file.Path));
                        if (ok) { host.Children.Remove(row); status.Text = $"Moved {System.IO.Path.GetFileName(file.Path)} to the Recycle Bin. Empty it on the Junk files tab to get the {Format(file.Bytes)} back."; }
                        else status.Text = "Not moved. The file may be in use, or you cancelled.";
                    }
                    catch (Exception ex) { MessageBox.Show(this, ex.Message, "FrameLift", MessageBoxButton.OK, MessageBoxImage.Information); }
                };
                AddToRow(row, del);
            }
            host.Children.Add(row);
        }
    }

    private Border SpaceRow(string title, string subtitle, string size)
    {
        var text = Texts(title, subtitle);
        foreach (var tb in text.Children.OfType<TextBlock>()) tb.TextTrimming = TextTrimming.CharacterEllipsis;
        var sz = new TextBlock { Text = size, FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 16, Width = 90, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 14, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var g = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } } };
        g.Children.Add(text);
        Grid.SetColumn(sz, 1); g.Children.Add(sz);
        Grid.SetColumn(buttons, 2); g.Children.Add(buttons);
        var card = Card(g);
        card.Padding = new Thickness(16, 10, 16, 10);
        card.Margin = new Thickness(0, 0, 0, 8);
        return card;
    }

    private static void AddToRow(Border row, Button b) => ((StackPanel)((Grid)row.Child).Children[2]).Children.Add(b);

    private static void ShowInExplorer(string path, bool isFile)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", isFile ? $"/select,\"{path}\"" : $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { /* Explorer unavailable: nothing to show */ }
    }

    private static int GroupOrder(string group) => group switch { "Windows" => 0, "Graphics" => 1, "Browsers" => 2, "Apps" => 3, "Steam" => 4, _ => 5 };

    private void BuildCleanup()
    {
        CleanupHost.Children.Clear();
        _cleanRows.Clear();
        string? lastGroup = null;
        foreach (var c in CleanupCatalog.Build().OrderBy(c => GroupOrder(c.Group)))
        {
            if (c.Group != lastGroup)
            {
                lastGroup = c.Group;
                CleanupHost.Children.Add(new TextBlock
                {
                    Text = c.Group.ToUpperInvariant(), FontSize = 12, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Accent"),
                    Margin = new Thickness(4, CleanupHost.Children.Count == 0 ? 0 : 16, 0, 8),
                });
            }
            var box = new CheckBox { IsChecked = c.DefaultOn, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            var size = new TextBlock { Text = "Not scanned", Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center };
            var row = Card(new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto },
                },
            });
            var g = (Grid)((Border)row).Child;
            g.Children.Add(box);
            var text = Texts(c.Title, c.Description);
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            Grid.SetColumn(size, 2);
            g.Children.Add(size);
            CleanupHost.Children.Add(row);
            _cleanRows.Add((c, box, size));
        }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        ScanButton.IsEnabled = CleanButton.IsEnabled = false;
        CleanStatus.Text = "Scanning...";
        long total = 0;
        foreach (var (cat, _, size) in _cleanRows)
        {
            var r = await Task.Run(() => S.Cleanup.Scan(cat));
            size.Text = Format(r.Bytes);
            total += r.Bytes;
        }
        CleanStatus.Text = $"{Format(total)} found";
        ScanButton.IsEnabled = CleanButton.IsEnabled = true;
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var chosen = _cleanRows.Where(r => r.Box.IsChecked == true).ToList();
        if (chosen.Count == 0) return;
        ScanButton.IsEnabled = CleanButton.IsEnabled = false;
        CleanStatus.Text = "Cleaning...";
        long freed = 0;
        foreach (var (cat, _, size) in chosen)
        {
            freed += await Task.Run(() => S.Cleanup.Clean(cat));
            size.Text = Format((await Task.Run(() => S.Cleanup.Scan(cat))).Bytes);
        }
        CleanStatus.Text = $"Freed {Format(freed)}. Files that are in use were skipped.";
        ScanButton.IsEnabled = CleanButton.IsEnabled = true;
        _ = QuickScanAsync();
    }

    // ---- tweaks -----------------------------------------------------------------------------------------

    private void BuildTweaks()
    {
        TweaksHost.Children.Clear();
        TweakTabs.Children.Clear();
        _tweakSwitches.Clear();
        // Tweaks that do nothing on this Windows version are left out, not shown disabled.
        int build = Environment.OSVersion.Version.Build;
        var groups = TweakCatalog.All.Where(t => t.IsAvailable(build)).GroupBy(t => t.Category).ToList();
        if (!groups.Any(g => g.Key == _tweakTab)) _tweakTab = groups[0].Key;

        // One category at a time, so the page never becomes a wall of switches.
        foreach (var gr in groups)
        {
            int on = gr.Count(t => S.Tweaks.IsApplied(t.Id));
            var tab = new RadioButton
            {
                Style = (Style)FindResource("PillTab"), GroupName = "tweakTabs", IsChecked = gr.Key == _tweakTab,
                Content = on > 0 ? $"{gr.Key}  ({on} on)" : gr.Key,
            };
            var key = gr.Key;
            tab.Checked += (_, _) => { if (_tweakTab != key) { _tweakTab = key; BuildTweaks(); } };
            TweakTabs.Children.Add(tab);
        }

        foreach (var group in groups.Where(g => g.Key == _tweakTab))
        {
            foreach (var t in group)
            {
                var sw = new CheckBox
                {
                    Style = (Style)FindResource("Switch"), IsChecked = S.Tweaks.IsApplied(t.Id), Tag = t,
                };
                sw.Click += Tweak_Click;
                _tweakSwitches[t.Id] = sw;

                var desc = t.Description + (t.NeedsSignOut ? " Takes effect after you sign out." : "");
                var text = Texts(t.Title, desc);
                if (t.Evidence.Length > 0)
                {
                    ((StackPanel)text).Children.Add(new TextBlock
                    {
                        Text = "EVIDENCE: " + t.Evidence, FontSize = 12, FontWeight = FontWeights.SemiBold,
                        Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 4, 0, 0),
                    });
                }
                if (t.Risk == Risk.Medium)
                {
                    ((StackPanel)text).Children.Insert(1, new TextBlock
                    {
                        Text = "MEDIUM RISK, read before enabling", FontSize = 12, FontWeight = FontWeights.SemiBold,
                        Foreground = (Brush)FindResource("Warn"), Margin = new Thickness(0, 2, 0, 1),
                    });
                }

                var g = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = GridLength.Auto },
                    },
                };
                g.Children.Add(text);
                Grid.SetColumn(sw, 1);
                g.Children.Add(sw);
                var card = Card(g);
                card.ToolTip = MakeTip(string.Join(Environment.NewLine, TweakPreview.Describe(t, S.Registry)));
                TweaksHost.Children.Add(card);
            }
        }
    }

    private async void Tweak_Click(object sender, RoutedEventArgs e)
    {
        var sw = (CheckBox)sender;
        var t = (TweakDef)sw.Tag;
        sw.IsEnabled = false;
        try
        {
            if (sw.IsChecked == true)
            {
                if (!await OfferRestorePointAsync()) { sw.IsChecked = false; return; }
                await Task.Run(() => S.Tweaks.Apply(t));
            }
            else
            {
                await Task.Run(() => S.Tweaks.Revert(t.Id));
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "That change could not be made: " + ex.Message, "FrameLift", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            sw.IsChecked = S.Tweaks.IsApplied(t.Id); // show what is really in effect
            sw.IsEnabled = true;
            RefreshUndoText();
        }
    }

    /// <summary>Before the first change ever made, offer a Windows restore point. Returns false if the user cancels.</summary>
    private async Task<bool> OfferRestorePointAsync()
    {
        if (S.Config.RestorePointOffered) return true;
        var answer = MessageBox.Show(this,
            "Before the first change, FrameLift can create a Windows restore point so you can roll your whole PC back if needed.\n\nCreate one now?",
            "FrameLift", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return false;
        S.Config.RestorePointOffered = true;
        S.SaveConfig();
        if (answer == MessageBoxResult.Yes)
        {
            var problem = await Task.Run(() => RestorePoint.Create("FrameLift - before changes"));
            if (problem is not null)
                MessageBox.Show(this, problem + "\n\nYour changes can still be undone from the Safety & undo page.", "FrameLift",
                    MessageBoxButton.OK, MessageBoxImage.Information);
        }
        return true;
    }

    // ---- profiles ---------------------------------------------------------------------------------------

    // Games found on this PC, with tweaks detected from their own config files. Scanning reads a lot of folders, so it
    // runs once in the background and is cached until the user presses Rescan.
    private IReadOnlyList<InstalledGame>? _gameCache;
    private bool _scanning;

    private void StartGameScan()
    {
        if (_scanning || !Features.GameSettings) return;
        _scanning = true;
        _ = Task.Run(() => GameScanner.ForThisPc().Scan(GameLocator.ForThisPc())).ContinueWith(t =>
        {
            _scanning = false;
            _gameCache = t.IsFaulted ? Array.Empty<InstalledGame>() : t.Result;
            BuildProfiles();
            BuildGames();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private List<InstalledGame> InstalledGames()
    {
        if (!Features.GameSettings) return new List<InstalledGame>(); // parked: profiles then change no game files
        if (_gameCache is null) StartGameScan();
        return (_gameCache ?? Array.Empty<InstalledGame>()).ToList();
    }

    private void BuildProfiles()
    {
        ProfilesHost.Children.Clear();
        var installed = InstalledGames();
        foreach (var p in ProfileCatalog.All)
        {
            var plan = S.Profiles.Plan(p, installed);
            var text = Texts(p.Name, p.Tagline);
            ((TextBlock)((StackPanel)text).Children[0]).FontSize = 17;
            ((StackPanel)text).Children.Add(new TextBlock
            {
                Text = plan.Count == 0 ? "Everything in this profile is already on." : $"{plan.Count} change{(plan.Count == 1 ? "" : "s")} to make",
                Foreground = (Brush)FindResource(plan.Count == 0 ? "Good" : "Accent"), FontSize = 16, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 6, 0, 0),
            });
            var btn = new Button
            {
                Content = plan.Count == 0 ? "Applied" : "Review and apply", Style = (Style)FindResource(plan.Count == 0 ? "GhostButton" : "PrimaryButton"),
                IsEnabled = plan.Count > 0, VerticalAlignment = VerticalAlignment.Center, MinWidth = 150,
            };
            var profile = p;
            btn.Click += async (_, _) => await ApplyProfile(profile, btn);
            var g = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto },
                },
            };
            g.Children.Add(text);
            Grid.SetColumn(btn, 1);
            g.Children.Add(btn);
            var card = Card(g);
            card.Padding = new Thickness(22, 18, 22, 18);
            ProfilesHost.Children.Add(card);
        }
    }

    private async Task ApplyProfile(Profile p, Button btn)
    {
        var installed = InstalledGames();
        var plan = S.Profiles.Plan(p, installed);
        if (plan.Count == 0) return;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{p.Name} will make these {plan.Count} changes:").AppendLine();
        foreach (var s in plan.Take(25)) sb.AppendLine((s.Risky ? "  ! " : "  - ") + s.Text);
        if (plan.Count > 25) sb.AppendLine($"  ...and {plan.Count - 25} more");
        if (plan.Any(s => s.Risky)) sb.AppendLine().AppendLine("Items marked ! are medium risk or make games look much worse.");
        sb.AppendLine().AppendLine("Everything can be undone from the Safety page. Continue?");
        if (MessageBox.Show(this, sb.ToString(), "FrameLift", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!await OfferRestorePointAsync()) return;

        btn.IsEnabled = false;
        var result = await Task.Run(() => S.Profiles.Apply(p, installed));
        var msg = $"{result.Applied} change{(result.Applied == 1 ? "" : "s")} applied.";
        if (result.Skipped.Count > 0)
            msg += $"\n\n{result.Skipped.Count} skipped:\n" + string.Join("\n", result.Skipped.Take(8).Select(x => "  - " + x));
        MessageBox.Show(this, msg, "FrameLift", MessageBoxButton.OK, MessageBoxImage.Information);
        BuildProfiles();
        RefreshUndoText();
    }

    // ---- games ------------------------------------------------------------------------------------------

    private string? _openGame;
    private string? _steamRoot;
    private readonly Dictionary<string, ImageSource?> _coverCache = new();

    /// <summary>The game's cover from Steam's own library cache, decoded small. Null when there is none (Epic/GOG, or Steam has not fetched it).</summary>
    private ImageSource? Cover(GameDef game)
    {
        if (_coverCache.TryGetValue(game.Id, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            var art = GameArt.Find(_steamRoot ??= SteamLocator.SteamRoot(), game.SteamAppId);
            if (art is not null)
            {
                var bi = new System.Windows.Media.Imaging.BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(art.Path);
                bi.DecodePixelWidth = art.Portrait ? 300 : 600;
                bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                img = bi;
            }
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UriFormatException or InvalidOperationException) { }
        _coverCache[game.Id] = img;
        return img;
    }

    /// <summary>How many tweaks come from the game's own settings (files or registry), not counting NVIDIA driver tweaks that every game has.</summary>
    private static int GameSettingCount(GameDef g) => g.Tweaks.Count(t => t.Nv.Count == 0);

    /// <summary>One cover tile. With art it shows the picture; without, a dark tile with the game's initials. Games FrameLift can tweak get a red edge and a count badge.</summary>
    private Border GameTile(GameDef game, double w, double h, bool interactive)
    {
        var cover = Cover(game);
        // The red edge and badge mean "settings found in this game's own files". NVIDIA driver tweaks exist for every game, so they do not count here.
        int own = GameSettingCount(game);
        bool tweakable = own > 0;
        var frame = new Border
        {
            Width = w, Height = h, CornerRadius = new CornerRadius(w > 120 ? 10 : 8), BorderThickness = new Thickness(tweakable ? 2 : 1),
            BorderBrush = (Brush)FindResource(tweakable ? "Accent" : "Line"), Background = (Brush)FindResource("Card"),
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1),
            Opacity = tweakable || !interactive ? 1 : 0.78, SnapsToDevicePixels = true,
        };
        var layers = new Grid();
        if (cover is not null)
            layers.Children.Add(new Border { CornerRadius = new CornerRadius(w > 120 ? 8 : 6), Background = new ImageBrush(cover) { Stretch = Stretch.UniformToFill } });
        else
        {
            // No art: stable dark tint from the name, so each game keeps its colour between scans.
            int hash = game.Name.Aggregate(17, (a, c) => unchecked(a * 31 + c));
            var tint = Color.FromRgb((byte)(40 + Math.Abs(hash) % 40), (byte)(18 + Math.Abs(hash / 7) % 16), (byte)(24 + Math.Abs(hash / 13) % 22));
            layers.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(w > 120 ? 8 : 6),
                Background = new LinearGradientBrush(tint, Color.FromRgb(14, 14, 18), 90),
            });
            var initials = string.Concat(game.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(p => char.IsLetterOrDigit(p[0])).Take(3).Select(p => char.ToUpperInvariant(p[0])));
            layers.Children.Add(new TextBlock
            {
                Text = initials, FontSize = w > 120 ? 44 : 26, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 24),
            });
        }

        // Name strip: always on art-less tiles, on hover for covers (the cover usually has the title printed on it already).
        var nameStrip = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(10, 22, 10, 9), Opacity = cover is null ? 1 : 0,
            CornerRadius = new CornerRadius(0, 0, w > 120 ? 8 : 6, w > 120 ? 8 : 6),
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(235, 0, 0, 0), 90),
            Child = new TextBlock
            {
                Text = game.Name, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = w > 120 ? 14 : 11,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = w > 120 ? 40 : 30,
            },
        };
        if (interactive) layers.Children.Add(nameStrip);

        if (tweakable && interactive)
            layers.Children.Add(new Border
            {
                Background = (Brush)FindResource("Accent"), CornerRadius = new CornerRadius(0, 8, 0, 8), Padding = new Thickness(9, 3, 9, 3),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = own.ToString(), Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 13 },
            });
        frame.Child = layers;

        if (interactive)
        {
            frame.Cursor = System.Windows.Input.Cursors.Hand;
            frame.ToolTip = MakeTip(game.Name + (tweakable ? $"\n{own} game setting{(own == 1 ? "" : "s")} found in its own files" : "\nNo settings found in its own files yet")
                                    + (game.Tweaks.Any(t => t.Nv.Count > 0) ? "\nNVIDIA driver tweaks available" : "")
                                    + (game.AntiCheat ? "\nOnline anti-cheat: safe tweaks only" : ""));
            frame.MouseEnter += (_, _) =>
            {
                nameStrip.Opacity = 1;
                if (frame.RenderTransform is ScaleTransform st) { st.ScaleX = 1.04; st.ScaleY = 1.04; }
                frame.Effect = (System.Windows.Media.Effects.Effect)FindResource("RedGlow");
                frame.BorderBrush = (Brush)FindResource("Accent");
                frame.Opacity = 1;
            };
            frame.MouseLeave += (_, _) =>
            {
                nameStrip.Opacity = cover is null ? 1 : 0;
                if (frame.RenderTransform is ScaleTransform st) { st.ScaleX = 1; st.ScaleY = 1; }
                frame.Effect = null;
                frame.BorderBrush = (Brush)FindResource(tweakable ? "Accent" : "Line");
                frame.Opacity = tweakable ? 1 : 0.78;
            };
        }
        return frame;
    }

    private void GameSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading) BuildGames();
    }

    private void BuildGames()
    {
        GamesHost.Children.Clear();
        GameSearchBar.Visibility = _openGame is null ? Visibility.Visible : Visibility.Collapsed;

        if (_gameCache is null)
        {
            StartGameScan();
            GamesHost.Children.Add(new TextBlock
            {
                Text = "Looking through your game libraries and settings folders...", Style = (Style)FindResource("MutedText"), Margin = new Thickness(2, 8, 0, 0),
            });
            return;
        }

        // Games with settings FrameLift can change come first.
        var rows = _gameCache
            .Select(ig => (Game: ig.Def, Dir: ig.InstallDir, Installed: true))
            .OrderByDescending(r => GameSettingCount(r.Game) > 0).ThenBy(r => r.Game.Name, StringComparer.OrdinalIgnoreCase).ToList();

        if (_openGame is not null) rows = rows.Where(r => r.Game.Id == _openGame).ToList();
        else
        {
            var query = (GameSearch.Text ?? "").Trim();
            if (query.Length > 0) rows = rows.Where(r => r.Game.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

            // Summary line and Rescan above the grid.
            int withTweaks = _gameCache.Count(g => GameSettingCount(g.Def) > 0);
            var bar = new Grid { Margin = new Thickness(2, 0, 0, 12) };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.Children.Add(new TextBlock
            {
                Text = $"{_gameCache.Count} games  ·  {withTweaks} with settings found in their own files", Style = (Style)FindResource("MutedText"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            var rescan = new Button
            {
                Content = "Rescan", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(14, 6, 14, 6),
            };
            rescan.Click += (_, _) => { _gameCache = null; BuildGames(); };
            Grid.SetColumn(rescan, 1);
            bar.Children.Add(rescan);
            GamesHost.Children.Add(bar);
        }

        if (rows.Count == 0)
        {
            GamesHost.Children.Add(new TextBlock
            {
                Text = _gameCache.Count == 0
                    ? "No installed games found. FrameLift reads Steam, Epic and GOG libraries."
                    : "No game matches that name.",
                Style = (Style)FindResource("MutedText"), Margin = new Thickness(2, 8, 0, 0),
            });
            return;
        }

        if (_openGame is null)
        {
            // Library view: a wall of cover art, like Steam's own grid. Click a cover to open that game.
            var wall = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var r in rows)
            {
                var tile = GameTile(r.Game, 150, 225, true);
                tile.Margin = new Thickness(0, 0, 14, 14);
                var id = r.Game.Id;
                tile.MouseLeftButtonUp += (_, _) => { _openGame = id; BuildGames(); };
                wall.Children.Add(tile);
            }
            GamesHost.Children.Add(wall);
            return;
        }

        foreach (var (game, dir, installed) in rows)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(new TextBlock { Text = game.Name, Style = (Style)FindResource("H2") });
            head.Children.Add(new TextBlock
            {
                Text = GameSettingCount(game) > 0 ? $"  {GameSettingCount(game)} GAME SETTING{(GameSettingCount(game) == 1 ? "" : "S")} FOUND" : "  NO GAME SETTINGS FOUND YET",
                FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource(GameSettingCount(game) > 0 ? "Good" : "Muted"),
            });
            if (game.AntiCheat)
                head.Children.Add(new TextBlock
                {
                    Text = "  ONLINE ANTI-CHEAT: SAFE TWEAKS ONLY", FontSize = 12, FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("Warn"),
                });

            // Panel view: back button, the game's cover and name, then its tweaks.
            var back = new Button
            {
                Content = "\u2190  All games", Style = (Style)FindResource("GhostButton"),
                HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 0, 14),
            };
            back.Click += (_, _) => { _openGame = null; BuildGames(); };
            GamesHost.Children.Add(back);
            head.Margin = new Thickness(16, 0, 0, 0);
            var headRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 16) };
            headRow.Children.Add(GameTile(game, 90, 135, false));
            headRow.Children.Add(head);
            GamesHost.Children.Add(headRow);
            if (GameSettingCount(game) == 0)
                GamesHost.Children.Add(new TextBlock
                {
                    Text = "FrameLift found no settings in this game's own files that it can safely change (it reads INI, CFG, XML and JSON files and Unity-style registry values). " +
                           "Run the game once so it creates its settings, then press Rescan. Games that store settings in a binary file are not editable. The NVIDIA driver tweaks below still work.",
                    Style = (Style)FindResource("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 0),
                });

            // One-click levels: everything up to and including that level, for this game only.
            var levels = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
            foreach (var (label, tier) in new[] { ("Light", Tier.Safe), ("Reduced", Tier.Aggressive), ("Below minimum", Tier.Extreme) })
            {
                if (game.AntiCheat && tier > Tier.Safe) continue;
                if (!game.Tweaks.Any(t => t.Tier == tier)) continue;
                var lb = new Button
                {
                    Content = "Apply " + label, Style = (Style)FindResource(tier == Tier.Safe ? "GhostButton" : "PrimaryButton"),
                    IsEnabled = installed, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(16, 8, 16, 8),
                };
                var thisGame = new InstalledGame(game, dir);
                var thisTier = tier;
                lb.Click += async (_, _) => await ApplyGameLevel(thisGame, thisTier, label);
                levels.Children.Add(lb);
            }
            GamesHost.Children.Add(levels);

            foreach (var t in game.Tweaks.Where(t => !(game.AntiCheat && t.Tier > Tier.Safe)))
            {
                var sw = new CheckBox
                {
                    Style = (Style)FindResource("Switch"), IsChecked = S.Games.IsApplied(game, t), IsEnabled = installed || S.Games.IsApplied(game, t),
                };
                var captured = (game, t, dir);
                sw.Click += async (_, _) => await GameTweak_Click(sw, captured.game, captured.t, captured.dir);

                var text = Texts(t.Title, t.Description + (installed ? "" : " Install the game and run it once to use this."));
                ((StackPanel)text).Children.Insert(1, new TextBlock
                {
                    Text = t.Tier switch
                    {
                        Tier.Safe => "LEVEL 1  LIGHT: stays inside the game's menu range",
                        Tier.Aggressive => "LEVEL 2  REDUCED: the game will look noticeably worse",
                        _ => "LEVEL 3  BELOW MENU MINIMUM: may look broken, report any crash",
                    },
                    FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 1),
                    Foreground = (Brush)FindResource(t.Tier == Tier.Safe ? "Good" : "Warn"),
                });
                var g = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = GridLength.Auto },
                    },
                };
                g.Children.Add(text);
                Grid.SetColumn(sw, 1);
                g.Children.Add(sw);
                var card = Card(g);
                // One short line per change (setting name and new value), then the source. Never the full XML path.
                var lines = t.Settings.Select(s => $"{s.Key} = {s.Value}")
                    .Concat(t.Xml.Select(x => $"{(x.Attribute ?? x.Path.Split('/')[^1])} = {x.Value}"))
                    .Concat(t.Json.Select(j => $"{j.Path.Split('/')[^1]} = {j.Value}"))
                    .Concat(t.Registry.Select(r => $"{r.Name} = {r.Value}"))
                    .Concat(t.Nv.Select(n => $"driver setting 0x{n.Id:X8} = 0x{n.Value:X}"));
                var places = t.Files
                    .Concat(t.Registry.Count > 0 ? new[] { "the registry (" + string.Join(", ", t.Registry.Select(r => r.Path).Distinct()) + ")" } : Array.Empty<string>())
                    .Concat(t.Nv.Count > 0 ? new[] { "the NVIDIA driver profile for " + string.Join(", ", game.Executables.Take(3)) } : Array.Empty<string>());
                card.ToolTip = MakeTip("Changes in " + string.Join(", ", places) + ":" + Environment.NewLine + string.Join(Environment.NewLine, lines)
                                       + Environment.NewLine + Environment.NewLine + "Source: " + t.Source);
                GamesHost.Children.Add(card);
            }
        }
    }
    private async Task ApplyGameLevel(InstalledGame ig, Tier tier, string label)
    {
        var steps = ProfileService.GameSteps(new Profile("lvl", label, "", Array.Empty<string>(), tier), new[] { ig })
            .Where(s => !S.Games.IsApplied(s.Game, s.Tweak)).ToList();
        if (steps.Count == 0)
        {
            MessageBox.Show(this, $"Everything at this level is already on for {ig.Def.Name}.", "FrameLift", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var text = $"{label} will change {ig.Def.Name} like this:\n\n" + string.Join("\n", steps.Select(s => "  - " + s.Tweak.Title))
                   + (tier == Tier.Extreme ? "\n\nThis goes below what the game's own menu allows. Your original files are backed up and 'Undo all changes' restores them." : "")
                   + "\n\nContinue?";
        if (MessageBox.Show(this, text, "FrameLift", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!await OfferRestorePointAsync()) return;

        var failed = new List<string>();
        await Task.Run(() =>
        {
            foreach (var (g, t, d) in steps)
                try { S.Games.Apply(g, t, d); } catch (Exception e) { failed.Add(t.Title + ": " + e.Message); }
        });
        if (failed.Count > 0)
            MessageBox.Show(this, "Some changes could not be made:\n\n" + string.Join("\n", failed), "FrameLift", MessageBoxButton.OK, MessageBoxImage.Information);
        BuildGames();
        RefreshUndoText();
    }

    private async Task GameTweak_Click(CheckBox sw, GameDef game, GameTweak t, string? dir)
    {
        sw.IsEnabled = false;
        try
        {
            if (sw.IsChecked == true)
            {
                if (!await OfferRestorePointAsync()) { sw.IsChecked = false; return; }
                await Task.Run(() => S.Games.Apply(game, t, dir));
            }
            else await Task.Run(() => S.Games.Revert(game, t, dir));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "FrameLift", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            sw.IsChecked = S.Games.IsApplied(game, t);
            sw.IsEnabled = true;
            RefreshUndoText();
        }
    }

    // ---- scaler -----------------------------------------------------------------------------------------

    private List<AppWindow> _scalerList = new();
    private bool _scalerBuilt;

    private static readonly string[] FrameGenChoices =
    {
        "Off: only upscale", "Match my screen's refresh rate (recommended)", "Fixed: double the frames", "Fixed: triple the frames", "Fixed: quadruple the frames",
    };
    private static readonly string[] SharpnessChoices = { "Soft", "Normal", "Sharp", "Maximum" };
    private static readonly float[] SharpnessValues = { 0.25f, 0.5f, 0.75f, 1f };

    private void BuildScalerPage()
    {
        if (!_scalerBuilt)
        {
            _scalerBuilt = true;
            foreach (var c in FrameGenChoices) ScalerFrameGen.Items.Add(c);
            foreach (var c in SharpnessChoices) ScalerSharp.Items.Add(c);
            ScalerFrameGen.SelectedIndex = Math.Clamp(S.Config.ScalerFrameGen, 0, FrameGenChoices.Length - 1);
            ScalerSharp.SelectedIndex = Math.Clamp(S.Config.ScalerSharpness, 0, SharpnessChoices.Length - 1);
            ScalerUpscale.IsChecked = S.Config.ScalerUpscale;
            ScalerVSync.IsChecked = S.Config.ScalerVSync;
        }
        RefreshScalerTargets();
        UpdateScalerButton();
    }

    private void ScalerRefresh_Click(object sender, RoutedEventArgs e) => RefreshScalerTargets();

    private void RefreshScalerTargets()
    {
        var keep = ScalerTarget.SelectedIndex >= 0 && ScalerTarget.SelectedIndex < _scalerList.Count ? _scalerList[ScalerTarget.SelectedIndex].Pid : (int?)null;
        var never = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer", "applicationframehost", "textinputhost", "searchhost" };
        _scalerList = BoostTargets.Candidates(BoostTargets.Snapshot(), Environment.ProcessId, never).ToList();
        ScalerTarget.Items.Clear();
        foreach (var w in _scalerList) ScalerTarget.Items.Add($"{w.Name}  -  {w.Title}");
        // Prefer what was chosen before, then the game Boost is running, so the common case needs no clicking.
        int pick = keep is int k ? _scalerList.FindIndex(w => w.Pid == k) : -1;
        if (pick < 0 && S.Boost.GamePid != 0) pick = _scalerList.FindIndex(w => w.Pid == S.Boost.GamePid);
        ScalerTarget.SelectedIndex = pick;
    }

    private FrameLift.Scaler.ScalerSettings ReadScalerSettings()
    {
        int choice = Math.Max(0, ScalerFrameGen.SelectedIndex);
        S.Config.ScalerFrameGen = choice;
        S.Config.ScalerSharpness = Math.Max(0, ScalerSharp.SelectedIndex);
        S.Config.ScalerUpscale = ScalerUpscale.IsChecked == true;
        S.Config.ScalerVSync = ScalerVSync.IsChecked == true;
        S.SaveConfig();
        return new FrameLift.Scaler.ScalerSettings
        {
            Mode = choice switch { 0 => FrameLift.Scaler.FrameGenMode.Off, 1 => FrameLift.Scaler.FrameGenMode.MatchRefresh, _ => FrameLift.Scaler.FrameGenMode.Fixed },
            Multiplier = choice >= 2 ? choice : 2,                                   // list positions 2, 3, 4 are x2, x3, x4
            Upscale = S.Config.ScalerUpscale,
            Sharpness = SharpnessValues[Math.Clamp(S.Config.ScalerSharpness, 0, SharpnessValues.Length - 1)],
            VSync = S.Config.ScalerVSync,
        };
    }

    private void Scaler_Click(object sender, RoutedEventArgs e)
    {
        if (S.Scaler is { Running: true } active) { active.Stop(); return; }   // the Stopped event tidies up the button and message

        var target = ScalerTarget.SelectedIndex >= 0 && ScalerTarget.SelectedIndex < _scalerList.Count ? _scalerList[ScalerTarget.SelectedIndex] : null;
        if (target is null) { ScalerStatus.Text = "Pick the game's window first. Start the game, then press Refresh."; return; }
        IntPtr hwnd;
        try { using var p = System.Diagnostics.Process.GetProcessById(target.Pid); hwnd = p.MainWindowHandle; }
        catch (ArgumentException) { ScalerStatus.Text = $"{target.Name} is not running any more. Press Refresh."; return; }
        if (hwnd == IntPtr.Zero) { ScalerStatus.Text = $"{target.Name} has no window to capture."; return; }

        var session = FrameLift.Scaler.ScalerSession.Launch(hwnd, ReadScalerSettings(), out var problem);
        if (session is null) { ScalerStatus.Text = problem ?? "The scaler could not start."; return; }
        S.Scaler?.Dispose();
        S.Scaler = session;
        session.Stopped += () => Dispatcher.BeginInvoke(() => OnScalerStopped(session));
        ScalerStatus.Text = $"Starting on {target.Name}...";
        UpdateScalerButton();
    }

    private void OnScalerStopped(FrameLift.Scaler.ScalerSession session)
    {
        if (!ReferenceEquals(S.Scaler, session)) return;
        ScalerStatus.Text = session.StoppedBecause ?? "Stopped.";
        session.Dispose();
        S.Scaler = null;
        UpdateScalerButton();
    }

    private void UpdateScalerButton() => ScalerButton.Content = S.Scaler is { Running: true } ? "Stop scaler" : "Start scaler";

    private void ShowScalerStats(FrameLift.Scaler.ScalerSession s)
    {
        if (PageScaler.Visibility != Visibility.Visible) return;
        var st = s.Stats;
        if (!st.OverlayShown) { ScalerStatus.Text = "Running, waiting for the game to be in front. Click the game window."; return; }
        ScalerStatus.Text = $"Running: the game makes {st.CapturedFps} FPS, you see {st.ShownFps}. {st.SourceWidth}×{st.SourceHeight} to {st.OutputWidth}×{st.OutputHeight}. " +
                            (st.Generating ? "Building frames." : "Not building frames (off, or the game is already as fast as the screen).") +
                            $" Ctrl+Alt+F10 stops it.";
    }

    // ---- startup ----------------------------------------------------------------------------------------

    private void BuildStartup()
    {
        StartupHost.Children.Clear();
        var items = S.Startup.List();
        if (items.Count == 0)
        {
            StartupHost.Children.Add(new TextBlock { Text = "No startup apps found.", Style = (Style)FindResource("MutedText") });
            return;
        }
        foreach (var item in items)
        {
            var sw = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = item.Enabled, Tag = item };
            sw.Click += (_, _) =>
            {
                try { S.Startup.SetEnabled(item, sw.IsChecked == true); }
                catch (Exception ex)
                {
                    sw.IsChecked = !sw.IsChecked;
                    MessageBox.Show(this, "Could not change this startup app: " + ex.Message, "FrameLift",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                RefreshUndoText();
            };
            var g = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto },
                },
            };
            var text = Texts(item.Name, item.Source + "  |  " + item.Command);
            ((TextBlock)((StackPanel)text).Children[1]).TextTrimming = TextTrimming.CharacterEllipsis;
            ((TextBlock)((StackPanel)text).Children[1]).TextWrapping = TextWrapping.NoWrap;
            g.Children.Add(text);
            Grid.SetColumn(sw, 1);
            g.Children.Add(sw);
            StartupHost.Children.Add(Card(g));
        }
    }

    // ---- safety -----------------------------------------------------------------------------------------

    private void RefreshUndoText()
    {
        int tweaks = S.Journal.Owners().Count(o => o.StartsWith("tweak:") || o.StartsWith("startup:") || o.StartsWith("game:"));
        UndoText.Text = tweaks == 0
            ? "No changes are in effect. Your PC is as Windows left it."
            : $"{tweaks} change{(tweaks == 1 ? " is" : "s are")} in effect. This puts every one of them back exactly as it was.";
    }

    private async void UndoAll_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Undo every change FrameLift has made?", "FrameLift",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await Task.Run(() =>
        {
            if (S.Boost.Active) S.Boost.Stop();
            S.Reverter.RevertAll();
        });
        _autoStarted = false;
        BuildTweaks();
        BuildStartup();
        UpdateBoostUi();
        RefreshUndoText();
    }

    private async void RestorePoint_Click(object sender, RoutedEventArgs e)
    {
        RestoreStatus.Text = "Creating restore point...";
        var problem = await Task.Run(() => RestorePoint.Create("FrameLift"));
        RestoreStatus.Text = problem ?? "Restore point created.";
        if (problem is null) { S.Config.RestorePointOffered = true; S.SaveConfig(); }
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.Config.BoostEfficiency = OptEfficiency.IsChecked == true;
        S.Config.BoostSwitchPowerPlan = OptPower.IsChecked == true;
        S.Config.BoostHighQos = OptQos.IsChecked == true;
        S.Config.BoostPauseServices = OptPause.IsChecked == true;
        S.Config.BoostKeepComms = OptComms.IsChecked == true;
        S.Config.BoostPurgeMemory = OptMemory.IsChecked == true;
        S.Config.ThermalEaseOff = OptHeat.IsChecked == true;
        S.Config.ThermalSuspendAtCritical = OptSuspend.IsChecked == true;
        S.SaveConfig();
    }

    private void Ignore_LostFocus(object sender, RoutedEventArgs e)
    {
        S.Config.Ignored = IgnoreBox.Text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(GameDetector.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        S.SaveConfig();
    }

    // ---- small UI helpers -------------------------------------------------------------------------------

    private Border Card(UIElement child)
    {
        var b = new Border
        {
            Style = (Style)FindResource("CardBox"),
            Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 10),
            Child = child,
        };
        b.MouseEnter += (_, _) => b.Background = (Brush)FindResource("CardHover");
        b.MouseLeave += (_, _) => b.Background = (Brush)FindResource("Surface");
        return b;
    }

    /// <summary>A dark tooltip that wraps at a sensible width, so long text never stretches across the screen.</summary>
    private ToolTip MakeTip(string text) => new()
    {
        Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"), Padding = new Thickness(12, 9, 12, 9),
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, FontSize = 12 },
    };

    private StackPanel Texts(string title, string detail)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold });
        sp.Children.Add(new TextBlock { Text = detail, Style = (Style)FindResource("MutedText"), Margin = new Thickness(0, 2, 0, 0) });
        return sp;
    }

    private static string Format(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / 1073741824.0:0.0} GB"
        : bytes >= 1L << 20 ? $"{bytes / 1048576.0:0} MB"
        : bytes >= 1L << 10 ? $"{bytes / 1024.0:0} KB"
        : $"{bytes} B";
}
