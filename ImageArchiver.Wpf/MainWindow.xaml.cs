using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ImageArchiver.Core;
using Microsoft.Win32;

namespace ImageArchiver.Wpf;

public partial class MainWindow : Window
{
    /// <summary>Oldest lines are dropped beyond this; the catalog has the full record.</summary>
    private const int MaxLogLines = 5000;

    /// <summary>What the window shows about a run, whichever kind it is.</summary>
    private sealed record RunState(bool Scanning, int Processed, int Total, string Status);

    /// <summary>What a finished run leaves in the status line and log.</summary>
    private sealed record RunOutcome(string Status, IEnumerable<LogEntry> Lines, bool ShowOpenTarget = false);

    private readonly ObservableCollection<LogEntry> _log = [];
    private readonly ConcurrentQueue<LogEntry> _pendingLines = new();

    /// <summary>The directories of the current or last run, which the list's relative paths are under.</summary>
    private string _runSource = "", _runTarget = "";
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private volatile RunState? _latest;
    private CancellationTokenSource? _cancellation;
    private bool _closeWhenDone;
    private readonly Settings _settings = Settings.Load();
    private HelpWindow? _help;

    public MainWindow()
    {
        InitializeComponent();
        LogList.ItemsSource = _log;
        _refresh.Tick += (_, _) => ShowProgress();

        SourceBox.ItemsSource = _settings.SourceHistory.ToList();
        TargetBox.ItemsSource = _settings.TargetHistory.ToList();
        SourceBox.Text = _settings.SourceHistory.FirstOrDefault() ?? "";
        TargetBox.Text = _settings.TargetHistory.FirstOrDefault() ?? "";
        CatalogBox.SelectedIndex = Math.Clamp(_settings.CatalogFormat, 0, 1);
        SuppressBox.IsChecked = _settings.SuppressDuplicates;
        UpdateButtons();
    }

    /// <summary>Puts the directories just used at the top of their lists, and saves them with the options.</summary>
    private void RememberChoices(bool includeTarget)
    {
        // Setting ItemsSource can clear the text of an editable ComboBox, so keep it.
        var source = SourceBox.Text;
        var target = TargetBox.Text;
        Settings.Remember(_settings.SourceHistory, source);
        if (includeTarget)
            Settings.Remember(_settings.TargetHistory, target);
        _settings.CatalogFormat = CatalogBox.SelectedIndex;
        _settings.SuppressDuplicates = SuppressBox.IsChecked == true;
        _settings.Save();

        SourceBox.ItemsSource = _settings.SourceHistory.ToList();
        TargetBox.ItemsSource = _settings.TargetHistory.ToList();
        SourceBox.Text = source;
        TargetBox.Text = target;
    }

    private void OnHelp(object sender, System.Windows.Input.ExecutedRoutedEventArgs e)
    {
        if (_help is null)
        {
            _help = new HelpWindow { Owner = this };
            _help.Closed += (_, _) => _help = null;
            _help.Show();
        }
        else
        {
            if (_help.WindowState == WindowState.Minimized)
                _help.WindowState = WindowState.Normal;
            _help.Activate();
        }
    }

    private void OnBrowseSource(object sender, RoutedEventArgs e) => Browse(SourceBox, "Choose the source directory");

    private void OnBrowseTarget(object sender, RoutedEventArgs e) => Browse(TargetBox, "Choose the target directory");

    private void Browse(System.Windows.Controls.ComboBox box, string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (Directory.Exists(box.Text.Trim()))
            dialog.InitialDirectory = box.Text.Trim();
        if (dialog.ShowDialog(this) == true)
            box.Text = dialog.FolderName;
    }

    private void OnPathChanged(object sender, RoutedEventArgs e) => UpdateButtons();

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void UpdateButtons()
    {
        var idle = _cancellation is null;
        var hasSource = !string.IsNullOrWhiteSpace(SourceBox.Text);
        StartButton.IsEnabled = idle && hasSource && !string.IsNullOrWhiteSpace(TargetBox.Text);
        DuplicatesButton.IsEnabled = DatesButton.IsEnabled = ExtensionsButton.IsEnabled = InvalidButton.IsEnabled = idle && hasSource;
        CancelButton.IsEnabled = !idle;
        // Installing an update restarts the app, so it must not be reachable during a run.
        AboutButton.IsEnabled = idle;
        SourceBox.IsEnabled = TargetBox.IsEnabled = CatalogBox.IsEnabled = SuppressBox.IsEnabled = idle;
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        var options = new ArchiveOptions(SourceBox.Text.Trim(), TargetBox.Text.Trim())
        {
            CatalogFormat = CatalogBox.SelectedIndex == 1 ? CatalogFormat.Sqlite : CatalogFormat.Csv,
            Duplicates = SuppressBox.IsChecked == true ? DuplicateHandling.Suppress : DuplicateHandling.Keep,
        };
        RememberChoices(includeTarget: true);
        await RunAsync(token =>
        {
            var result = Archiver.Run(options, new DirectProgress<ArchiveProgress>(OnArchiveProgress), token);
            return new RunOutcome(
                $"{(result.Cancelled ? "Cancelled" : "Done")}: {Summary(result.Stats)}. Catalog: {result.CatalogPath}",
                result.Warnings.Select(w => new LogEntry($"warning   {w}")),
                ShowOpenTarget: true);
        });
    }

    private async void OnFindDuplicates(object sender, RoutedEventArgs e)
    {
        var source = SourceBox.Text.Trim();
        RememberChoices(includeTarget: false);
        await RunAsync(token =>
        {
            // The lines come from the report, in groups, rather than one by one as they are found.
            var report = SourceTools.FindDuplicates(source, new DirectProgress<SourceProgress>(p => OnSourceProgress(p, showDetail: false)), token);
            var lines = report.Groups.SelectMany(g => g.Files
                .Select((file, i) => new LogEntry($"{(i == 0 ? "keep" : "duplicate"),-9} {file}", Full(_runSource, file)))
                .Append(LogEntry.Blank));
            lines = lines.Concat(report.Failures.Select(f => new LogEntry($"error     {f.Path}: {f.Reason}", Full(_runSource, f.Path))));
            return new RunOutcome(
                $"{(report.Cancelled ? "Cancelled dry run" : "Dry run")}: {report.FilesScanned} files scanned, " +
                $"{report.DuplicateCount} duplicates in {report.Groups.Count} groups, {report.Failures.Count} failed. Nothing was changed.",
                lines);
        });
    }

    private async void OnUpdateDates(object sender, RoutedEventArgs e)
    {
        var source = SourceBox.Text.Trim();
        var answer = MessageBox.Show(
            this,
            $"This sets the created and modified dates of every JPEG and HEIC photo in\n\n{source}\n\nto its smallest detected date. The file contents aren't touched, but the previous dates are not kept.\n\nUpdate the source files?",
            "Update source dates",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        RememberChoices(includeTarget: false);
        await RunAsync(token =>
        {
            var result = SourceTools.UpdateSourceDates(source, new DirectProgress<SourceProgress>(p => OnSourceProgress(p, showDetail: true)), token);
            return new RunOutcome(
                $"{(result.Cancelled ? "Cancelled" : "Done")}: {result.Updated} updated, {result.Unchanged} unchanged, {result.Failures.Count} failed.",
                []);
        });
    }

    private async void OnFixExtensions(object sender, RoutedEventArgs e)
    {
        var source = SourceBox.Text.Trim();
        RememberChoices(includeTarget: false);
        ExtensionReport? report = null;
        await RunAsync(token =>
        {
            report = SourceTools.FindWrongExtensions(source, new DirectProgress<SourceProgress>(p => OnSourceProgress(p, showDetail: true)), token);
            return new RunOutcome(
                $"{(report.Cancelled ? "Cancelled check" : "Checked")}: {report.FilesScanned} files scanned, " +
                $"{report.Files.Count} with the wrong extension, {report.Failures.Count} failed. Nothing was changed yet.",
                []);
        });
        if (report is not { Cancelled: false, Files.Count: > 0 } || _closeWhenDone)
            return;

        var kinds = string.Join(", ", report.Files.GroupBy(f => f.NewExtension).Select(g => $"{g.Count()} to {g.Key}"));
        var answer = MessageBox.Show(
            this,
            $"{report.Files.Count} files in\n\n{source}\n\nhave an extension that doesn't match their contents ({kinds}).\n\n" +
            "Rename them to the right extension? An XMP sidecar next to a file is renamed with it, and a name that's taken gets _1, _2 and so on.",
            "Fix extensions",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        var found = report.Files;
        await RunAsync(token =>
        {
            var result = SourceTools.RepairExtensions(source, found, new DirectProgress<SourceProgress>(p => OnSourceProgress(p, showDetail: true)), token);
            return new RunOutcome(
                $"{(result.Cancelled ? "Cancelled" : "Done")}: {result.Changed} renamed, {result.Failures.Count} failed.",
                []);
        });
    }

    private async void OnRemoveInvalid(object sender, RoutedEventArgs e)
    {
        var source = SourceBox.Text.Trim();
        RememberChoices(includeTarget: false);
        InvalidReport? report = null;
        await RunAsync(token =>
        {
            report = SourceTools.FindInvalidFiles(source, new DirectProgress<SourceProgress>(p => OnSourceProgress(p, showDetail: true)), token);
            var wrong = report.WrongExtensions > 0 ? $" {report.WrongExtensions} more are valid but misnamed (see Fix extensions)." : "";
            return new RunOutcome(
                $"{(report.Cancelled ? "Cancelled check" : "Checked")}: {report.FilesScanned} files scanned, " +
                $"{report.Files.Count} invalid, {report.Failures.Count} failed. Nothing was changed yet.{wrong}",
                []);
        });
        if (report is not { Cancelled: false, Files.Count: > 0 } || _closeWhenDone)
            return;

        var noRecycleBin = HasNoRecycleBin(source)
            ? "\n\nThis drive may have no Recycle Bin (it isn't a local fixed disk). Windows then deletes the files permanently."
            : "";
        var answer = MessageBox.Show(
            this,
            $"{report.Files.Count} files in\n\n{source}\n\nare not valid photos (empty, unrecognizable or cut off). They are listed in the window.\n\n" +
            $"Move them to the Recycle Bin?{noRecycleBin}",
            "Remove invalid files",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        var found = report.Files;
        await RunAsync(token =>
        {
            var result = SourceTools.RemoveInvalidFiles(source, found, RecycleBin.Send, new DirectProgress<SourceProgress>(p => OnSourceProgress(p, showDetail: true)), token);
            return new RunOutcome(
                $"{(result.Cancelled ? "Cancelled" : "Done")}: {result.Changed} moved to the Recycle Bin, {result.Failures.Count} failed.",
                []);
        });
    }

    /// <summary>Network shares and removable drives have no Recycle Bin, so Windows deletes for good there.</summary>
    private static bool HasNoRecycleBin(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
                || new DriveInfo(root).DriveType != DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return true;
        }
    }

    private async Task RunAsync(Func<CancellationToken, RunOutcome> run)
    {
        _log.Clear();
        _latest = null;
        _runSource = SourceBox.Text.Trim();
        _runTarget = TargetBox.Text.Trim();
        Bar.Value = 0;
        _cancellation = new CancellationTokenSource();
        OpenButton.Visibility = Visibility.Collapsed;
        UpdateButtons();
        StatusText.Text = "Starting...";
        _refresh.Start();

        var token = _cancellation.Token;
        try
        {
            var outcome = await Task.Run(() => run(token));
            ShowProgress();
            Bar.IsIndeterminate = false;
            foreach (var line in outcome.Lines)
                _log.Add(line);
            if (_log.Count > 0)
                LogList.ScrollIntoView(_log[^1]);
            StatusText.Text = outcome.Status;
            if (outcome.ShowOpenTarget)
                OpenButton.Visibility = Visibility.Visible;
        }
        catch (ArchiveException ex)
        {
            ShowProgress();
            Bar.IsIndeterminate = false;
            StatusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _refresh.Stop();
            _cancellation.Dispose();
            _cancellation = null;
            UpdateButtons();
        }

        if (_closeWhenDone)
            Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => RequestCancel();

    private void RequestCancel()
    {
        _cancellation?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "Cancelling after the current file...";
    }

    private void OnOpenTarget(object sender, RoutedEventArgs e)
    {
        var path = TargetBox.Text.Trim();
        if (Directory.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>Lets a running job finish its current file, then closes.</summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_cancellation is null)
            return;
        e.Cancel = true;
        _closeWhenDone = true;
        RequestCancel();
    }

    /// <summary>
    /// The progress callbacks run on the worker thread. The UI picks this up on a timer, because
    /// a run that is mostly skipping files can report far faster than it could usefully redraw.
    /// </summary>
    private void OnArchiveProgress(ArchiveProgress progress)
    {
        _latest = new RunState(progress.Scanning, progress.Processed, progress.Total, Summary(progress.Stats));
        if (progress.Last is { } file)
            _pendingLines.Enqueue(LogLine(file));
    }

    private void OnSourceProgress(SourceProgress progress, bool showDetail)
    {
        _latest = new RunState(progress.Scanning, progress.Processed, progress.Total, progress.Summary);
        if (showDetail && progress.Detail is { } detail)
            _pendingLines.Enqueue(new LogEntry(detail, Full(_runSource, progress.DetailPath)));
    }

    private void ShowProgress()
    {
        var added = false;
        while (_pendingLines.TryDequeue(out var line))
        {
            _log.Add(line);
            added = true;
        }
        while (_log.Count > MaxLogLines)
            _log.RemoveAt(0);
        if (added)
            LogList.ScrollIntoView(_log[^1]);

        if (_latest is not { } state)
            return;
        Bar.IsIndeterminate = state.Scanning;
        Bar.Maximum = Math.Max(state.Total, 1);
        Bar.Value = state.Processed;

        if (_cancellation?.IsCancellationRequested == true)
            return;
        StatusText.Text = state.Scanning
            ? "Scanning source directory..."
            : $"{state.Processed} of {state.Total}  |  {state.Status}";
    }

    private static string Summary(ArchiveStats s) =>
        $"{s.Copied} copied, {s.Renamed} with new name, {s.Skipped} skipped, {s.Duplicate} duplicates, {s.Failed} failed";

    private LogEntry LogLine(FileRecord file) => new(
        LogText(file), Full(_runSource, file.SourcePath), Full(_runTarget, file.TargetPath));

    private static string? Full(string root, string? relative) =>
        string.IsNullOrEmpty(relative) || string.IsNullOrEmpty(root) ? null : Path.Combine(root, relative);

    private List<LogEntry> SelectedEntries() => LogList.SelectedItems.Cast<LogEntry>().ToList();

    private void OnLogMenuOpening(object sender, System.Windows.Controls.ContextMenuEventArgs e)
    {
        var selected = SelectedEntries();
        OpenMenu.IsEnabled = ShowMenu.IsEnabled = selected.FirstOrDefault()?.Path is not null;
        OpenArchivedMenu.IsEnabled = selected.FirstOrDefault()?.ArchivedPath is not null;
        CopyPathMenu.IsEnabled = selected.Any(s => s.Path is not null);
        CopyArchivedMenu.IsEnabled = selected.Any(s => s.ArchivedPath is not null);
        CopyLineMenu.IsEnabled = selected.Count > 0;
    }

    private void OnLogDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Only a double-click on a line, not on the scroll bar.
        if (e.OriginalSource is DependencyObject source
            && System.Windows.Controls.ItemsControl.ContainerFromElement(LogList, source) is System.Windows.Controls.ListBoxItem { Content: LogEntry entry })
            OpenPath(entry.Path ?? entry.ArchivedPath);
    }

    private void OnLogKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter)
            return;
        OpenPath(SelectedEntries().FirstOrDefault()?.Path);
        e.Handled = true;
    }

    private void OnOpenFile(object sender, RoutedEventArgs e) => OpenPath(SelectedEntries().FirstOrDefault()?.Path);

    private void OnOpenArchived(object sender, RoutedEventArgs e) => OpenPath(SelectedEntries().FirstOrDefault()?.ArchivedPath);

    private void OnShowInExplorer(object sender, RoutedEventArgs e)
    {
        if (SelectedEntries().FirstOrDefault()?.Path is not { } path)
            return;
        if (File.Exists(path))
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Path.GetDirectoryName(path) is { } folder && Directory.Exists(folder))
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        else
            ShowMissing(path);
    }

    private void OnCopyPaths(object sender, RoutedEventArgs e) =>
        CopyText(SelectedEntries().Select(s => s.Path).OfType<string>());

    private void OnCopyArchivedPaths(object sender, RoutedEventArgs e) =>
        CopyText(SelectedEntries().Select(s => s.ArchivedPath).OfType<string>());

    private void OnCopyLines(object sender, RoutedEventArgs e) =>
        CopyText(LogList.Items.Cast<LogEntry>().Where(LogList.SelectedItems.Contains).Select(s => s.Text));

    private static void CopyText(IEnumerable<string> lines)
    {
        var text = string.Join(Environment.NewLine, lines);
        if (text.Length > 0)
            Clipboard.SetText(text);
    }

    /// <summary>Opens the file in the program Windows uses for it, such as Photos for a JPEG.</summary>
    private void OpenPath(string? path)
    {
        if (path is null)
            return;
        if (!File.Exists(path))
        {
            ShowMissing(path);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"Could not open {path}:\n\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowMissing(string path) =>
        MessageBox.Show(this, $"{path}\n\nis no longer there. It may have been renamed, moved or removed.", Title, MessageBoxButton.OK, MessageBoxImage.Information);

    private static string LogText(FileRecord file)
    {
        var line = $"{Catalog.StatusText(file.Status),-9} {file.SourcePath}";
        if (!string.IsNullOrEmpty(file.TargetPath))
            line += $" -> {file.TargetPath}";
        if (file.Status == FileStatus.Duplicate)
            line += $" (archived from {file.ExistingSourcePath})";
        if (!string.IsNullOrEmpty(file.Note))
            line += $" [{file.Note}]";
        return line;
    }
}
