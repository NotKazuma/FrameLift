using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FrameLift.Core;

namespace FrameLift;

/// <summary>The Performance page: FPS tests (Boost off/on, or before/after any change) and the history of each game.</summary>
public partial class MainWindow
{
    private enum TestKind { Boost, Before, After }

    private readonly DispatcherTimer _testTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly SessionRecorder _recorder = new();
    private FpsTest? _test;
    private TestKind _testKind;
    private AppWindow? _testApp;
    private bool _boostBefore, _autoBefore, _switching;
    private List<AppWindow> _testList = new();
    private List<string> _undoOwners = new();

    private void InitPerformance()
    {
        _testTimer.Tick += TestTick;
        S.Fps.Frame += ms => _test?.Frame(ms); // background thread; FpsTest locks
        TestTarget.SelectionChanged += (_, _) => UpdateTestButtons();
    }

    private void BuildPerformance()
    {
        FpsSetupCard.Visibility = FpsMonitor.Problem(FpsMonitor.ExePath) is null ? Visibility.Collapsed : Visibility.Visible;
        if (_test is null) RefreshTestTargets();
        BuildHistory();
    }

    // ---- PresentMon ---------------------------------------------------------------------------------------

    private async void FpsSetup_Click(object sender, RoutedEventArgs e)
    {
        FpsSetupButton.IsEnabled = false;
        FpsSetupText.Text = "Downloading PresentMon...";
        try
        {
            using var http = new HttpClient();
            await Task.Run(() => FpsMonitor.InstallAsync(http));
            FpsSetupCard.Visibility = Visibility.Collapsed;
            _fpsTriedPid = 0; // a game that is already boosted starts being measured now
            _fpsProblem = null;
            if (_test is null) UpdateFpsMonitor(S.Boost);
            UpdateTestButtons();
        }
        catch (Exception ex) { FpsSetupText.Text = "It could not be set up: " + ex.Message; }
        finally { FpsSetupButton.IsEnabled = true; }
    }

    // ---- choosing a game -----------------------------------------------------------------------------------

    private void TestTarget_Opened(object? sender, EventArgs e) => RefreshTestTargets();

    private void RefreshTestTargets()
    {
        var keep = TestApp()?.Pid ?? (S.Boost.GamePid != 0 ? S.Boost.GamePid : null as int?);
        var never = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer", "applicationframehost", "textinputhost", "searchhost" };
        _testList = BoostTargets.Candidates(BoostTargets.Snapshot(), Environment.ProcessId, never).ToList();
        TestTarget.Items.Clear();
        foreach (var w in _testList) TestTarget.Items.Add($"{w.Name}  -  {w.Title}");
        TestTarget.SelectedIndex = keep is int k ? _testList.FindIndex(w => w.Pid == k) : -1;
        UpdateTestButtons();
    }

    private AppWindow? TestApp() =>
        TestTarget.SelectedIndex >= 0 && TestTarget.SelectedIndex < _testList.Count ? _testList[TestTarget.SelectedIndex] : null;

    private void UpdateTestButtons()
    {
        bool running = _test is not null;
        var app = TestApp();
        bool ready = !running && app is not null && FpsSetupCard.Visibility != Visibility.Visible;
        var baseline = app is null ? null : S.History.Baseline(app.Name);
        TestBoostButton.IsEnabled = TestBeforeButton.IsEnabled = ready;
        TestAfterButton.IsEnabled = ready && baseline is not null;
        TestTarget.IsEnabled = BoostButton.IsEnabled = !running;
        TestCancelButton.Visibility = TestBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (running) return;
        BaselineText.Text = baseline is null
            ? "Measure before, change a setting or tweak (restart the game if it needs it), go back to the same spot, then measure after."
            : $"\"Before\" saved {When(baseline.At)}: {baseline.Pieces.Average(p => p.AvgFps):0} FPS. Change something, go back to the same spot, then measure after.";
    }

    // ---- running a test ------------------------------------------------------------------------------------

    private async void TestBoost_Click(object sender, RoutedEventArgs e) => await StartTest(TestKind.Boost);
    private async void TestBefore_Click(object sender, RoutedEventArgs e) => await StartTest(TestKind.Before);
    private async void TestAfter_Click(object sender, RoutedEventArgs e) => await StartTest(TestKind.After);
    private void TestCancel_Click(object sender, RoutedEventArgs e) => _test?.Fail("Test cancelled.");

    private async Task StartTest(TestKind kind)
    {
        if (_test is not null || TestApp() is not { } app) return;
        while (_busy) await Task.Delay(50); // a boost may just be starting or stopping
        if (_test is not null) return;

        // Boost switching on and off during the test must not show up in the history as play sessions.
        EndSession();
        _fpsTriedPid = 0;
        _fpsProblem = null;
        if (S.Fps.Start(app.Pid) is string why) { TestStatus.Text = why; if (S.Boost.Active) UpdateFpsMonitor(S.Boost); return; }

        _testKind = kind; _testApp = app;
        _boostBefore = S.Boost.Active; _autoBefore = _autoStarted;
        TestResultCard.Visibility = Visibility.Collapsed;
        _test = new FpsTest(kind == TestKind.Boost ? FpsTest.BoostPlan : FpsTest.PlainPlan, DateTime.UtcNow);
        UpdateTestButtons();
        _testTimer.Start();
        TestTick(null, EventArgs.Empty);
    }

    private async void TestTick(object? sender, EventArgs e)
    {
        if (_test is not { } test || _testApp is not { } app || _switching) return;
        if (!test.Finished && !Alive(app)) test.Fail("The game closed, so the test stopped.");
        if (test.Finished) { await FinishTest(test, app); return; }

        bool front = WindowProbe.ForegroundPid() == app.Pid;
        if (front && test.WantBoost is bool want && want != S.Boost.Active && !_busy)
        {
            _switching = true;
            try { await RunBoost(() => { if (want) S.Boost.Start(new RunningProc(app.Pid, app.Name)); else S.Boost.Stop(); }); }
            catch (Exception ex) { test.Fail("Boost could not be switched: " + ex.Message); }
            finally { _switching = false; }
        }
        test.Tick(DateTime.UtcNow, front, S.Boost.Active);
        TestBar.Value = test.Progress * 100;
        TestStatus.Text = test.State == FpsTestState.WaitingForGame
            ? "Click into the game and keep playing the same area. The test starts by itself."
            : $"Part {Math.Min(test.Pieces.Count + 1, test.PieceCount)} of {test.PieceCount}" +
              (test.WantBoost is bool b ? b ? ", Boost on" : ", Boost off" : "") + (test.State == FpsTestState.Settling ? ": settling..." : ": measuring...");
    }

    private static bool Alive(AppWindow app)
    {
        try { using var p = Process.GetProcessById(app.Pid); return p.ProcessName == app.Name; }
        catch (ArgumentException) { return false; }
    }

    private async Task FinishTest(FpsTest test, AppWindow app)
    {
        _testTimer.Stop();
        S.Fps.Stop();
        while (_busy) await Task.Delay(50);
        // Put Boost back the way the user had it. _test stays set until then, so automatic Boost keeps out of the way.
        if (_testKind == TestKind.Boost && S.Boost.Active != _boostBefore)
        {
            try { await RunBoost(() => { if (_boostBefore) S.Boost.Start(Alive(app) ? new RunningProc(app.Pid, app.Name) : null); else S.Boost.Stop(); }); }
            catch (Exception ex) { Debug.WriteLine("Restoring Boost after a test failed: " + ex.Message); }
        }
        _autoStarted = _autoBefore && S.Boost.Active;
        _test = null;
        UpdateTestButtons();
        UpdateBoostUi();
        System.Media.SystemSounds.Asterisk.Play(); // the user is in the game and cannot see this page

        if (test.State == FpsTestState.Failed) { TestStatus.Text = test.Error; return; }
        TestStatus.Text = "Done.";
        try { ShowTestResult(test, app); }
        catch (Exception ex) { TestStatus.Text = "The result could not be saved: " + ex.Message; }
    }

    private List<string> ChangeOwners() =>
        S.Journal.Owners().Where(o => o.StartsWith("tweak:") || o.StartsWith("startup:") || o.StartsWith("game:")).ToList();

    private void ShowTestResult(FpsTest test, AppWindow app)
    {
        if (_testKind == TestKind.Before)
        {
            S.History.SetBaseline(new FpsBaseline(app.Name, DateTime.Now, S.Boost.Active, test.Pieces.ToList(), ChangeOwners()));
            TestStatus.Text = "\"Before\" is saved. Now change something and measure after.";
            UpdateTestButtons();
            return;
        }

        IReadOnlyList<FpsPiece> first, second;
        string a, b, notes = "";
        _undoOwners = new();
        if (_testKind == TestKind.Boost)
        {
            first = test.Pieces.Where(p => !p.Boost).ToList(); second = test.Pieces.Where(p => p.Boost).ToList();
            a = "Boost off"; b = "Boost on";
            notes = "This is a three minute test. Heat builds up slowly, so Boost can matter more or less in a long session.";
        }
        else
        {
            var old = S.History.Baseline(app.Name)!;
            first = old.Pieces; second = test.Pieces;
            a = "Before"; b = "After";
            var now = ChangeOwners();
            _undoOwners = now.Except(old.Changes).ToList();
            int off = old.Changes.Except(now).Count();
            notes = (_undoOwners.Count > 0 ? $"Turned on in between: {string.Join(", ", _undoOwners.Select(OwnerTitle))}. " : "") +
                    (off > 0 ? $"{off} change{(off == 1 ? " was" : "s were")} turned off in between. " : "") +
                    (old.Boost != S.Boost.Active ? "Boost was on for only one of the two, so this compares that as well. " : "") +
                    "Two separate runs are never quite the same, so only changes of 5% or more count here.";
        }
        // Before and after are two visits to the spot, which differ more than pieces of one run do.
        var c = FpsCompare.Compare(first, second, _testKind == TestKind.Boost ? 2 : 5, WindowProbe.PrimaryRefreshRate());
        TestResultTitle.Text = Headline(c, _testKind == TestKind.Boost ? "Boost" : "The change", app.Name);
        TestResultTitle.Foreground = (Brush)FindResource(Overall(c) switch { FpsVerdict.Better => "Good", FpsVerdict.Worse => "Bad", _ => "Text" });
        ResultHost.Children.Clear();
        ResultHost.Children.Add(Row(true, "", a, b, "Change", "Normal variation"));
        ResultHost.Children.Add(MetricRow("Average FPS", c.Avg));
        ResultHost.Children.Add(MetricRow("1% low (stutter)", c.Low1));
        TestResultNotes.Text = notes;
        TestUndoButton.Visibility = _undoOwners.Count > 0 && Overall(c) != FpsVerdict.Better ? Visibility.Visible : Visibility.Collapsed;
        TestResultCard.Visibility = Visibility.Visible;
    }

    /// <summary>Average FPS decides; when it did not move, a clear change in the 1 % low does.</summary>
    private static FpsVerdict Overall(FpsComparison c) => c.Avg.Verdict != FpsVerdict.NoClearDifference ? c.Avg.Verdict : c.Low1.Verdict;

    private static string Headline(FpsComparison c, string what, string game)
    {
        if (c.CapFps is int cap && Overall(c) == FpsVerdict.NoClearDifference)
            return $"{game} sits at a {cap} FPS limit both times. Turn off VSync or the FPS cap to see a difference.";
        bool avg = c.Avg.Verdict != FpsVerdict.NoClearDifference;
        bool split = avg && c.Low1.Verdict != FpsVerdict.NoClearDifference && c.Low1.Verdict != c.Avg.Verdict;
        if (split) return $"{what} is mixed: average FPS went {(c.Avg.ChangePercent > 0 ? "up" : "down")}, but stutter got {(c.Low1.ChangePercent > 0 ? "better" : "worse")}.";
        var m = avg ? c.Avg : c.Low1;
        return Overall(c) switch
        {
            FpsVerdict.Better => avg ? $"{what} helps {game}: {m.ChangePercent:0}% more FPS." : $"{what} helps {game}: about the same FPS, but less stutter.",
            FpsVerdict.Worse => avg ? $"{what} makes {game} slower: {-m.ChangePercent:0}% less FPS." : $"{what} makes {game} stutter more.",
            _ => $"No clear difference in {game}. Any change is within what it varies by on its own.",
        };
    }

    private Grid MetricRow(string name, FpsMetric m) =>
        Row(false, name, $"{m.First:0.0}", $"{m.Second:0.0}", $"{m.ChangePercent:+0.0;-0.0;0.0}%", $"±{m.NoisePercent:0.0}%");

    private string OwnerTitle(string owner)
    {
        var id = owner[(owner.LastIndexOf(':') + 1)..];
        if (owner.StartsWith("tweak:")) return TweakCatalog.Find(owner["tweak:".Length..])?.Title ?? "a tweak";
        if (owner.StartsWith("startup:")) return "a startup app";
        return InstalledGames().SelectMany(g => g.Def.Tweaks).FirstOrDefault(t => t.Id == id)?.Title ?? id;
    }

    private async void TestUndo_Click(object sender, RoutedEventArgs e)
    {
        var owners = _undoOwners.ToHashSet();
        TestUndoButton.IsEnabled = false;
        // These are the newest entries in the journal, so taking them off newest first never disturbs an older change.
        await Task.Run(() => S.Reverter.RevertEntries(S.Journal.Entries.Where(x => owners.Contains(x.Owner)).ToList()));
        TestUndoButton.IsEnabled = true;
        TestUndoButton.Visibility = Visibility.Collapsed;
        TestStatus.Text = S.Reverter.Failures.Count == 0 ? "Undone. Restart the game if it was open." : "Some changes could not be undone: " + string.Join("; ", S.Reverter.Failures);
        BuildTweaks();
        BuildStartup();
        RefreshUndoText();
    }

    // ---- history -------------------------------------------------------------------------------------------

    private void EndSession()
    {
        if (_recorder.Finish(DateTime.Now, S.Fps.Session) is not { } session) return;
        try { S.History.Add(session); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Debug.WriteLine("History not saved: " + e.Message); }
        if (NavPerformance.IsChecked == true) BuildHistory();
    }

    /// <summary>Quitting (or updating) in the middle of a game still counts as a session.</summary>
    private void SaveSessionOnExit() { if (_test is null) EndSession(); }

    private void BuildHistory()
    {
        HistoryHost.Children.Clear();
        var games = S.History.ByGame();
        if (games.Count == 0)
        {
            HistoryHost.Children.Add(new TextBlock
            {
                Text = "Nothing yet. Every boosted game you play for three minutes or more shows up here.", Style = (Style)FindResource("MutedText"), TextWrapping = TextWrapping.Wrap,
            });
            return;
        }
        foreach (var (game, sessions) in games)
        {
            var body = new StackPanel();
            var head = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } } };
            head.Children.Add(Texts(game, $"{sessions.Count} session{(sessions.Count == 1 ? "" : "s")}, {Duration(sessions.Sum(s => s.Minutes))} played"));
            var forget = new Button { Content = "Clear", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            forget.Click += (_, _) =>
            {
                if (MessageBox.Show(this, $"Clear the history of {game}? This cannot be undone.", "FrameLift", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                try { S.History.Forget(game); } catch (Exception ex) { MessageBox.Show(this, "Could not clear it: " + ex.Message, "FrameLift"); }
                BuildHistory();
                UpdateTestButtons();
            };
            Grid.SetColumn(forget, 1);
            head.Children.Add(forget);
            body.Children.Add(head);
            if (GameHistory.Trend(sessions) is string trend)
                body.Children.Add(new TextBlock { Text = trend, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });

            var rows = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            body.Children.Add(rows);
            void Fill(int count)
            {
                rows.Children.Clear();
                rows.Children.Add(Row(true, "", "FPS", "1% low", "CPU avg / max", "GPU avg / max"));
                foreach (var s in sessions.Take(count))
                    rows.Children.Add(Row(false, $"{When(s.Start)}, {Duration(s.Minutes)}", Num(s.AvgFps), Num(s.Low1Fps), Temps(s.CpuAvg, s.CpuMax) + (s.Throttled ? " *" : ""), Temps(s.GpuAvg, s.GpuMax)));
                if (sessions.Take(count).Any(s => s.Throttled))
                    rows.Children.Add(new TextBlock { Text = "* the laptop was throttling", Style = (Style)FindResource("MutedText"), FontSize = 13, Margin = new Thickness(0, 6, 0, 0) });
                if (sessions.Count <= count) return;
                var more = new Button { Content = "Show more", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), FontSize = 14, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
                more.Click += (_, _) => Fill(count + 20);
                rows.Children.Add(more);
            }
            Fill(5);
            HistoryHost.Children.Add(Card(body));
        }
    }

    /// <summary>A table line: one wide label and four numbers.</summary>
    private Grid Row(bool header, params string[] cells)
    {
        var g = new Grid { Margin = new Thickness(0, 5, 0, 0) };
        for (int i = 0; i < cells.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(i == 0 ? 1.6 : 1, GridUnitType.Star) });
            var t = new TextBlock { Text = cells[i], TextTrimming = TextTrimming.CharacterEllipsis };
            if (header || i == 0) t.Style = (Style)FindResource("MutedText");
            Grid.SetColumn(t, i);
            g.Children.Add(t);
        }
        return g;
    }

    private static string Num(double? v) => v is double d ? d.ToString("0") : "--";
    private static string Temps(int? avg, int? max) => avg is null ? "--" : $"{avg} / {max}°C";
    private static string Duration(int minutes) => minutes < 60 ? $"{minutes} min" : $"{minutes / 60} h {minutes % 60} min";
    private static string When(DateTime t) =>
        t.Date == DateTime.Today ? $"today {t:t}" : t.Date == DateTime.Today.AddDays(-1) ? $"yesterday {t:t}" : t.ToString(t.Year == DateTime.Today.Year ? "d MMM" : "d MMM yyyy");
}
