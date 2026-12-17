using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace DuoSync.App;

/// <summary>Small helpers for building the UI in code and binding controls to profile settings.</summary>
public static class Ui
{
    public static Action? Changed;
    static void Touch() => Changed?.Invoke();

    public static TextBlock Header(string text) => new()
    {
        Text = text, FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 14, 0, 6),
    };

    public static TextBlock Hint(string text) => new()
    {
        Text = text, Opacity = 0.65, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
    };

    public static Control Row(string label, Control editor, string? tip = null)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*"), Margin = new Thickness(0, 3) };
        var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        if (tip != null) { ToolTip.SetTip(l, tip); ToolTip.SetTip(editor, tip); }
        g.Children.Add(l);
        Grid.SetColumn(editor, 1);
        g.Children.Add(editor);
        return g;
    }

    public static StackPanel Stack(params Control[] children)
    {
        var s = new StackPanel { Spacing = 2 };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    public static StackPanel HStack(double spacing, params Control[] children)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    public static ScrollViewer Page(params Control[] children) => new()
    {
        Content = new StackPanel { Spacing = 2, Margin = new Thickness(16, 6, 22, 20), Children = { } }.With(children),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    public static StackPanel With(this StackPanel s, IEnumerable<Control> children)
    {
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    public static TextBox Text(string? value, Action<string> set, string? watermark = null, bool multiline = false)
    {
        var tb = new TextBox { Text = value ?? "", Watermark = watermark };
        if (multiline) { tb.AcceptsReturn = true; tb.TextWrapping = TextWrapping.NoWrap; tb.Height = 92; }
        tb.TextChanged += (_, _) => { set(tb.Text ?? ""); Touch(); };
        return tb;
    }

    public static TextBox Lines(List<string> list, string? watermark = null)
    {
        var tb = Text(string.Join(Environment.NewLine, list), v =>
        {
            list.Clear();
            list.AddRange(v.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0));
        }, watermark, multiline: true);
        return tb;
    }

    public static CheckBox Check(string text, bool value, Action<bool> set, string? tip = null)
    {
        var cb = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 2) };
        if (tip != null) ToolTip.SetTip(cb, tip);
        cb.IsCheckedChanged += (_, _) => { set(cb.IsChecked == true); Touch(); };
        return cb;
    }

    public static NumericUpDown Number(double value, double min, double max, Action<double> set, double inc = 1, string format = "0")
    {
        var n = new NumericUpDown
        {
            Value = (decimal)value, Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)inc,
            FormatString = format, Width = 160, HorizontalAlignment = HorizontalAlignment.Left,
        };
        n.ValueChanged += (_, e) => { if (e.NewValue is { } v) { set((double)v); Touch(); } };
        return n;
    }

    /// <summary>Number box where empty means "not set".</summary>
    public static TextBox OptionalNumber(double? value, Action<double?> set, string watermark = "not set")
    {
        var tb = new TextBox { Text = value?.ToString(System.Globalization.CultureInfo.CurrentCulture) ?? "", Watermark = watermark, Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        tb.TextChanged += (_, _) =>
        {
            var t = tb.Text?.Trim();
            if (string.IsNullOrEmpty(t)) set(null);
            else if (double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var d)) set(d);
            Touch();
        };
        return tb;
    }

    public static ComboBox Choice<T>(T value, Action<T> set, Func<T, string>? label = null) where T : struct, System.Enum
    {
        var values = System.Enum.GetValues<T>();
        var cb = new ComboBox
        {
            ItemsSource = values.Select(v => label != null ? label(v) : Spaced(v.ToString())).ToList(),
            SelectedIndex = Array.IndexOf(values, value),
            MinWidth = 220,
        };
        cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) { set(values[cb.SelectedIndex]); Touch(); } };
        return cb;
    }

    public static string Spaced(string pascal) =>
        string.Concat(pascal.Select((c, i) => i > 0 && char.IsUpper(c) && !char.IsUpper(pascal[i - 1]) ? " " + char.ToLower(c) : c.ToString()));

    public static Control FolderBox(string value, Action<string> set, Window owner, string? watermark = null)
    {
        var tb = Text(value, set, watermark ?? "Folder, network path (\\\\server\\share) or variable like {DRIVE:Backup}\\Photos");
        var btn = new Button { Content = "Browse…", Margin = new Thickness(6, 0, 0, 0) };
        btn.Click += async (_, _) =>
        {
            var r = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose folder", AllowMultiple = false });
            var p = r.FirstOrDefault()?.TryGetLocalPath();
            if (p != null) tb.Text = p;
        };
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        g.Children.Add(tb);
        Grid.SetColumn(btn, 1);
        g.Children.Add(btn);
        return g;
    }

    public static Button Btn(string text, Action click, string? tip = null, bool accent = false)
    {
        var b = new Button { Content = text };
        if (accent) b.Classes.Add("accent");
        if (tip != null) ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    // ───── dialogs ─────

    public static async Task<string?> Ask(Window owner, string title, string message, params string[] buttons)
    {
        if (buttons.Length == 0) buttons = new[] { "OK" };
        string? result = null;
        var w = new Window
        {
            Title = title, Width = 520, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        for (int i = 0; i < buttons.Length; i++)
        {
            var b = buttons[i];
            var btn = new Button { Content = b, MinWidth = 80 };
            if (i == 0) btn.Classes.Add("accent");
            btn.Click += (_, _) => { result = b; w.Close(); };
            row.Children.Add(btn);
        }
        w.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 16,
            Children =
            {
                new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxHeight = 500 },
                row,
            },
        };
        await w.ShowDialog(owner);
        return result;
    }

    public static Task Info(Window owner, string title, string message) => Ask(owner, title, message, "OK");

    public static async Task<string?> Prompt(Window? owner, string title, string message, bool password = false, string initial = "")
    {
        string? result = null;
        var w = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        var tb = new TextBox { Text = initial };
        if (password) tb.PasswordChar = '•';
        var ok = new Button { Content = "OK", MinWidth = 80, IsDefault = true };
        ok.Classes.Add("accent");
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        ok.Click += (_, _) => { result = tb.Text ?? ""; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, tb, HStack(8, ok, cancel).Also(s => s.HorizontalAlignment = HorizontalAlignment.Right) },
        };
        w.Opened += (_, _) => tb.Focus();
        if (owner != null) await w.ShowDialog(owner);
        else
        {
            var tcs = new TaskCompletionSource();
            w.Closed += (_, _) => tcs.TrySetResult();
            w.Show();
            await tcs.Task;
        }
        return result;
    }

    public static T Also<T>(this T t, Action<T> a) { a(t); return t; }
}
