using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DuoSync.Core;
using DuoSync.Core.Engine;
using DuoSync.Core.Models;
using DuoSync.Core.Runner;
using static DuoSync.App.Ui;

namespace DuoSync.App;

public sealed class ProfileListItem : INotifyPropertyChanged
{
    public required Profile Profile { get; init; }
    string _sub = "";
    public string Title => Profile.Name;
    public string Category => Profile.Category;
    public string Subtitle { get => _sub; set { if (_sub != value) { _sub = value; Raise(nameof(Subtitle)); } } }
    IBrush _dot = Brushes.Gray;
    public IBrush Dot { get => _dot; set { _dot = value; Raise(nameof(Dot)); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Raise(string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class MainWindow : Window
{
    readonly IEngineHost _host;
    readonly ObservableCollection<ProfileListItem> _items = new();
    readonly ListBox _list;
    readonly ContentControl _editorHost = new();
    readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBox _log = new() { IsReadOnly = true, FontSize = 11, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,monospace") };
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly List<string> _logLines = new();
    Profile? _current;
    bool _dirty, _polling;
    public bool AllowClose { get; set; }

    public MainWindow(IEngineHost host)
    {
        _host = host;
        Title = "DuoSync";
        Width = 1280; Height = 820; MinWidth = 900; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://DuoSync/Assets/icon.png"))); } catch { }

        _list = new ListBox
        {
            ItemsSource = _items,
            ItemTemplate = new FuncDataTemplate<ProfileListItem>((_, _) =>
            {
                var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 6, 8, 0), VerticalAlignment = VerticalAlignment.Top };
                dot[!Avalonia.Controls.Shapes.Shape.FillProperty] = new Binding(nameof(ProfileListItem.Dot));
                var title = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
                title[!TextBlock.TextProperty] = new Binding(nameof(ProfileListItem.Title));
                var cat = new TextBlock { FontSize = 11, Opacity = 0.6 };
                cat[!TextBlock.TextProperty] = new Binding(nameof(ProfileListItem.Category));
                var sub = new TextBlock { FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
                sub[!TextBlock.TextProperty] = new Binding(nameof(ProfileListItem.Subtitle));
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                g.Children.Add(dot);
                var st = Stack(title, cat, sub);
                Grid.SetColumn(st, 1);
                g.Children.Add(st);
                return g;
            }),
        };
        _list.SelectionChanged += (_, _) => Select((_list.SelectedItem as ProfileListItem)?.Profile);

        Ui.Changed = () => { _dirty = true; _saveTimer.Stop(); _saveTimer.Start(); };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveCurrent(); };
        _statusTimer.Tick += async (_, _) => await PollStatus();

        var toolbar = new WrapPanel { Margin = new Thickness(10, 8), Orientation = Orientation.Horizontal };
        void Add(Control c) { c.Margin = new Thickness(0, 0, 6, 4); toolbar.Children.Add(c); }
        Add(Btn("＋ New", NewProfile, "New profile (Ctrl+N)"));
        Add(Btn("Duplicate", Duplicate));
        Add(Btn("Delete", async () => await DeleteCurrent()));
        Add(Btn("Import…", async () => await Import()));
        Add(Btn("Export…", async () => await Export()));
        Add(new Separator { Width = 14, Background = Brushes.Transparent });
        Add(Btn("Compare / preview", async () => await Compare(), "Scan both sides and review every change before copying (F5)", accent: true));
        Add(Btn("Run now", RunNow, "Run unattended with the profile's safety limits (F6)"));
        Add(Btn("Stop", () => { if (_current != null) _host.Stop(_current.Id); }));
        Add(Btn("Pause / resume", () =>
        {
            if (_current == null) return;
            var st = _host.Status().FirstOrDefault(s => s.Id == _current.Id);
            _host.Pause(_current.Id, st?.State != ProfileState.Paused);
        }));
        Add(new Separator { Width = 14, Background = Brushes.Transparent });
        Add(Btn("Engine dashboard", () => ServiceInstaller.OpenInShell(_host.DashboardUrl), "Web dashboard with every profile's status and history"));
        Add(Btn("Settings", async () => await OpenSettings()));

        var left = new DockPanel { Width = 290 };
        var listHeader = new TextBlock { Text = "Profiles", FontWeight = FontWeight.SemiBold, Margin = new Thickness(12, 8, 0, 6) };
        DockPanel.SetDock(listHeader, Dock.Top);
        left.Children.Add(listHeader);
        left.Children.Add(_list);

        var logPanel = new Expander { Header = "Activity", IsExpanded = false, Content = new Border { Height = 170, Child = _log }, HorizontalAlignment = HorizontalAlignment.Stretch };
        var statusBar = new Border { Padding = new Thickness(12, 4), Child = _status };

        var right = new DockPanel();
        DockPanel.SetDock(logPanel, Dock.Bottom);
        right.Children.Add(logPanel);
        right.Children.Add(_editorHost);

        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("290,4,*") };
        split.Children.Add(left);
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1);
        split.Children.Add(splitter);
        Grid.SetColumn(right, 2);
        split.Children.Add(right);

        var root = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        root.Children.Add(toolbar);
        root.Children.Add(statusBar);
        root.Children.Add(split);
        Content = root;

        KeyDown += async (_, e) =>
        {
            if (e.Key == Key.F5) await Compare();
            else if (e.Key == Key.F6) RunNow();
            else if (e.Key == Key.N && e.KeyModifiers.HasFlag(KeyModifiers.Control)) NewProfile();
            else if (e.Key == Key.S && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) SaveCurrent();
        };

        _host.Log += line => Dispatcher.UIThread.Post(() => AppendLog(line));
        if (_host is LocalEngineHost local)
            local.Engine.SessionLog += (_, line) => Dispatcher.UIThread.Post(() => AppendLog(line));

        LoadProfiles();
        _statusTimer.Start();
        Closing += (_, e) =>
        {
            SaveCurrent();
            if (!AllowClose && AppSettings.Load().MinimizeToTray) { e.Cancel = true; Hide(); }
        };
    }

    void AppendLog(string line)
    {
        _logLines.Add(line);
        if (_logLines.Count > 600) _logLines.RemoveRange(0, 100);
        _log.Text = string.Join(Environment.NewLine, _logLines);
        _log.CaretIndex = _log.Text.Length;
    }

    void LoadProfiles(string? selectId = null)
    {
        selectId ??= _current?.Id;
        _items.Clear();
        foreach (var p in ProfileStore.LoadAll()) _items.Add(new ProfileListItem { Profile = p });
        if (_items.Count == 0)
        {
            _editorHost.Content = new StackPanel
            {
                Margin = new Thickness(40), Spacing = 12, HorizontalAlignment = HorizontalAlignment.Left,
                Children =
                {
                    new TextBlock { Text = "No profiles yet", FontSize = 20, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = "A profile holds one or more pairs of folders and how to keep them in step:\ntwo-way sync, mirror backup, replication, consolidation or move.", Opacity = 0.75 },
                    Btn("Create your first profile", NewProfile, accent: true),
                },
            };
            _current = null;
            return;
        }
        var sel = _items.FirstOrDefault(i => i.Profile.Id == selectId) ?? _items[0];
        _list.SelectedItem = sel;
    }

    void Select(Profile? p)
    {
        if (p == _current) return;
        SaveCurrent();
        _current = p;
        if (p == null) { _editorHost.Content = null; return; }
        _editorHost.Content = new ProfileEditor(p, this, () =>
        {
            var it = _items.FirstOrDefault(i => i.Profile == p);
            it?.Raise();
        }).Build();
    }

    void SaveCurrent()
    {
        if (_current == null || !_dirty) return;
        _dirty = false;
        try
        {
            ProfileStore.Save(_current);
            _host.Reload();
        }
        catch (Exception ex) { AppendLog("Could not save profile: " + ex.Message); }
    }

    void NewProfile()
    {
        SaveCurrent();
        var n = 1;
        while (_items.Any(i => i.Profile.Name == $"New profile {n}")) n++;
        var p = new Profile { Name = $"New profile {n}" };
        p.Pairs.Add(new FolderPair());
        ProfileStore.Save(p);
        _host.Reload();
        LoadProfiles(p.Id);
    }

    void Duplicate()
    {
        if (_current == null) return;
        SaveCurrent();
        var p = _current.Clone();
        p.Id = Guid.NewGuid().ToString("N")[..12];
        p.Name += " (copy)";
        foreach (var pair in p.Pairs) pair.Id = Guid.NewGuid().ToString("N")[..12];
        ProfileStore.Save(p);
        _host.Reload();
        LoadProfiles(p.Id);
    }

    async Task DeleteCurrent()
    {
        if (_current == null) return;
        if (await Ask(this, "Delete profile", $"Delete the profile \"{_current.Name}\"? Your files are not touched.", "Delete", "Cancel") != "Delete") return;
        _dirty = false;
        ProfileStore.Delete(_current);
        _current = null;
        _host.Reload();
        LoadProfiles();
    }

    static readonly FilePickerFileType JsonType = new("DuoSync profile") { Patterns = new[] { "*.json" } };

    async Task Import()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import profiles", AllowMultiple = true, FileTypeFilter = new[] { JsonType } });
        string? last = null;
        foreach (var f in files)
        {
            var path = f.TryGetLocalPath(); if (path == null) continue;
            try
            {
                var p = ProfileStore.Import(path, save: false);
                if (ProfileStore.LoadAll().Any(x => x.Id == p.Id)) p.Id = Guid.NewGuid().ToString("N")[..12];
                ProfileStore.Save(p);
                last = p.Id;
            }
            catch (Exception ex) { await Info(this, "Import failed", $"{path}: {ex.Message}"); }
        }
        _host.Reload();
        LoadProfiles(last);
    }

    async Task Export()
    {
        if (_current == null) return;
        SaveCurrent();
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export profile", SuggestedFileName = _current.Name + ".json", DefaultExtension = "json", FileTypeChoices = new[] { JsonType },
        });
        var path = f?.TryGetLocalPath();
        if (path != null) ProfileStore.Export(_current, path);
    }

    async Task Compare()
    {
        if (_current == null) return;
        _dirty = true; SaveCurrent();
        var problems = _current.Validate().ToList();
        if (problems.Count > 0) { await Info(this, "Profile is not ready", string.Join("\n", problems)); return; }

        var profile = _current.Clone();
        var session = new SyncSession(profile, "Manual compare");
        session.Log += l => Dispatcher.UIThread.Post(() => AppendLog(l));
        _status.Text = $"Comparing {profile.Name}…";
        string? error = null;
        await Task.Run(() =>
        {
            try
            {
                if (!ProfileRunner.RunPre(session)) { error = session.Result.Message; return; }
                session.Compare(CancellationToken.None);
            }
            catch (SyncAbortException ex) { error = ex.Message; }
            catch (Exception ex) { error = "Compare failed: " + ex.Message; }
        });
        _status.Text = "";
        if (error != null)
        {
            session.Dispose();
            await Info(this, "Can't compare", error);
            return;
        }
        var w = new CompareWindow(session);
        w.ExecutionFinished += _ => Dispatcher.UIThread.Post(() => { _host.Reload(); RefreshEditorHistory(); });
        w.Closed += (_, _) => session.Dispose();
        await w.ShowDialog(this);
    }

    void RefreshEditorHistory()
    {
        // rebuild the editor so the History tab shows the new run
        var p = _current; _current = null; Select(p);
    }

    void RunNow()
    {
        if (_current == null) return;
        _dirty = true; SaveCurrent();
        var problems = _current.Validate().ToList();
        if (problems.Count > 0) { _ = Info(this, "Profile is not ready", string.Join("\n", problems)); return; }
        try { _host.RunNow(_current.Id); }
        catch (Exception ex) { _ = Info(this, "Run", ex.Message); }
    }

    async Task OpenSettings()
    {
        var s = AppSettings.Load();
        var w = new SettingsWindow(s);
        await w.ShowDialog(this);
        if (w.Saved)
        {
            (Application.Current as App)?.ApplyTheme(s.Theme);
            _host.Reload();
        }
    }

    readonly Dictionary<string, string> _lastStatus = new();

    async Task PollStatus()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var status = await Task.Run(() => _host.Status());
            var running = 0;
            foreach (var it in _items)
            {
                var st = status.FirstOrDefault(s => s.Id == it.Profile.Id && !s.Remote);
                if (st == null) { it.Subtitle = SyncEngine.Describe(it.Profile.Schedule); continue; }
                if (st.State is ProfileState.Running or ProfileState.Paused) running++;
                it.Subtitle = st.State switch
                {
                    ProfileState.Running => $"Running — {st.Phase} {st.Progress:F0}%",
                    ProfileState.Paused => $"Paused at {st.Progress:F0}%",
                    ProfileState.Queued => "Queued",
                    ProfileState.Disabled => "Disabled",
                    ProfileState.Waiting => "Waiting — " + st.LastMessage,
                    _ => st.LastStatus != null ? $"{st.LastStatus} · {st.LastRunUtc?.ToLocalTime():g}" : st.Schedule,
                } + (st.NextRunUtc is { } n && st.State == ProfileState.Idle ? $"\nNext: {n.ToLocalTime():g}" : "");
                it.Dot = st.State switch
                {
                    ProfileState.Running or ProfileState.Queued => Brushes.DodgerBlue,
                    ProfileState.Disabled => Brushes.Gray,
                    _ => st.Alert ? Brushes.OrangeRed : st.LastStatus switch
                    {
                        "Success" => Brushes.SeaGreen, "Warnings" => Brushes.Goldenrod, "Failed" or "Aborted" => Brushes.IndianRed, _ => Brushes.Gray,
                    },
                };
                // refresh history tab when a run finishes
                var key = st.LastRunUtc?.Ticks.ToString() ?? "";
                if (_lastStatus.TryGetValue(st.Id, out var prev) && prev != key && _current?.Id == st.Id && !_dirty) RefreshEditorHistory();
                _lastStatus[st.Id] = key;
            }
            _status.Text = (_host.IsRemote ? "Connected to the background service" : "Scheduler running in this app") +
                           $" · {_items.Count} profile(s) · {running} running · dashboard {_host.DashboardUrl}";
            (Application.Current as App)?.UpdateTray(status);
        }
        catch { }
        finally { _polling = false; }
    }

    public void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
