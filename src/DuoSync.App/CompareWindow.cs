using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DuoSync.Core.Compare;
using DuoSync.Core.Models;
using DuoSync.Core.Runner;
using static DuoSync.App.Ui;

namespace DuoSync.App;

/// <summary>One row of the comparison grid.</summary>
public sealed class ItemRow : INotifyPropertyChanged
{
    public SyncItem Item { get; }
    public ItemRow(SyncItem item) => Item = item;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public bool Reviewed { get => Item.Reviewed; set { Item.Reviewed = value; Refresh(); } }
    public string Path => Item.IsDir ? Item.RelPath + "/" : Item.RelPath;
    public string Status => Spaced(Item.Status.ToString());
    public string Action => Item.Action switch
    {
        SyncAction.CopyToTarget => "Copy  →",
        SyncAction.CopyToSource => "←  Copy",
        SyncAction.MoveToTarget => "Move  →",
        SyncAction.DeleteTarget => "Delete in target",
        SyncAction.DeleteSource => "Delete in source",
        SyncAction.RenameOlder => "Keep both",
        SyncAction.FixTimestampOnTarget => "Time  →",
        SyncAction.FixTimestampOnSource => "←  Time",
        SyncAction.RealignPermissions => "Permissions  →",
        _ => Item.Status == ItemStatus.Conflict ? "?  decide" : "",
    } + (Item.Action != Item.PlannedAction ? "  (manual)" : "");
    public string SourceSize => Item.Source == null || Item.IsDir ? "" : SyncSession.FormatBytes(Item.Source.Size);
    public string SourceTime => Item.Source == null ? "" : Item.Source.MTimeUtc.ToLocalTime().ToString("g");
    public string TargetSize => Item.Target == null || Item.IsDir ? "" : SyncSession.FormatBytes(Item.Target.Size);
    public string TargetTime => Item.Target == null ? "" : Item.Target.MTimeUtc.ToLocalTime().ToString("g");
    public string Note => Item.Error ?? Item.Note ?? "";
    public string Outcome => Item.Outcome == ItemOutcome.Pending ? "" : Item.Outcome.ToString();
}

/// <summary>Visual comparison / preview: review every planned operation, override it, then execute.</summary>
public sealed class CompareWindow : Window
{
    readonly SyncSession _session;
    readonly List<ItemRow> _all = new();
    readonly ObservableCollection<ItemRow> _view = new();
    readonly DataGrid _grid;
    readonly ComboBox _filter;
    readonly TextBox _search;
    readonly TextBlock _summary, _safety;
    readonly ProgressBar _bar;
    readonly TextBlock _progressText;
    readonly Button _execute, _pause, _stop;
    readonly StackPanel _overrideBar;
    CancellationTokenSource? _cts;
    DispatcherTimer? _timer;
    bool _executed;

    static readonly string[] Filters =
    {
        "Changes only", "Everything", "Conflicts", "Copy →", "← Copy", "Deletions", "Not reviewed", "Reviewed", "Identical", "Failed",
    };

    public CompareWindow(SyncSession session)
    {
        _session = session;
        Title = $"Compare — {session.Profile.Name}";
        Width = 1250; Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        foreach (var p in session.Plans)
            foreach (var i in p.Items) _all.Add(new ItemRow(i));

        _filter = new ComboBox { ItemsSource = Filters, SelectedIndex = 0, Width = 170 };
        _filter.SelectionChanged += (_, _) => ApplyFilter();
        _search = new TextBox { Watermark = "Filter by path…", Width = 260 };
        _search.TextChanged += (_, _) => ApplyFilter();

        _grid = new DataGrid
        {
            ItemsSource = _view, SelectionMode = DataGridSelectionMode.Extended, IsReadOnly = false,
            CanUserSortColumns = true, CanUserResizeColumns = true, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HeadersVisibility = DataGridHeadersVisibility.Column,
        };
        _grid.Columns.Add(new DataGridCheckBoxColumn { Header = "✓", Binding = new Binding(nameof(ItemRow.Reviewed)) { Mode = BindingMode.TwoWay }, Width = new DataGridLength(40) });
        AddCol("Path", nameof(ItemRow.Path), new DataGridLength(1, DataGridLengthUnitType.Star));
        AddCol("Status", nameof(ItemRow.Status), new DataGridLength(130));
        AddCol("Action", nameof(ItemRow.Action), new DataGridLength(150));
        AddCol("Source size", nameof(ItemRow.SourceSize), new DataGridLength(90));
        AddCol("Source modified", nameof(ItemRow.SourceTime), new DataGridLength(140));
        AddCol("Target size", nameof(ItemRow.TargetSize), new DataGridLength(90));
        AddCol("Target modified", nameof(ItemRow.TargetTime), new DataGridLength(140));
        AddCol("Note", nameof(ItemRow.Note), new DataGridLength(220));
        AddCol("Result", nameof(ItemRow.Outcome), new DataGridLength(80));

        var ctx = new ContextMenu();
        var menuItems = new List<MenuItem>();
        foreach (var (label, act) in Overrides())
        {
            var mi = new MenuItem { Header = label };
            var a = act;
            mi.Click += (_, _) => Override(a);
            menuItems.Add(mi);
        }
        ctx.ItemsSource = menuItems;
        _grid.ContextMenu = ctx;

        _overrideBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (label, act) in Overrides())
        {
            var a = act;
            _overrideBar.Children.Add(Btn(label, () => Override(a)));
        }

        _summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _safety = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed, FontWeight = FontWeight.SemiBold };
        _bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 8, IsVisible = false };
        _progressText = new TextBlock { Opacity = 0.75, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _execute = new Button { Content = "Execute", MinWidth = 110 };
        _execute.Classes.Add("accent");
        _execute.Click += async (_, _) => await Execute();
        _pause = new Button { Content = "Pause", IsVisible = false };
        _pause.Click += (_, _) =>
        {
            if (_session.Pause.IsPaused) { _session.Pause.Resume(); _pause.Content = "Pause"; }
            else { _session.Pause.Pause(); _pause.Content = "Resume"; }
        };
        _stop = new Button { Content = "Stop", IsVisible = false };
        _stop.Click += (_, _) => _cts?.Cancel();
        var export = Btn("Export CSV…", async () =>
        {
            var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save comparison", SuggestedFileName = $"{_session.Profile.Name} comparison.csv", DefaultExtension = "csv",
                FileTypeChoices = new[] { new FilePickerFileType("CSV") { Patterns = new[] { "*.csv" } } },
            });
            var path = f?.TryGetLocalPath();
            if (path != null) CsvExport.Comparison(_session.AllItems, path);
        });
        var markAll = Btn("Mark shown as reviewed", () => { foreach (var r in _view) r.Reviewed = true; });

        var top = new DockPanel { Margin = new Thickness(12, 10, 12, 6), LastChildFill = false };
        top.Children.Add(HStack(8, new TextBlock { Text = "Show", VerticalAlignment = VerticalAlignment.Center }, _filter, _search, markAll, export));

        var bottom = new StackPanel
        {
            Margin = new Thickness(12, 6, 12, 12), Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Change the selected rows:", Opacity = 0.7, FontSize = 12 },
                _overrideBar,
                _safety,
                _summary,
                _bar,
                _progressText,
                HStack(8, _execute, _pause, _stop, Btn("Close", Close)).Also(h => h.HorizontalAlignment = HorizontalAlignment.Right),
            },
        };

        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(bottom);
        root.Children.Add(_grid);
        Content = root;

        ApplyFilter();
        UpdateSummary();
        Closing += (_, e) =>
        {
            if (_cts != null && !_executed) { e.Cancel = true; }
        };
        Closed += (_, _) => { _timer?.Stop(); };
    }

    void AddCol(string header, string prop, DataGridLength width) =>
        _grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(prop), Width = width, IsReadOnly = true });

    IEnumerable<(string, SyncAction?)> Overrides()
    {
        yield return ("Copy →", SyncAction.CopyToTarget);
        if (_session.Profile.IsTwoWay || !_session.Profile.Transform.Active) yield return ("← Copy", SyncAction.CopyToSource);
        yield return ("Delete in target", SyncAction.DeleteTarget);
        yield return ("Delete in source", SyncAction.DeleteSource);
        yield return ("Keep both", SyncAction.RenameOlder);
        yield return ("Skip", SyncAction.None);
        yield return ("Reset to plan", null);
    }

    void Override(SyncAction? action)
    {
        if (_executed || _cts != null) return;
        foreach (var r in _grid.SelectedItems.OfType<ItemRow>().ToList())
        {
            var it = r.Item;
            var a = action ?? it.PlannedAction;
            bool valid = a switch
            {
                SyncAction.CopyToTarget => it.Source != null,
                SyncAction.CopyToSource => it.Target != null && !_session.Profile.Transform.Active,
                SyncAction.DeleteTarget => it.Target != null,
                SyncAction.DeleteSource => it.Source != null,
                SyncAction.RenameOlder => it.Source != null && it.Target != null && !it.IsDir && !_session.Profile.Transform.Active,
                _ => true,
            };
            if (valid) { it.Action = a; r.Refresh(); }
        }
        UpdateSummary();
    }

    void ApplyFilter()
    {
        var f = _filter.SelectedIndex < 0 ? 0 : _filter.SelectedIndex;
        var q = _search.Text?.Trim() ?? "";
        IEnumerable<ItemRow> rows = _all;
        rows = f switch
        {
            0 => rows.Where(r => r.Item.Action != SyncAction.None || r.Item.Status is not (ItemStatus.Identical)),
            2 => rows.Where(r => r.Item.Status == ItemStatus.Conflict),
            3 => rows.Where(r => r.Item.Action is SyncAction.CopyToTarget or SyncAction.MoveToTarget),
            4 => rows.Where(r => r.Item.Action == SyncAction.CopyToSource),
            5 => rows.Where(r => r.Item.IsDelete),
            6 => rows.Where(r => !r.Item.Reviewed),
            7 => rows.Where(r => r.Item.Reviewed),
            8 => rows.Where(r => r.Item.Status == ItemStatus.Identical && r.Item.Action == SyncAction.None),
            9 => rows.Where(r => r.Item.Outcome == ItemOutcome.Failed),
            _ => rows,
        };
        if (q.Length > 0) rows = rows.Where(r => r.Item.RelPath.Contains(q, StringComparison.OrdinalIgnoreCase));
        _view.Clear();
        foreach (var r in rows) _view.Add(r);
    }

    void UpdateSummary()
    {
        var s = _session.Summarize();
        _summary.Text =
            $"Copy → target: {s.ToTarget} ({SyncSession.FormatBytes(s.BytesToTarget)})    ← source: {s.ToSource} ({SyncSession.FormatBytes(s.BytesToSource)})    " +
            $"move: {s.Moves}    delete in target: {s.DeleteTarget}    delete in source: {s.DeleteSource}    " +
            $"conflicts: {s.Conflicts} ({s.Unresolved} undecided)    timestamp fixes: {s.TimestampFixes}    identical: {s.Identical}" +
            (_session.ScanErrors.Count > 0 ? $"\n{_session.ScanErrors.Count} folder(s) could not be read — see the log." : "");
        _safety.Text = s.SafetyViolations.Count > 0 ? "Safety limit: " + string.Join("  ", s.SafetyViolations) + "  (Execute anyway only if this is expected.)" : "";
        _execute.IsEnabled = !_executed && _session.AllItems.Any(i => i.Action != SyncAction.None);
    }

    async Task Execute()
    {
        var s = _session.Summarize();
        if (s.SafetyViolations.Count > 0 &&
            await Ask(this, "Safety limit", string.Join("\n", s.SafetyViolations) + "\n\nExecute anyway?", "Cancel", "Execute anyway") != "Execute anyway")
            return;
        if (s.Unresolved > 0 &&
            await Ask(this, "Undecided conflicts", $"{s.Unresolved} conflict(s) have no action and will be skipped.", "Continue", "Go back") != "Continue")
            return;

        _cts = new CancellationTokenSource();
        _execute.IsEnabled = false; _overrideBar.IsEnabled = false;
        _pause.IsVisible = _stop.IsVisible = _bar.IsVisible = true;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) => ShowProgress();
        _timer.Start();

        var token = _cts.Token;
        var result = await Task.Run(() =>
        {
            _session.Execute(token);
            return ProfileRunner.Finish(_session);
        });

        _timer.Stop();
        _executed = true;
        _cts = null;
        _pause.IsVisible = _stop.IsVisible = false;
        ShowProgress();
        foreach (var r in _all) r.Refresh();
        UpdateSummary();
        ExecutionFinished?.Invoke(result);
        await new SummaryWindow(result).ShowDialog(this);
    }

    public event Action<RunResult>? ExecutionFinished;

    void ShowProgress()
    {
        var p = _session.Progress;
        _bar.Value = p.Percent;
        var active = p.Active.Values.Take(4).Select(a => $"{a.Path} ({a.Percent:F0}%)");
        _progressText.Text = $"{p.Phase}: {p.FilesDone}/{p.FilesTotal} items, {SyncSession.FormatBytes(p.BytesDone)} of {SyncSession.FormatBytes(p.BytesTotal)}" +
                             (p.Errors > 0 ? $", {p.Errors} error(s)" : "") + (_session.Pause.IsPaused ? " — paused" : "") +
                             (active.Any() ? "\n" + string.Join("   ", active) : "");
    }
}

/// <summary>Execution summary shown after a run.</summary>
public sealed class SummaryWindow : Window
{
    public SummaryWindow(RunResult r)
    {
        Title = $"Finished — {r.ProfileName}";
        Width = 640; Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var color = r.Status switch { RunStatus.Success => Colors.SeaGreen, RunStatus.Warnings => Colors.DarkGoldenrod, _ => Colors.IndianRed };
        var groups = new StackPanel { Spacing = 2 };
        foreach (var g in r.ErrorSummary)
            groups.Children.Add(new TextBlock { Text = $"Error {g.Code}: {g.Count} file(s) — e.g. {g.Example}", TextWrapping = TextWrapping.Wrap });
        var log = new Button { Content = "Open log", IsEnabled = r.LogFile != null };
        log.Click += (_, _) => DuoSync.Core.Engine.ServiceInstaller.OpenInShell(r.LogFile!);
        var close = new Button { Content = "Close", MinWidth = 90 };
        close.Classes.Add("accent");
        close.Click += (_, _) => Close();
        Content = new DockPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = r.Status.ToString(), FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(color) }.Also(t => DockPanel.SetDock(t, Dock.Top)),
                HStack(8, log, close).Also(h => { DockPanel.SetDock(h, Dock.Bottom); h.HorizontalAlignment = HorizontalAlignment.Right; h.Margin = new Thickness(0, 10, 0, 0); }),
                new ScrollViewer
                {
                    Content = new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            new SelectableTextBlock { Text = ProfileRunner.Report(r), FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,monospace"), FontSize = 12, TextWrapping = TextWrapping.Wrap },
                            groups,
                        },
                    },
                },
            },
        };
    }
}
