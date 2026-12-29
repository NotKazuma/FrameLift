using System.Windows;
using System.Windows.Threading;
using FrameLift.Core;

namespace FrameLift;

/// <summary>The Updates page and the version button in the sidebar.</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _updateTimer = new();
    private UpdateInfo? _update;
    private bool _updateBusy;

    private void InitUpdates()
    {
        VersionButton.Content = "Version " + S.Updates.Current;
        UpdateTitle.Text = "FrameLift " + S.Updates.Current;
        OptUpdates.IsChecked = S.Config.CheckForUpdates;
        InitAutostart();

        // First check a little after start, so it never competes with sign-in or a game that is loading; then once a day.
        _updateTimer.Interval = TimeSpan.FromSeconds(20);
        _updateTimer.Tick += (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(24);
            if (S.Config.CheckForUpdates && !S.Boost.Active) _ = CheckForUpdateAsync(asked: false);
        };
        _updateTimer.Start();
    }

    private void InitAutostart()
    {
        if (!Updater.IsInstalled)
        {
            OptAutostart.IsEnabled = false;
            AutostartText.Text = "Only available in the installed version. Get FrameLift-Setup from the releases page.";
            return;
        }
        try { OptAutostart.IsChecked = Autostart.IsOn(); }
        catch (Exception ex) { OptAutostart.IsEnabled = false; AutostartText.Text = "Windows Task Scheduler could not be read: " + ex.Message; }
    }

    private void Version_Click(object sender, RoutedEventArgs e) => NavUpdates.IsChecked = true;

    private async void UpdateCheck_Click(object sender, RoutedEventArgs e) => await CheckForUpdateAsync(asked: true);

    /// <summary>A check the user did not ask for stays silent when it fails: being offline is not news.</summary>
    private async Task CheckForUpdateAsync(bool asked)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        UpdateCheckButton.IsEnabled = false;
        if (asked) UpdateStatus.Text = "Checking GitHub...";
        try
        {
            var found = await S.Updates.CheckAsync();
            bool isNews = found is not null && found.Version != _update?.Version;
            _update = found;
            ShowUpdate();
            if (!asked && isNews) App.Tray?.ShowUpdateHint(found!.Version);
        }
        catch (Exception ex)
        {
            if (asked) UpdateStatus.Text = "Could not check for updates: " + (ex is OperationCanceledException ? "GitHub did not answer." : ex.Message);
        }
        finally { _updateBusy = false; UpdateCheckButton.IsEnabled = true; }
    }

    private void ShowUpdate()
    {
        bool has = _update is not null;
        UpdateStatus.Text = has ? $"Version {_update!.Version} is ready to install." : $"You have the newest version. Checked at {DateTime.Now:t}.";
        UpdateButton.Content = has ? "Update to " + _update!.Version : "";
        UpdateButton.Visibility = UpdateHint.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        VersionButton.Content = has ? "Update to " + _update!.Version : "Version " + S.Updates.Current;
        VersionButton.Style = (Style)FindResource(has ? "PrimaryButton" : "GhostButton");
        NotesCard.Visibility = has && _update!.Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NotesText.Text = has ? PlainNotes(_update!.Notes) : "";
    }

    /// <summary>Release notes are Markdown; the page shows plain text, so the most common marks are removed.</summary>
    private static string PlainNotes(string md) => string.Join(Environment.NewLine, md.ReplaceLineEndings("\n").Split('\n')
        .Select(l => l.TrimStart('#', ' ').Replace("**", "").Replace("`", ""))
        .Select(l => l.StartsWith("- ") || l.StartsWith("* ") ? "•  " + l[2..] : l));

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_update is not { } update || _updateBusy) return;
        _updateBusy = true;
        UpdateButton.IsEnabled = UpdateCheckButton.IsEnabled = false;
        UpdateBar.Value = 0;
        UpdateBar.Visibility = Visibility.Visible;
        try
        {
            var progress = new Progress<double>(p =>
            {
                UpdateBar.Value = p * 100;
                if (_updateBusy) UpdateStatus.Text = $"Downloading {p:P0} of {Format(update.Size)}";
            });
            var setup = await Task.Run(() => S.Updates.DownloadAsync(update, progress));
            UpdateStatus.Text = "Installing...";
            Updater.StartInstaller(setup);
            App.Quit();
        }
        catch (Exception ex)
        {
            _updateBusy = false;
            UpdateStatus.Text = "The update was not installed: " + (ex is OperationCanceledException ? "the download stopped responding." : ex.Message);
            UpdateBar.Visibility = Visibility.Collapsed;
            UpdateButton.IsEnabled = UpdateCheckButton.IsEnabled = true;
        }
    }

    private void OptUpdates_Click(object sender, RoutedEventArgs e)
    {
        S.Config.CheckForUpdates = OptUpdates.IsChecked == true;
        S.SaveConfig();
    }

    private void OptAutostart_Click(object sender, RoutedEventArgs e)
    {
        try { Autostart.Set(OptAutostart.IsChecked == true); }
        catch (Exception ex)
        {
            OptAutostart.IsChecked = !(OptAutostart.IsChecked == true);
            AutostartText.Text = "Could not change this: " + ex.Message;
        }
    }
}
