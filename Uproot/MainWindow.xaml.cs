using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Uproot.Services;

namespace Uproot;

public partial class MainWindow : Window
{
    private List<InstalledApp> _all = [];
    private ListCollectionView? _view;
    private string _filter = "all";
    private string[] _words = [];
    private string _sort = "name";
    private bool _descending;
    private CancellationTokenSource _background = new();
    private CancellationTokenSource? _stopWaiting;
    private bool _busy;
    private Updater.Release? _update;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromMinutes(60) };

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Uproot {Updater.Current.ToString(3)}";
        SourceInitialized += (_, _) => WindowGlass.EnableAcrylic(this);
        Loaded += async (_, _) => { await Reload(); SearchBox.Focus(); StartUpdateChecks(); };
        Closed += (_, _) => _background.Cancel();
        PreviewKeyDown += Window_PreviewKeyDown;
        ShowSortHeaders();
        StartNudge();
    }

    // --- loading ---

    /// <summary>
    /// Reads the registry and the Store packages (both quick: nothing on disk is opened), shows the list, then finds
    /// icons and measures sizes in the background. Ticks and the chosen row survive a reload.
    /// </summary>
    private async Task Reload()
    {
        _background.Cancel();
        _background = new CancellationTokenSource();
        var token = _background.Token;
        var ticked = _all.Where(a => a.IsChecked).Select(Id).ToHashSet();
        var chosen = AppList.SelectedItem is InstalledApp c ? Id(c) : null;
        Status.Text = "Reading the installed apps…";

        var watch = Stopwatch.StartNew();
        var desktop = Task.Run(Inventory.Desktop);
        var store = Task.Run(() =>
        {
            try { return Inventory.Store(); }
            catch (Exception ex) { AppLog.Write($"Couldn't read the Store apps: {ex.Message}"); return new List<InstalledApp>(); }
        });
        var shelf = Task.Run(Ecosystem.ShelfGames);
        var apps = (await desktop).Concat(await store).ToList();
        var games = await shelf;
        foreach (var game in await Task.Run(() => Ecosystem.SqueezeGames(games)))
            foreach (var app in apps.Where(a => Paths.IsLocal(a.InstallLocation) && Paths.Within(a.InstallLocation!, game.Folder)))
                app.Squeeze = game;
        foreach (var (name, folder) in games)
            foreach (var app in apps.Where(a => Paths.IsLocal(a.InstallLocation) && Paths.Within(a.InstallLocation!, folder)))
                app.ShelfGame = name;
        AppLog.Write($"Listed {apps.Count} apps in {watch.ElapsedMilliseconds} ms");

        foreach (var app in apps)
        {
            app.IsChecked = ticked.Contains(Id(app));
            app.PropertyChanged += App_PropertyChanged;
        }
        _all = apps;
        _view = new ListCollectionView(_all) { Filter = Show, CustomSort = new Sorter(_sort, _descending) };
        AppList.ItemsSource = _view;
        if (chosen != null) AppList.SelectedItem = _all.FirstOrDefault(a => Id(a) == chosen);
        Counts();

        // the rows in view first: icons, then sizes, each on its own low-priority thread
        var order = _view.Cast<InstalledApp>().Concat(_all).Distinct().ToList();
        void OnUi(Action a) => Dispatcher.BeginInvoke(a, DispatcherPriority.Background);
        StartBackground(() => Icons.LoadAll(order, OnUi, token), "Icons");
        StartBackground(() =>
        {
            Sizes.MeasureAll(order, OnUi, token);
            if (!token.IsCancellationRequested) OnUi(() => { if (_sort == "size") _view?.Refresh(); Counts(); });
        }, "Sizes");
    }

    /// <summary>Icons and sizes are extras: whatever goes wrong there is logged, and the list stays up without them.</summary>
    private static void StartBackground(Action work, string name) =>
        new Thread(() =>
        {
            try { work(); }
            catch (Exception ex) { AppLog.Write($"{name} stopped: {ex}"); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = name }.Start();

    private static string Id(InstalledApp a) => a.KeyPath ?? a.PackageFullName ?? a.Name;

    private void App_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstalledApp.IsChecked)) Counts();
        else if (e.PropertyName is nameof(InstalledApp.Bytes) or nameof(InstalledApp.Icon) && sender == AppList.SelectedItem) ShowDetails(); // both arrive after the list
    }

    // --- filter, search, sort ---

    private bool Show(object o)
    {
        var a = (InstalledApp)o;
        if (a.IsSystem && !Settings.ShowSystem) return false;
        if (_filter == "desktop" && a.Kind != AppKind.Desktop) return false;
        if (_filter == "store" && a.Kind != AppKind.Store) return false;
        if (_filter == "drive" && a.Issue != Issue.DriveGone) return false;
        if (_filter == "files" && a.Issue != Issue.FilesGone) return false;
        if (_filter == "none" && a.Issue != Issue.NoUninstaller) return false;
        foreach (var w in _words) if (!a.Search.Contains(w)) return false;
        return true;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _words = SearchBox.Text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _view?.Refresh();
        Counts();
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        foreach (ToggleButton pill in Filters.Children) pill.IsChecked = pill == sender;
        _filter = (string)((FrameworkElement)sender).Tag;
        _view?.Refresh();
        Counts();
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        var key = (string)((FrameworkElement)sender).Tag;
        _descending = key == _sort ? !_descending : key is "size" or "installed"; // biggest and newest first
        _sort = key;
        if (_view != null) _view.CustomSort = new Sorter(_sort, _descending);
        ShowSortHeaders();
    }

    private void ShowSortHeaders()
    {
        string H(string key, string text) => key == _sort ? $"{text} {(_descending ? "↓" : "↑")}" : text;
        SortName.Content = H("name", "Name");
        SortVersion.Content = H("version", "Version");
        SortInstalled.Content = H("installed", "Installed");
        SortSize.Content = H("size", "Size");
    }

    private sealed class Sorter(string key, bool descending) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (InstalledApp)x!; var b = (InstalledApp)y!;
            int r = key switch
            {
                "size" => Nullable.Compare(a.Bytes, b.Bytes),
                "installed" => Nullable.Compare(a.Installed, b.Installed),
                "version" => string.Compare(a.Version, b.Version, StringComparison.OrdinalIgnoreCase),
                _ => 0,
            };
            if (descending) r = -r;
            return r != 0 ? r : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase) * (key == "name" && descending ? -1 : 1);
        }
    }

    /// <summary>The pills' counts, the bottom line and the Uninstall button, all from what's ticked and shown.</summary>
    private void Counts()
    {
        var listed = _all.Where(a => !a.IsSystem || Settings.ShowSystem).ToList();
        var labels = new Dictionary<string, string>
        {
            ["all"] = $"All {listed.Count}",
            ["desktop"] = $"Desktop {listed.Count(a => a.Kind == AppKind.Desktop)}",
            ["store"] = $"Store {listed.Count(a => a.Kind == AppKind.Store)}",
            ["drive"] = $"Drive not connected {listed.Count(a => a.Issue == Issue.DriveGone)}",
            ["files"] = $"Files deleted {listed.Count(a => a.Issue == Issue.FilesGone)}",
            ["none"] = $"No uninstaller {listed.Count(a => a.Issue == Issue.NoUninstaller)}",
        };
        foreach (ToggleButton pill in Filters.Children)
        {
            pill.Content = labels[(string)pill.Tag];
            // a problem nobody has needs no pill; the one in use stays until it is left
            pill.Visibility = (string)pill.Tag is "drive" or "files" or "none" && labels[(string)pill.Tag].EndsWith(" 0") && pill.IsChecked != true ? Visibility.Collapsed : Visibility.Visible;
        }
        SearchHint.Text = $"Search {listed.Count} apps";

        int shown = _view?.Count ?? 0;
        EmptyText.Text = _words.Length > 0 ? $"Nothing called “{SearchBox.Text.Trim()}”." : "Nothing here.";
        EmptyText.Visibility = shown == 0 && _all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var ticked = _all.Where(a => a.IsChecked).ToList();
        CheckAll.IsChecked = shown > 0 && _view!.Cast<InstalledApp>().All(a => a.IsChecked) ? true : ticked.Count > 0 ? null : false;
        if (_busy) return;
        long bytes = ticked.Sum(a => a.Bytes ?? 0);
        Status.Text = ticked.Count == 0
            ? $"{shown} of {listed.Count} apps shown"
            : $"{ticked.Count} ticked" + (bytes > 0 ? $" · {Format.Size(bytes)}" : "") + $" · {shown} of {listed.Count} apps shown";
        int removable = ticked.Count(a => !a.IsBroken);
        int entries = ticked.Count(a => a.HasIssue && a.Kind == AppKind.Desktop);
        RemoveChecked.Content = entries == 1 ? "Delete 1 entry from registry" : $"Delete {entries} entries from registry";
        RemoveChecked.Visibility = entries > 0 ? Visibility.Visible : Visibility.Collapsed;
        UninstallChecked.Content = removable <= 1 ? "Uninstall" : $"Uninstall {removable} apps";
        UninstallChecked.IsEnabled = removable > 0;
        ClearChecked.Visibility = ticked.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CheckAll_Click(object sender, RoutedEventArgs e)
    {
        bool tick = CheckAll.IsChecked == true;
        foreach (InstalledApp a in _view!) a.IsChecked = tick;
        if (!tick) foreach (var a in _all) a.IsChecked = false;
    }

    private void ClearChecked_Click(object sender, RoutedEventArgs e) { foreach (var a in _all) a.IsChecked = false; }

    // --- keyboard ---

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && !_busy) { e.Handled = true; await Reload(); }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; SearchBox.Focus(); SearchBox.SelectAll(); }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0) { e.Handled = true; SearchBox.Clear(); }
        else if (e.Key == Key.Down && SearchBox.IsKeyboardFocused && _view?.Count > 0)
        {
            e.Handled = true;
            AppList.SelectedIndex = Math.Max(0, AppList.SelectedIndex);
            (AppList.ItemContainerGenerator.ContainerFromIndex(AppList.SelectedIndex) as ListBoxItem)?.Focus();
        }
    }

    private void AppList_KeyDown(object sender, KeyEventArgs e)
    {
        if (AppList.SelectedItem is not InstalledApp app) return;
        if (e.Key == Key.Space) { app.IsChecked = !app.IsChecked; e.Handled = true; }
        else if (e.Key == Key.Delete) { e.Handled = true; UninstallChecked_Click(sender, e); }
    }

    private void AppList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(AppList, d) is ListBoxItem { DataContext: InstalledApp app }) app.IsChecked = !app.IsChecked;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) { if (!_busy) await Reload(); }

    // --- details ---

    private void AppList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetails();

    private void ShowDetails()
    {
        if (AppList.SelectedItem is not InstalledApp a) { Details.Visibility = Visibility.Collapsed; DetailsEmpty.Visibility = Visibility.Visible; return; }
        Details.Visibility = Visibility.Visible;
        DetailsEmpty.Visibility = Visibility.Collapsed;
        DIcon.Source = a.Icon;
        DIcon.Visibility = a.Icon != null ? Visibility.Visible : Visibility.Collapsed; // no empty square above the name
        DName.Text = a.Name;
        DPublisher.Text = string.Join(" · ", new[] { a.Publisher, a.KindText, a.ShelfGame != null ? "in your Shelf" : null }.Where(s => !string.IsNullOrEmpty(s)));
        DBroken.Visibility = a.HasIssue ? Visibility.Visible : Visibility.Collapsed;
        DBrokenText.Text = a.IssueText + (a.IsBroken ? " Its entry can be deleted from the registry." : " You can still try its uninstaller, or delete its entry from the registry.");

        DSize.Text = a.MeasuredBytes is { } m
            ? Format.Size(m + (a.DataBytes ?? 0)) + (a.DataBytes is > 0 ? $" ({Format.Size(m)} app, {Format.Size(a.DataBytes.Value)} data)" : "")
            : a.EstimatedBytes is { } est ? $"{Format.Size(est)}, as its installer declared" : "Not known";
        if (a.Squeeze is { Compressed: true, OnDisk: > 0 } packed) DSize.Text += $", {Format.Size(packed.OnDisk)} on the disk since GameSqueeze compressed it";
        Row(DVersionLabel, DVersion, a.Version);
        Row(DInstalledLabel, DInstalled, a.Installed?.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture));
        bool folder = Paths.IsLocal(a.InstallLocation);
        DLocationLabel.Visibility = DLocationLine.Visibility = folder ? Visibility.Visible : Visibility.Collapsed;
        DLocationText.Text = a.InstallLocation ?? "";
        DSpaceScanLine.Visibility = folder && Ecosystem.Exe("spacescan") != null ? Visibility.Visible : Visibility.Collapsed;
        DSqueezeLine.Visibility = a.Squeeze is { Compressed: false } ? Visibility.Visible : Visibility.Collapsed;
        DSqueezeText.Text = a.Squeeze is { Saves: > 0 and var saves } ? $"Or keep it and free about {Format.Size(saves)} with GameSqueeze" : "Or keep it in less room with GameSqueeze";
        var command = Uninstaller.CommandFor(a, Settings.Quiet);
        DCommandLabel.Visibility = DCommand.Visibility = command != null ? Visibility.Visible : Visibility.Collapsed;
        DCommand.Text = command ?? "";
        DUninstall.Visibility = a.IsBroken ? Visibility.Collapsed : Visibility.Visible; // a dimmed green button read as one to press
        DUninstall.IsEnabled = !_busy;
        DRemoveEntry.Visibility = a.HasIssue && a.Kind == AppKind.Desktop ? Visibility.Visible : Visibility.Collapsed;
        DRemoveEntry.IsEnabled = !_busy;
    }

    private static void Row(TextBlock label, TextBlock value, string? text)
    {
        label.Visibility = value.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        value.Text = text ?? "";
    }

    /// <summary>The app's folder: in File Labs when it's installed, else wherever Windows opens folders.</summary>
    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is not InstalledApp { InstallLocation: { } dir } || !Directory.Exists(dir)) return;
        if (Ecosystem.Exe("filelabs") is { } fileLabs) SettingsWindow.Start(fileLabs, $"\"{dir.TrimEnd('\\')}\"");
        else Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
    }

    private void SpaceScan_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is InstalledApp { InstallLocation: { } dir } && Ecosystem.Exe("spacescan") is { } exe)
            SettingsWindow.Start(exe, $"\"{dir.TrimEnd('\\')}\"");
    }

    /// <summary>GameSqueeze on this game (its card's "open-game" command); compressing it is a click there.</summary>
    private void Squeeze_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is InstalledApp { Squeeze: { } game } && Ecosystem.Exe("gamesqueeze") is { } exe)
            SettingsWindow.Start(exe, $"--game \"{game.Folder}\"");
    }

    // --- uninstalling ---

    private async void UninstallOne_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is InstalledApp app) await Uninstall([app]);
    }

    private async void UninstallChecked_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var apps = _all.Where(a => a.IsChecked && !a.IsBroken).ToList();
        if (apps.Count == 0 && AppList.SelectedItem is InstalledApp { IsBroken: false } one) apps.Add(one);
        if (apps.Count > 0) await Uninstall(apps);
    }

    private void StopWaiting_Click(object sender, RoutedEventArgs e) => _stopWaiting?.Cancel();

    private async Task Uninstall(List<InstalledApp> apps)
    {
        string what = apps.Count == 1 ? apps[0].Name : $"{apps.Count} apps";
        string how = apps.Count == 1
            ? (apps[0].Kind == AppKind.Store ? "Windows removes it and its data." : "Its own uninstaller will run; follow it if it opens a window.")
            : "Each one's own uninstaller runs in turn; follow them if they open windows.";
        if (!Ask.Confirm($"Uninstall {what}?", how + (Settings.FindLeftovers ? " Afterwards you'll see what they left behind, and choose what goes." : ""), "Uninstall")) return;

        SetBusy(true);
        var removed = new List<InstalledApp>();
        var failed = new List<string>();
        for (int i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            Status.Text = (apps.Count > 1 ? $"{i + 1} of {apps.Count} · " : "") + $"Uninstalling {app.Name}… waiting for its uninstaller to finish";
            _stopWaiting = new CancellationTokenSource();
            var result = await Uninstaller.Run(app, Settings.Quiet, _stopWaiting.Token);
            AppLog.Write($"Uninstall {app.Name}: {(result.Removed ? "removed" : "still installed")} {result.Error}");
            if (result.Removed) { removed.Add(app); app.IsChecked = false; }
            else failed.Add($"{app.Name}: {result.Error ?? "still installed — its uninstaller was cancelled, failed or is still running."}");
        }
        _stopWaiting = null;

        await AfterRemoval(removed, removed.Count == 1 ? $"{removed[0].Name} is uninstalled" : $"{removed.Count} apps are uninstalled",
            "These were left behind. Each one is named after an app you removed, and nothing still installed uses it.");
        if (failed.Count > 0) Ask.Tell(failed.Count == 1 ? "One app is still installed" : $"{failed.Count} apps are still installed", string.Join("\n", failed));
        SetBusy(false);
    }

    private async void RemoveEntry_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is InstalledApp app) await RemoveEntries([app]);
    }

    private async void RemoveChecked_Click(object sender, RoutedEventArgs e) =>
        await RemoveEntries(_all.Where(a => a.IsChecked && a.HasIssue && a.Kind == AppKind.Desktop).ToList());

    /// <summary>
    /// Entries whose drive or files are gone: their registry entries, ticked, and anything named after them that
    /// nothing else uses, unticked — for a game that sat on a drive now unplugged, a folder in AppData may hold its saves.
    /// </summary>
    private async Task RemoveEntries(List<InstalledApp> apps)
    {
        if (_busy || apps.Count == 0) return;
        SetBusy(true);
        Status.Text = "Looking for what they left behind…";
        var others = _all.Except(apps).ToList();
        var found = await Task.Run(() => apps.SelectMany(a => Leftovers.Find(a, others)).ToList());
        foreach (var f in found) f.IsChecked = apps.Any(a => a.KeyPath == f.Path); // the Uninstall entries themselves
        string what = apps.Count == 1 ? apps[0].Name : $"{apps.Count} entries";
        var window = new LeftoversWindow($"Delete {what} from the registry",
            "Their Uninstall entries are ticked: deleting them takes the apps off this list and off Windows' Installed apps. Other keys and folders named after them start unticked, since one may hold saves or settings you want to keep; tick only what you're sure about.", found);
        window.ShowDialog();
        Report(window.Failed);
        foreach (var a in apps) a.IsChecked = false;
        await Reload();
        SetBusy(false);
    }

    private async Task AfterRemoval(List<InstalledApp> removed, string title, string intro)
    {
        Status.Text = "Reading the installed apps again…";
        await Reload();
        if (removed.Count == 0) return;
        var found = new List<Leftover>();
        if (Settings.FindLeftovers)
        {
            Status.Text = "Looking for what they left behind…";
            var remaining = _all;
            found = await Task.Run(() => removed.SelectMany(a => Leftovers.Find(a, remaining)).ToList());
        }
        if (found.Count == 0) { Ask.Tell(title, Settings.FindLeftovers ? "Nothing was left behind." : "Done."); return; }
        var window = new LeftoversWindow(title, intro, found);
        window.ShowDialog();
        Report(window.Failed);
        if (window.Failed != null) await Reload();
    }

    private static void Report(List<string>? failed)
    {
        if (failed is { Count: > 0 }) Ask.Tell("Some things couldn't be removed", string.Join("\n", failed));
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        StopWaiting.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UninstallChecked.IsEnabled = RemoveChecked.IsEnabled = !busy;
        ShowDetails();
        if (!busy) Counts();
    }

    // --- settings and updates ---

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        new SettingsWindow(CheckNow, InstallWaiting).ShowDialog();
        _view?.Refresh();
        Counts();
        ShowDetails();
    }

    private void Pizza_Click(object sender, RoutedEventArgs e) => SettingsWindow.Open("https://buymeacoffee.com/protagonistlabs");

    /// <summary>
    /// The pizza button pulses twice, 3 s after the window shows and every 10 s after, so it gets seen.
    /// Not while minimized, not under the pointer, not when Windows' animation effects are off.
    /// </summary>
    private void StartNudge()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => { timer.Interval = TimeSpan.FromSeconds(10); Nudge(); };
        ContentRendered += (_, _) => timer.Start();
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) timer.Stop(); else timer.Start(); };
        Closed += (_, _) => timer.Stop();
    }

    private void Nudge()
    {
        if (!SystemParameters.ClientAreaAnimation || Pizza.IsMouseOver) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scale = new DoubleAnimationUsingKeyFrames();
        var color = new ColorAnimationUsingKeyFrames();
        var rest = Color.FromRgb(0xD6, 0x3A, 0x3A);
        var peak = Color.FromRgb(0xF2, 0x55, 0x55);
        foreach (var (ms, s, c) in new[] { (0, 1.0, rest), (175, 1.06, peak), (350, 1.0, rest), (525, 1.03, peak), (700, 1.0, rest) })
        {
            scale.KeyFrames.Add(new EasingDoubleKeyFrame(s, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), ease));
            color.KeyFrames.Add(new EasingColorKeyFrame(c, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), ease));
        }
        var transform = new ScaleTransform();
        Pizza.RenderTransform = transform;
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        // the style's brush is frozen: the pulse paints its own for 700 ms, then the style's (and its hover) is back
        color.Completed += (_, _) => Pizza.ClearValue(BackgroundProperty);
        Pizza.Background = new SolidColorBrush(rest);
        Pizza.Background.BeginAnimation(SolidColorBrush.ColorProperty, color);
    }

    private void StartUpdateChecks()
    {
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        first.Tick += async (_, _) => { first.Stop(); await CheckQuietly(); };
        first.Start();
        _updateTimer.Tick += async (_, _) => await CheckQuietly();
        _updateTimer.Start();
    }

    private async Task CheckQuietly()
    {
        if (!Settings.AutoUpdate) return;
        Updater.Release? release;
        try { release = await Updater.Check(manual: false); }
        catch (Exception ex) when (Updater.Failed(ex)) { return; } // tried again next hour
        if (release == null) return; // nothing newer, or "Later": what is already offered stays
        // Downloaded in silence, then said in the bar. A release without a published checksum,
        // or a build run from source, is only offered in the bar, as before.
        if (release.Sha256 == null || Updater.FromSource) { ShowUpdate(release); return; }
        try
        {
            await Updater.Fetch(release);
            ShowUpdate(release);
        }
        catch (Exception ex) when (Updater.Failed(ex) || ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"Uproot {release.Version} not downloaded, trying again at the next check: {ex.Message}");
        }
    }

    private async void InstallWaiting()
    {
        if (Updater.Waiting is not { } release || _busy) return;
        try
        {
            Updater.InstallAndRestart(release, Updater.FileFor(release));
            Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AppLog.Write($"Uproot {release.Version} not installed: {ex.Message}");
            await CheckQuietly(); // downloads it again
            ShowUpdate(release, $"Update not installed. {ex.Message}");
        }
    }

    private async Task<string> CheckNow()
    {
        if (Updater.Store) return "The Microsoft Store keeps Uproot up to date.";
        try
        {
            var release = await Updater.Check(manual: true);
            ShowUpdate(release);
            return release == null ? $"Uproot {Updater.Current.ToString(3)} is the latest." : $"Version {release.Version} is ready to install.";
        }
        catch (Exception ex) when (Updater.Failed(ex)) { return Updater.CheckFailed; }
    }

    /// <summary>The bar above the list. A downloaded version stays here until installed: whole at first, folded to
    /// one small button after "Later". A newer version comes back whole.</summary>
    private void ShowUpdate(Updater.Release? release, string? problem = null)
    {
        _update = release;
        UpdateBar.Visibility = release == null ? Visibility.Collapsed : Visibility.Visible;
        if (release == null) return;
        bool ready = Updater.Waiting?.Version == release.Version;
        bool folded = ready && problem == null && Updater.Dismissed(release);
        UpdateText.Text = problem ?? (ready ? $"Version {release.Version} is ready" : $"Uproot {release.Version} is available.");
        UpdateNotes.Text = Updater.Summary(release.Notes);
        UpdateNotes.Visibility = ready && problem == null ? Visibility.Visible : Visibility.Collapsed;
        UpdateGlyph.Visibility = UpdateWords.Visibility = UpdateLater.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        UpdateInstall.Content = folded ? $"Install version {release.Version}" : "Install and restart";
        UpdateInstall.SetResourceReference(StyleProperty, folded ? typeof(Button) : "PrimaryButton");
        UpdateInstall.IsEnabled = true;
        UpdateBar.Padding = folded ? new Thickness(0) : new Thickness(14, 8, 14, 8);
        if (folded) UpdateBar.Background = Brushes.Transparent;
        else UpdateBar.SetResourceReference(Border.BackgroundProperty, "AccentDim");
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => Later();

    private void Later()
    {
        if (_update == null) return;
        Updater.Dismiss(_update);
        if (Updater.Waiting?.Version == _update.Version) ShowUpdate(_update);
        else UpdateBar.Visibility = Visibility.Collapsed;
    }

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_update == null || _busy) return;
        if (Updater.Waiting?.Version == _update.Version) { InstallWaiting(); return; } // downloaded: no progress, no wait
        UpdateInstall.IsEnabled = false;
        try
        {
            var file = await Updater.Download(_update, new Progress<double>(p => UpdateText.Text = $"Downloading Uproot {_update.Version}… {p:P0}"), CancellationToken.None);
            Updater.InstallAndRestart(_update, file);
            Application.Current.Shutdown();
        }
        catch (Exception ex) when (Updater.Failed(ex) || ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            UpdateText.Text = $"Couldn't download the update: {ex.Message}";
            UpdateInstall.IsEnabled = true;
        }
    }
}
