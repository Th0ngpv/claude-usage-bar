// Claude usage overlay for the Windows taskbar.
// Data comes from `claude -p "/usage"`, which the CLI answers locally at no token cost.
// Hover: details.  Click: refresh.  Right-click: menu.  Rebuild with build.cmd.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;

[assembly: System.Reflection.AssemblyTitle("Claude Usage Bar")]
[assembly: System.Reflection.AssemblyProduct("Claude Usage Bar")]
[assembly: System.Reflection.AssemblyDescription("Claude usage limits on the Windows taskbar")]
[assembly: System.Reflection.AssemblyVersion("1.2.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.2.0")]

class Limit
{
    public string Name;
    public double Percent;
    public string ResetText = "";
    public DateTime? ResetAt;
}

// ---------------------------------------------------------------- data

static class Usage
{
    static readonly Regex Row = new Regex(@"^(Current [^:]+):\s*(\d+(?:\.\d+)?)% used(.*)$", RegexOptions.Multiline);
    static readonly Regex Reset = new Regex(@"resets\s+(.+?)\s*(?:\(|$)");

    // The VS Code extension updates into a new folder each time, so look it up on every refresh.
    static string FindClaude()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string ext = Path.Combine(home, @".vscode\extensions");
        if (Directory.Exists(ext))
        {
            string best = null;
            Version bestV = null;
            foreach (string dir in Directory.GetDirectories(ext, "anthropic.claude-code-*"))
            {
                Match m = Regex.Match(Path.GetFileName(dir), @"(\d+\.\d+\.\d+)");
                string exe = Path.Combine(dir, @"resources\native-binary\claude.exe");
                if (!m.Success || !File.Exists(exe)) continue;
                Version v = new Version(m.Groups[1].Value);
                if (bestV == null || v > bestV) { best = exe; bestV = v; }
            }
            if (best != null) return best;
        }
        var dirs = new List<string> { Path.Combine(home, @".local\bin") };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
        foreach (string d in dirs)
        {
            try
            {
                string exe = Path.Combine(d.Trim('"', ' '), "claude.exe");
                if (File.Exists(exe)) return exe;
            }
            catch (ArgumentException) { }
        }
        throw new Exception("Claude Code not found");
    }

    // spentTokens is set if the CLI ever treats /usage as a real prompt; the caller then stops polling.
    public static List<Limit> Fetch(out bool spentTokens)
    {
        spentTokens = false;
        var psi = new ProcessStartInfo(FindClaude(),
            "-p \"/usage\" --output-format json --no-session-persistence --safe-mode")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        string json;
        using (Process p = Process.Start(psi))
        {
            p.StandardInput.Close();
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(45000))
            {
                try { p.Kill(); } catch (InvalidOperationException) { }
                throw new Exception("Claude Code timed out");
            }
            json = read.Result;
        }

        Dictionary<string, object> obj;
        try { obj = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json); }
        catch (Exception) { throw new Exception("Unexpected reply from Claude Code"); }
        if (obj == null) throw new Exception("No reply from Claude Code");

        object cost, result;
        if (obj.TryGetValue("total_cost_usd", out cost) && Convert.ToDouble(cost, CultureInfo.InvariantCulture) > 0)
        {
            spentTokens = true;
            throw new Exception("/usage is not supported by this Claude version. Paused");
        }
        obj.TryGetValue("result", out result);

        var limits = new List<Limit>();
        foreach (Match m in Row.Matches(((result as string) ?? "").Replace("\r", "")))
        {
            var l = new Limit
            {
                Name = m.Groups[1].Value,
                Percent = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)
            };
            Match r = Reset.Match(m.Groups[3].Value);
            if (r.Success)
            {
                l.ResetText = r.Groups[1].Value;
                l.ResetAt = ParseReset(l.ResetText);
            }
            limits.Add(l);
        }
        if (limits.Count == 0) throw new Exception("No usage data. Are you signed in?");
        return limits;
    }

    static DateTime? ParseReset(string s)
    {
        DateTime t;
        var c = CultureInfo.InvariantCulture;
        if (DateTime.TryParseExact(s, new[] { "MMM d, h:mmtt", "MMM d, htt" }, c, DateTimeStyles.None, out t))
            return t < DateTime.Now.AddDays(-30) ? t.AddYears(1) : t;
        if (DateTime.TryParseExact(s, new[] { "h:mmtt", "htt" }, c, DateTimeStyles.None, out t))
            return t < DateTime.Now ? t.AddDays(1) : t;
        return null;
    }
}

// ---------------------------------------------------------------- history

struct Sample
{
    public DateTime Time, Reset;
    public double Percent;
    public string Name;
}

// Readings from the last 8 days, kept in a small local CSV so graphs survive a restart.
class History
{
    static readonly TimeSpan Keep = TimeSpan.FromDays(8);
    readonly string file;
    List<Sample> all = new List<Sample>();
    DateTime pruned;

    public History(string path, DateTime now)
    {
        file = path;
        try
        {
            if (File.Exists(file))
                foreach (string line in File.ReadAllLines(file))
                {
                    Sample x;
                    if (TryParse(line, out x) && x.Time <= now) all.Add(x);
                }
            Directory.CreateDirectory(Path.GetDirectoryName(file));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Prune(now);
    }

    public void Add(List<Limit> limits, DateTime now)
    {
        var added = limits.Where(l => l.ResetAt != null).Select(l => new Sample
        { Time = now, Reset = l.ResetAt.Value, Percent = l.Percent, Name = l.Name }).ToList();
        all.AddRange(added);
        // If the file can't be written, graphs still work until the bar closes.
        try { File.AppendAllLines(file, added.Select(Format)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (now - pruned > TimeSpan.FromDays(1)) Prune(now);
    }

    // Readings that belong to the limit's current window, oldest first.
    public List<Sample> Of(Limit l)
    {
        if (l.ResetAt == null) return new List<Sample>();
        return all.Where(x => x.Name == l.Name && Math.Abs((x.Reset - l.ResetAt.Value).TotalMinutes) <= 10).ToList();
    }

    void Prune(DateTime now)
    {
        pruned = now;
        int before = all.Count;
        all = all.Where(x => now - x.Time <= Keep).OrderBy(x => x.Time).ToList();
        if (all.Count == before) return;
        try { File.WriteAllLines(file, all.Select(Format)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string Format(Sample x)
    {
        return x.Time.ToUniversalTime().ToString("s") + "Z," + x.Reset.ToUniversalTime().ToString("s") + "Z," +
            x.Percent.ToString(CultureInfo.InvariantCulture) + "," + x.Name;
    }

    static bool TryParse(string line, out Sample x)
    {
        x = new Sample();
        string[] f = line.Split(new[] { ',' }, 4);
        var c = CultureInfo.InvariantCulture;
        if (f.Length < 4 || !DateTime.TryParse(f[0], c, DateTimeStyles.None, out x.Time)
            || !DateTime.TryParse(f[1], c, DateTimeStyles.None, out x.Reset)
            || !double.TryParse(f[2], NumberStyles.Float, c, out x.Percent)) return false;
        x.Name = f[3];
        return true;
    }
}

// ---------------------------------------------------------------- forecast

class Estimate
{
    public double AtReset;      // projected percent used when the limit resets
    public DateTime? RunsOutAt; // set only if that happens before the reset
}

// Session: pace over the last hour, so slowing down shows up quickly.
// Week, or without enough history yet: average pace since the limit started.
static class Forecast
{
    static readonly TimeSpan Recent = TimeSpan.FromMinutes(60), MinRecent = TimeSpan.FromMinutes(30);

    static bool IsSession(Limit l) { return l.Name == "Current session"; }
    public static TimeSpan Window(Limit l) { return IsSession(l) ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7); }

    // Null when there is no reset time or it is too early to say.
    public static Estimate Get(Limit l, List<Sample> samples, DateTime now)
    {
        if (l.ResetAt == null || l.ResetAt.Value <= now) return null;
        TimeSpan left = l.ResetAt.Value - now, elapsed = Window(l) - left;
        if (elapsed < (IsSession(l) ? TimeSpan.FromMinutes(15) : TimeSpan.FromHours(12))) return null;

        double perHour = l.Percent / elapsed.TotalHours;
        if (IsSession(l))
        {
            var recent = samples.Where(x => now - x.Time <= Recent).ToList();
            for (int i = recent.Count - 1; i > 0; i--) // ignore anything before usage was set back
                if (recent[i].Percent < recent[i - 1].Percent) { recent.RemoveRange(0, i); break; }
            if (recent.Count > 1 && now - recent[0].Time >= MinRecent)
                perHour = Math.Max(0, l.Percent - recent[0].Percent) / (now - recent[0].Time).TotalHours;
        }

        var e = new Estimate { AtReset = l.Percent + perHour * left.TotalHours };
        if (l.Percent < 100 && e.AtReset >= 100)
            e.RunsOutAt = now.AddHours((100 - l.Percent) / perHour);
        return e;
    }
}

// ---------------------------------------------------------------- ui

static class Theme
{
    public static bool Light;
    public static readonly Brush Clay = B("#D97757");
    public static readonly Brush Alert = B("#E5534B");
    public static Brush Text { get { return Light ? B("#1F1E1D") : B("#F5F4EE"); } }
    public static Brush Muted { get { return Light ? B("#6B6963") : B("#A6A39A"); } }
    public static Brush Track { get { return Light ? B("#26000000") : B("#2EF5F4EE"); } }
    public static Brush Hover { get { return Light ? B("#14000000") : B("#14FFFFFF"); } }
    public static Brush Card { get { return Light ? B("#FAF9F5") : B("#262624"); } }
    public static Brush Edge { get { return Light ? B("#E3E0D6") : B("#3D3C38"); } }

    public static Brush B(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public static bool ReadLight()
    {
        object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
        return v is int && (int)v == 1;
    }
}

class Meter : Grid
{
    readonly Border fill, ghost; // ghost: where the forecast says usage will be at reset
    readonly double width;

    public Meter(double w, double h)
    {
        width = w; Width = w; Height = h;
        VerticalAlignment = VerticalAlignment.Center;
        Children.Add(new Border { Background = Theme.Track, CornerRadius = new CornerRadius(h / 2) });
        ghost = new Border
        {
            CornerRadius = new CornerRadius(h / 2), Width = 0, Opacity = 0.35,
            HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.Clay
        };
        Children.Add(ghost);
        fill = new Border
        {
            CornerRadius = new CornerRadius(h / 2), Width = 0,
            HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.Clay
        };
        Children.Add(fill);
    }

    public void Set(double percent, Estimate estimate, bool animate)
    {
        fill.Background = percent >= 90 ? Theme.Alert : Theme.Clay;
        ghost.Background = estimate != null && estimate.RunsOutAt != null ? Theme.Alert : Theme.Clay;
        Size(fill, percent, animate);
        Size(ghost, estimate == null ? 0 : estimate.AtReset, animate);
    }

    void Size(Border b, double percent, bool animate)
    {
        double p = Math.Max(0, Math.Min(100, percent));
        double target = p <= 0 ? 0 : Math.Max(Height, width * p / 100);
        if (animate)
            b.BeginAnimation(WidthProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(500))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        else
        {
            b.BeginAnimation(WidthProperty, null);
            b.Width = target;
        }
    }
}

// Usage across one limit's window, from its start to its reset.
// Solid line: readings. Thin line: no readings (bar not running). Dashed: forecast.
class Chart : Canvas
{
    const double Pad = 5;
    static readonly TimeSpan Gap = TimeSpan.FromMinutes(20);

    readonly Limit limit;
    readonly List<Sample> points = new List<Sample>(); // starts with the known 0% at the start of the window
    readonly List<bool> gaps = new List<bool>();       // gaps[i]: readings are missing just before points[i]
    readonly Estimate estimate;
    readonly DateTime start, end, now;
    readonly Line cross;
    readonly Ellipse probe;
    readonly Action<string> readout; // null restores the normal text

    public Chart(Limit l, List<Sample> samples, Estimate e, DateTime at, double w, double h, Action<string> show)
    {
        limit = l; estimate = e; now = at; readout = show;
        Width = w; Height = h;
        Background = Brushes.Transparent; // the whole plot is the hover target
        end = l.ResetAt.Value;
        start = end - Forecast.Window(l);

        Rule(100, new DoubleCollection { 2, 3 });
        Rule(0, null);

        var raw = samples.Where(x => x.Time > start && x.Time <= now).ToList();
        raw.Insert(0, new Sample { Time = start, Percent = 0 });
        raw.Add(new Sample { Time = now, Percent = l.Percent });
        Thin(raw);

        var area = new Polygon { Fill = Theme.Clay, Opacity = 0.14 };
        area.Points.Add(new Point(X(start), Y(0)));
        foreach (Sample x in points) area.Points.Add(At(x));
        area.Points.Add(new Point(X(now), Y(0)));
        Children.Add(area);

        for (int i = 1; i < points.Count; )
        {
            bool gap = gaps[i];
            var line = Stroke(Theme.Clay, gap ? 1 : 2);
            if (gap) line.Opacity = 0.6;
            line.Points.Add(At(points[i - 1]));
            do line.Points.Add(At(points[i++])); while (!gap && i < points.Count && !gaps[i]);
            Children.Add(line);
        }

        if (e != null)
        {
            bool runsOut = e.RunsOutAt != null;
            var line = Stroke(runsOut ? Theme.Alert : Theme.Muted, 1.5);
            line.StrokeDashArray = new DoubleCollection { 2, 2.5 };
            line.Points.Add(new Point(X(now), Y(l.Percent)));
            line.Points.Add(new Point(X(runsOut ? e.RunsOutAt.Value : end), Y(e.AtReset)));
            Children.Add(line);
            if (runsOut) Dot(Theme.Alert, 7, X(e.RunsOutAt.Value), Y(100));
        }
        Dot(Theme.Clay, 8, X(now), Y(l.Percent));

        cross = new Line { Y1 = Y(100), Y2 = Y(0), Stroke = Theme.Muted, StrokeThickness = 1, Visibility = Visibility.Hidden };
        Children.Add(cross);
        probe = Dot(Theme.Text, 7, 0, 0);
        probe.Visibility = Visibility.Hidden;
        MouseMove += delegate(object o, MouseEventArgs a) { Probe(a.GetPosition(this).X); };
        MouseLeave += delegate { cross.Visibility = probe.Visibility = Visibility.Hidden; readout(null); };
    }

    double X(DateTime t) { return Pad + (Width - 2 * Pad) * (t - start).TotalSeconds / (end - start).TotalSeconds; }
    double Y(double p) { return Pad + (Height - 2 * Pad) * (1 - Math.Max(0, Math.Min(100, p)) / 100); }
    Point At(Sample x) { return new Point(X(x.Time), Y(x.Percent)); }
    public int GapCount { get { return gaps.Count(g => g); } }

    // One reading per pixel is plenty. Gaps are found first, on the full data.
    void Thin(List<Sample> raw)
    {
        for (int i = 0; i < raw.Count; i++)
        {
            bool gap = i > 0 && raw[i].Time - raw[i - 1].Time > Gap;
            int last = points.Count - 1;
            if (last > 0 && !gap && (int)X(points[last].Time) == (int)X(raw[i].Time))
                points[last] = raw[i];
            else { points.Add(raw[i]); gaps.Add(gap); }
        }
    }

    void Rule(double p, DoubleCollection dash)
    {
        Children.Add(new Line
        {
            X1 = Pad, X2 = Width - Pad, Y1 = Y(p), Y2 = Y(p),
            Stroke = Theme.Track, StrokeThickness = 1, StrokeDashArray = dash
        });
    }

    static Polyline Stroke(Brush b, double w)
    {
        return new Polyline { Stroke = b, StrokeThickness = w, StrokeLineJoin = PenLineJoin.Round };
    }

    Ellipse Dot(Brush b, double size, double x, double y)
    {
        double full = size + 4; // with a ring in the card color, so it stands off the line
        var d = new Ellipse { Width = full, Height = full, Fill = b, Stroke = Theme.Card, StrokeThickness = 2 };
        SetLeft(d, x - full / 2); SetTop(d, y - full / 2);
        Children.Add(d);
        return d;
    }

    // Crosshair: snaps to the nearest reading, or follows the forecast past "now".
    public void Probe(double mouseX)
    {
        double f = Math.Max(0, Math.Min(1, (mouseX - Pad) / (Width - 2 * Pad)));
        DateTime t = start.AddSeconds((end - start).TotalSeconds * f);
        double p;
        string mark = "";
        if (t <= now || estimate == null)
        {
            Sample near = points.OrderBy(x => Math.Abs((x.Time - t).TotalSeconds)).First();
            t = near.Time; p = near.Percent;
        }
        else
        {
            p = Math.Min(100, limit.Percent + (estimate.AtReset - limit.Percent) * (t - now).TotalSeconds / (end - now).TotalSeconds);
            mark = "~";
        }
        cross.X1 = cross.X2 = X(t);
        SetLeft(probe, X(t) - probe.Width / 2); SetTop(probe, Y(p) - probe.Height / 2);
        cross.Visibility = probe.Visibility = Visibility.Visible;
        string when = end - start > TimeSpan.FromDays(1) ? t.ToString("ddd ") + t.ToString("t") : t.ToString("t");
        readout(when + " · " + mark + Math.Round(p).ToString(CultureInfo.InvariantCulture) + "%");
    }
}

class Bar : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppName = "ClaudeUsageBar";
    static readonly TimeSpan Every = TimeSpan.FromMinutes(3);

    IntPtr hwnd;
    Border root;
    Meter sessionMeter, weekMeter;
    TextBlock sessionText, weekText;
    Spark spark;
    Popup popup;
    List<Limit> limits;
    readonly History history = new History(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), AppName, "history.csv"), DateTime.Now);
    readonly DispatcherTimer closing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
    Border card;
    string error;
    DateTime updated, lastTry;
    bool busy, paused;
    Native.WinEventProc hook; // field keeps the delegate alive for native code

    public Bar(bool peek)
    {
        Title = "Claude usage";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 8; Top = SystemParameters.PrimaryScreenHeight - 44;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        UseLayoutRounding = true;

        Theme.Light = Theme.ReadLight();
        Build();

        SourceInitialized += delegate
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.SetWindowLong(hwnd, -20, Native.GetWindowLong(hwnd, -20) | 0x08000000 | 0x80); // no-activate, tool window
            hook = delegate { Dispatcher.BeginInvoke(new Action(Dock)); };
            Native.SetWinEventHook(3, 3, IntPtr.Zero, hook, 0, 0, 0); // foreground window changed
            Dock();
        };

        var dock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        dock.Tick += delegate { Tick(); };
        dock.Start();
        closing.Tick += delegate { closing.Stop(); popup.IsOpen = false; };
        Refresh();

        if (peek) Loaded += delegate { popup.StaysOpen = true; OpenPopup(); };
    }

    void Build()
    {
        sessionMeter = new Meter(76, 4);
        weekMeter = new Meter(76, 4);
        sessionText = Label("–", 11, Theme.Text, FontWeights.SemiBold);
        weekText = Label("–", 11, Theme.Text, FontWeights.SemiBold);

        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        foreach (double w in new[] { 22.0, 76.0, 38.0 })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        AddRow(grid, 0, "5h", sessionMeter, sessionText);
        AddRow(grid, 1, "7d", weekMeter, weekText);

        spark = new Spark(18);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(spark);
        row.Children.Add(grid);

        root = new Border
        {
            Height = 40, Padding = new Thickness(9, 0, 7, 0), CornerRadius = new CornerRadius(5),
            Background = Theme.B("#01000000"), // almost invisible, but still catches the mouse
            Child = row
        };
        popup = new Popup
        {
            PlacementTarget = root, Placement = PlacementMode.Top, VerticalOffset = -4, HorizontalOffset = -12,
            AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade, StaysOpen = true
        };
        root.MouseEnter += delegate { root.Background = Theme.Hover; OpenPopup(); };
        root.MouseLeave += delegate { root.Background = Theme.B("#01000000"); closing.Start(); };
        // A short delay lets the mouse travel from the bar to the card to explore the graphs.
        card = new Border();
        card.MouseEnter += delegate { closing.Stop(); };
        card.MouseLeave += delegate { closing.Start(); };
        card.MouseLeftButtonUp += delegate { paused = false; Refresh(); };
        popup.Child = card;
        root.MouseLeftButtonUp += delegate { paused = false; Refresh(); };
        root.MouseRightButtonUp += delegate { OpenMenu(); };
        Content = root;
        Render(false);
    }

    static void AddRow(Grid g, int r, string name, Meter meter, TextBlock value)
    {
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
        var label = Label(name, 11, Theme.Muted, FontWeights.Normal);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        UIElement[] cells = { label, meter, value };
        for (int c = 0; c < 3; c++)
        {
            Grid.SetRow(cells[c], r); Grid.SetColumn(cells[c], c);
            g.Children.Add(cells[c]);
        }
    }

    static TextBlock Label(string s, double size, Brush color, FontWeight weight)
    {
        var t = new TextBlock
        {
            Text = s, FontSize = size, Foreground = color, FontWeight = weight,
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        return t;
    }

    static string Pct(double p) { return Math.Round(p).ToString(CultureInfo.InvariantCulture) + "%"; }

    Limit Find(string prefix)
    {
        if (limits == null) return null;
        var hits = limits.Where(l => l.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.FirstOrDefault(l => l.Name.Contains("all models")) ?? hits.FirstOrDefault();
    }

    void Render(bool animate)
    {
        Limit s = Find("Current session"), w = Find("Current week");
        ShowRow(s, sessionMeter, sessionText, animate);
        ShowRow(w, weekMeter, weekText, animate);
        ((UIElement)root.Child).Opacity = error == null ? 1 : 0.5; // dimmed = numbers may be stale
        if (popup.IsOpen) FillPopup();
    }

    void ShowRow(Limit l, Meter meter, TextBlock text, bool animate)
    {
        Estimate e = l == null ? null : Forecast.Get(l, history.Of(l), DateTime.Now);
        meter.Set(l == null ? 0 : l.Percent, e, animate);
        text.Text = l == null ? "–" : Pct(l.Percent);
        text.Foreground = e != null && e.RunsOutAt != null ? Theme.Alert : Theme.Text;
    }

    void Refresh()
    {
        if (busy) return;
        busy = true;
        lastTry = DateTime.Now;
        spark.Pulse(true);
        ThreadPool.QueueUserWorkItem(delegate
        {
            List<Limit> got = null;
            string err = null;
            bool spent = false;
            try { got = Usage.Fetch(out spent); }
            catch (Exception ex) { err = ex.Message; }
            Dispatcher.BeginInvoke(new Action(delegate
            {
                busy = false;
                error = err;
                if (spent) paused = true;
                if (got != null)
                {
                    limits = got;
                    updated = DateTime.Now;
                    history.Add(got, updated);
                }
                spark.Pulse(false);
                Render(true);
            }));
        });
    }

    void Tick()
    {
        Dock();
        if (!paused && DateTime.Now - lastTry >= Every) Refresh();
        if (Theme.ReadLight() != Theme.Light)
        {
            popup.IsOpen = false;
            Theme.Light = !Theme.Light;
            Build();
        }
    }

    // Sit at the left edge of the taskbar, above it, and get out of the way of fullscreen apps.
    void Dock()
    {
        Native.RECT t;
        IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
        if (hwnd == IntPtr.Zero || tray == IntPtr.Zero || !Native.GetWindowRect(tray, out t)) return;

        bool hide = FullscreenApp();
        if (hide) popup.IsOpen = false;
        if (hide == IsVisible) Visibility = hide ? Visibility.Hidden : Visibility.Visible;
        if (hide) return;

        Native.RECT me;
        Native.GetWindowRect(hwnd, out me);
        int y = t.Top + ((t.Bottom - t.Top) - (me.Bottom - me.Top)) / 2;
        Native.SetWindowPos(hwnd, new IntPtr(-1), t.Left + 6, y, 0, 0, 0x0001 | 0x0010 | 0x0200);
    }

    static bool FullscreenApp()
    {
        IntPtr f = Native.GetForegroundWindow();
        Native.RECT r;
        if (f == IntPtr.Zero || !Native.GetWindowRect(f, out r)) return false;
        var cls = new StringBuilder(64);
        Native.GetClassName(f, cls, 64);
        string c = cls.ToString();
        if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" ||
            c == "Windows.UI.Core.CoreWindow" || c == "XamlExplorerHostIslandWindow") return false;
        return r.Left <= 0 && r.Top <= 0 &&
               r.Right >= Native.GetSystemMetrics(0) && r.Bottom >= Native.GetSystemMetrics(1);
    }

    // ------------------------------------------------------------ details card

    void OpenPopup() { closing.Stop(); FillPopup(); popup.IsOpen = true; }

    void FillPopup()
    {
        var stack = new StackPanel { Width = 232 };
        stack.Children.Add(Label("Claude usage", 13, Theme.Text, FontWeights.SemiBold));
        if (limits != null)
            foreach (Limit l in limits)
            {
                var head = new Grid { Margin = new Thickness(0, 12, 0, 5) };
                head.Children.Add(Label(Nice(l.Name), 12, Theme.Text, FontWeights.Normal));
                var pct = Label(Pct(l.Percent), 12, Theme.Text, FontWeights.SemiBold);
                pct.HorizontalAlignment = HorizontalAlignment.Right;
                head.Children.Add(pct);
                stack.Children.Add(head);
                Estimate e = Forecast.Get(l, history.Of(l), DateTime.Now);
                if (l.ResetAt != null && l.ResetAt.Value > DateTime.Now)
                {
                    string normal = pct.Text;
                    stack.Children.Add(new Chart(l, history.Of(l), e, DateTime.Now, 242, 58,
                        t => pct.Text = t ?? normal) { Margin = new Thickness(-5, 0, -5, 0) });
                    stack.Children.Add(TimeAxis(l));
                }
                else
                {
                    var m = new Meter(232, 5);
                    m.Set(l.Percent, e, false);
                    stack.Children.Add(m);
                }
                if (l.ResetText != "")
                {
                    var r = Label(ResetLabel(l), 11, Theme.Muted, FontWeights.Normal);
                    r.Margin = new Thickness(0, 5, 0, 0);
                    stack.Children.Add(r);
                    bool runsOut = l.Percent >= 100 || (e != null && e.RunsOutAt != null);
                    var f1 = Label(EstimateLabel(l, e), 11, runsOut ? Theme.Alert : Theme.Muted, FontWeights.Normal);
                    f1.Margin = new Thickness(0, 2, 0, 0);
                    f1.TextWrapping = TextWrapping.Wrap;
                    stack.Children.Add(f1);
                }
            }
        string foot = error != null ? error + ". Click to retry."
            : updated == DateTime.MinValue ? "Loading…"
            : "Updated " + updated.ToString("t") + " · click to refresh";
        var f = Label(foot, 11, error != null ? Theme.Alert : Theme.Muted, FontWeights.Normal);
        f.TextWrapping = TextWrapping.Wrap;
        stack.Children.Add(new Border
        {
            BorderBrush = Theme.Edge, BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(0, 9, 0, 0), Child = f
        });
        card.Margin = new Thickness(12, 12, 12, 8);
        card.Padding = new Thickness(14, 12, 14, 11);
        card.CornerRadius = new CornerRadius(10);
        card.Background = Theme.Card;
        card.BorderBrush = Theme.Edge;
        card.BorderThickness = new Thickness(1);
        card.Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.35 };
        card.Child = stack;
    }

    static UIElement TimeAxis(Limit l)
    {
        DateTime end = l.ResetAt.Value, start = end - Forecast.Window(l);
        string f = end - start > TimeSpan.FromDays(1) ? "MMM d" : "t";
        var g = new Grid();
        g.Children.Add(Label(start.ToString(f), 10, Theme.Muted, FontWeights.Normal));
        var r = Label(end.ToString(f), 10, Theme.Muted, FontWeights.Normal);
        r.HorizontalAlignment = HorizontalAlignment.Right;
        g.Children.Add(r);
        return g;
    }

    static string Nice(string n)
    {
        if (n == "Current session") return "Session (5h)";
        if (n == "Current week (all models)") return "Week, all models";
        return n.Replace("Current week (", "Week, ").Replace(")", "");
    }

    public static string EstimateLabel(Limit l, Estimate e)
    {
        if (l.Percent >= 100) return "Limit reached";
        if (e == null) return "Too early to estimate";
        if (e.RunsOutAt == null) return "At this pace, about " + Pct(Math.Min(99, e.AtReset)) + " used by reset";
        DateTime t = e.RunsOutAt.Value;
        string when = t - DateTime.Now < TimeSpan.FromHours(12) ? t.ToString("t") : t.ToString("ddd ") + t.ToString("t");
        return "Runs out about " + when + ", " + Span(l.ResetAt.Value - t) + " before reset";
    }

    static string Span(TimeSpan t)
    {
        return t.TotalDays >= 1 ? (int)t.TotalDays + "d " + t.Hours + "h"
            : t.TotalHours >= 1 ? t.Hours + "h " + t.Minutes + "m"
            : t.Minutes + "m";
    }

    static string ResetLabel(Limit l)
    {
        if (l.ResetAt == null) return "Resets " + l.ResetText;
        TimeSpan left = l.ResetAt.Value - DateTime.Now;
        if (left.TotalMinutes < 1) return "Resetting now";
        return "Resets in " + Span(left) + " · " + l.ResetText;
    }

    // ------------------------------------------------------------ menu

    static string RunCommand { get { return "\"" + Process.GetCurrentProcess().MainModule.FileName + "\""; } }

    public static bool StartsAtLogin
    {
        get
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && string.Equals(k.GetValue(AppName) as string, RunCommand, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (value) k.SetValue(AppName, RunCommand);
                else k.DeleteValue(AppName, false);
        }
    }

    static ResourceDictionary MenuStyle()
    {
        string xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style x:Key='menu' TargetType='ContextMenu'>
    <Setter Property='HasDropShadow' Value='False'/>
    <Setter Property='Template'><Setter.Value>
      <ControlTemplate TargetType='ContextMenu'>
        <Border Background='CARD' BorderBrush='EDGE' BorderThickness='1' CornerRadius='8' Padding='4'><ItemsPresenter/></Border>
      </ControlTemplate>
    </Setter.Value></Setter>
  </Style>
  <Style TargetType='MenuItem'>
    <Setter Property='Foreground' Value='TEXT'/>
    <Setter Property='Template'><Setter.Value>
      <ControlTemplate TargetType='MenuItem'>
        <Border x:Name='b' Background='Transparent' CornerRadius='5' Padding='10,6'>
          <DockPanel MinWidth='140'>
            <TextBlock x:Name='c' DockPanel.Dock='Right' Text='&#x2713;' Foreground='#D97757' FontWeight='Bold' Visibility='Hidden'/>
            <ContentPresenter ContentSource='Header'/>
          </DockPanel>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsHighlighted' Value='True'><Setter TargetName='b' Property='Background' Value='HOVER'/></Trigger>
          <Trigger Property='IsChecked' Value='True'><Setter TargetName='c' Property='Visibility' Value='Visible'/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value></Setter>
  </Style>
</ResourceDictionary>";
        xaml = xaml.Replace("CARD", Theme.Card.ToString()).Replace("EDGE", Theme.Edge.ToString())
                   .Replace("TEXT", Theme.Text.ToString()).Replace("HOVER", Theme.Hover.ToString());
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    void OpenMenu()
    {
        popup.IsOpen = false;
        var menu = new ContextMenu
        {
            PlacementTarget = root, Placement = PlacementMode.Top, VerticalOffset = -4,
            FontFamily = FontFamily, FontSize = 12, Resources = MenuStyle()
        };
        menu.Style = (Style)menu.Resources["menu"];
        var refresh = new MenuItem { Header = "Refresh" };
        refresh.Click += delegate { paused = false; Refresh(); };
        var login = new MenuItem { Header = "Start with Windows", IsChecked = StartsAtLogin };
        login.Click += delegate { StartsAtLogin = !StartsAtLogin; };
        var quit = new MenuItem { Header = "Quit" };
        quit.Click += delegate { Application.Current.Shutdown(); };
        menu.Items.Add(refresh);
        menu.Items.Add(login);
        menu.Items.Add(quit);
        Native.SetForegroundWindow(hwnd); // so that clicking elsewhere closes the menu
        menu.IsOpen = true;
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--install")) StartsAtLogin = true;
        if (args.Contains("--uninstall")) { StartsAtLogin = false; return; }
        bool first;
        using (new Mutex(true, @"Local\ClaudeUsageBar", out first))
        {
            if (!first) return;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            new Bar(args.Contains("--peek")).Show();
            app.Run();
        }
    }
}

// Small sunburst mark; breathes while refreshing.
class Spark : Canvas
{
    public Spark(double size)
    {
        Width = size; Height = size;
        Margin = new Thickness(0, 0, 10, 0);
        VerticalAlignment = VerticalAlignment.Center;
        double c = size / 2;
        for (int i = 0; i < 11; i++)
        {
            double a = i * 2 * Math.PI / 11 - Math.PI / 2;
            double len = c * (i % 2 == 0 ? 0.94 : 0.80);
            Children.Add(new Line
            {
                X1 = c + Math.Cos(a) * c * 0.12, Y1 = c + Math.Sin(a) * c * 0.12,
                X2 = c + Math.Cos(a) * len, Y2 = c + Math.Sin(a) * len,
                Stroke = Theme.Clay, StrokeThickness = size * 0.095,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            });
        }
    }

    public void Pulse(bool on)
    {
        BeginAnimation(OpacityProperty, !on ? null : new DoubleAnimation(1, 0.4, TimeSpan.FromMilliseconds(650))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate void WinEventProc(IntPtr h, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc cb, uint pid, uint tid, uint flags);
}
