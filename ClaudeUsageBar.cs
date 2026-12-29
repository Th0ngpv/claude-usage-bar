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
[assembly: System.Reflection.AssemblyVersion("1.4.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.4.0")]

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

    public static DateTime? ParseReset(string s) { return ParseReset(s, DateTime.Now); }

    public static DateTime? ParseReset(string s, DateTime now)
    {
        DateTime t;
        var c = CultureInfo.InvariantCulture;
        if (DateTime.TryParseExact(s, new[] { "MMM d, h:mmtt", "MMM d, htt" }, c, DateTimeStyles.None, out t))
            {
            t = new DateTime(now.Year, t.Month, t.Day, t.Hour, t.Minute, 0);
            return t < now.AddDays(-30) ? t.AddYears(1) : t;
        }
        if (DateTime.TryParseExact(s, new[] { "h:mmtt", "htt" }, c, DateTimeStyles.None, out t))
            {
            t = now.Date + t.TimeOfDay;
            return t < now ? t.AddDays(1) : t;
        }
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

// ---------------------------------------------------------------- projects

struct Use // one Claude reply
{
    public DateTime Time;
    public string Project; // log folder, one per folder Claude Code was opened in
    public double Weight;  // cost at API prices, in millionths of a dollar
    public double Tokens;  // all kinds, including re-reading a cached conversation
}

class Stop // a chat cut off by a usage limit and not continued since
{
    public string Folder;
    public DateTime Time, ResetAt;
}

class Activity
{
    public List<Use> Uses = new List<Use>(); // oldest first
    public Dictionary<string, string> Names = new Dictionary<string, string>();
    public List<Stop> Stops = new List<Stop>();
}

// Reads token counts, times and folder names from Claude Code's own logs on this PC.
// Each scan only reads what was added since the last one.
class TokenLog
{
    class LogFile { public long Offset; public Stop Stop; }

    static readonly TimeSpan Keep = TimeSpan.FromDays(8);
    readonly string root;
    readonly Dictionary<string, LogFile> files = new Dictionary<string, LogFile>();
    readonly Dictionary<string, Use> uses = new Dictionary<string, Use>(); // by message id: replies span several lines
    readonly Dictionary<string, string> names = new Dictionary<string, string>();
    readonly HashSet<string> exactNames = new HashSet<string>();
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

    public TokenLog(string projectsFolder) { root = projectsFolder; }

    public static string DefaultRoot()
    {
        string config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return Path.Combine(config, "projects");
    }

    public Activity Scan(DateTime now)
    {
        foreach (string dir in Try(() => Directory.GetDirectories(root)))
            ScanFolder(dir, Path.GetFileName(dir), true, now);
        foreach (string id in uses.Where(u => now - u.Value.Time > Keep).Select(u => u.Key).ToList()) uses.Remove(id);
        return new Activity
        {
            Uses = uses.Values.OrderBy(u => u.Time).ToList(),
            Names = new Dictionary<string, string>(names),
            Stops = files.Values.Where(f => f.Stop != null).Select(f => f.Stop).OrderBy(x => x.Time).ToList()
        };
    }

    static string[] Try(Func<string[]> list)
    {
        try { return list(); }
        catch (IOException) { return new string[0]; }
        catch (UnauthorizedAccessException) { return new string[0]; }
    }

    void ScanFolder(string dir, string project, bool top, DateTime now)
    {
        foreach (string file in Try(() => Directory.GetFiles(dir, "*.jsonl")))
            try { ReadNew(file, project, top, now); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        foreach (string sub in Try(() => Directory.GetDirectories(dir))) ScanFolder(sub, project, false, now);
    }

    void ReadNew(string file, string project, bool chat, DateTime now)
    {
        var info = new FileInfo(file);
        if (now - info.LastWriteTime > Keep) return;
        LogFile f;
        if (!files.TryGetValue(file, out f)) files[file] = f = new LogFile();
        if (info.Length < f.Offset) f.Offset = 0; // rewritten
        if (info.Length == f.Offset) return;

        using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
        {
            s.Seek(f.Offset, SeekOrigin.Begin);
            var line = new MemoryStream();
            var buffer = new byte[1 << 16];
            int n;
            while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                int from = 0, nl;
                while ((nl = Array.IndexOf(buffer, (byte)10, from, n - from)) >= 0)
                {
                    line.Write(buffer, from, nl - from);
                    f.Offset += line.Length + 1; // a half-written last line is left for next time
                    ReadLine(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), f, project, chat, now);
                    line.SetLength(0);
                    from = nl + 1;
                }
                line.Write(buffer, from, n - from);
            }
        }
    }

    void ReadLine(string line, LogFile f, string project, bool chat, DateTime now)
    {
        bool reply = line.Contains("\"type\":\"assistant\"");
        bool usage = reply && line.Contains("\"usage\"");
        bool limit = chat && reply && line.Contains("\"rate_limit\"");
        bool resumed = f.Stop != null && (reply || line.Contains("\"type\":\"user\""));
        if (!usage && !limit && !resumed) return;

        Dictionary<string, object> o;
        try { o = json.Deserialize<Dictionary<string, object>>(line); }
        catch (ArgumentException) { return; }
        catch (InvalidOperationException) { return; }
        if (o == null) return;
        string type = Str(o, "type"), cwd = Str(o, "cwd");
        DateTime time;
        if ((type != "assistant" && type != "user") ||
            !DateTime.TryParse(Str(o, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return;
        var message = Obj(o, "message");

        if (Str(o, "error") == "rate_limit")
        {
            Match m = Regex.Match(line, @"resets\s+([^(""]+?)\s*\(");
            DateTime? at = m.Success ? Usage.ParseReset(m.Groups[1].Value, time) : null;
            if (chat && at != null) f.Stop = new Stop { Folder = Leaf(cwd), Time = time, ResetAt = at.Value };
            return;
        }
        f.Stop = null;

        var u = message == null ? null : Obj(message, "usage");
        if (type != "assistant" || u == null || now - time > Keep) return;
        Name(project, cwd);
        string id = Str(message, "id");
        Use old;
        bool seen = uses.TryGetValue(id, out old); // resumed chats repeat earlier replies
        double w = Weight(Str(message, "model"), u);
        double tokens = Num(u, "input_tokens") + Num(u, "output_tokens")
            + Num(u, "cache_read_input_tokens") + Num(u, "cache_creation_input_tokens");
        uses[id] = new Use
        {
            Time = seen ? old.Time : time, Project = seen ? old.Project : project,
            Weight = seen ? Math.Max(w, old.Weight) : w, Tokens = seen ? Math.Max(tokens, old.Tokens) : tokens
        };
    }

    // Log folders are named after the path with symbols replaced, so match that to find the real name.
    void Name(string project, string cwd)
    {
        if (cwd == "" || exactNames.Contains(project)) return;
        bool exact = string.Equals(Regex.Replace(cwd, "[^A-Za-z0-9]", "-"), project, StringComparison.OrdinalIgnoreCase);
        if (exact) exactNames.Add(project);
        if (exact || !names.ContainsKey(project)) names[project] = Leaf(cwd);
    }

    static string Leaf(string path)
    {
        string leaf = path.TrimEnd('\\', '/').Split('\\', '/').Last();
        return leaf == "" ? path : leaf;
    }

    static string Str(Dictionary<string, object> o, string key)
    {
        object v;
        return o.TryGetValue(key, out v) ? v as string ?? "" : "";
    }

    static Dictionary<string, object> Obj(Dictionary<string, object> o, string key)
    {
        object v;
        return o.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
    }

    static double Num(Dictionary<string, object> o, string key)
    {
        object v;
        return o != null && o.TryGetValue(key, out v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : 0;
    }

    // Cost at API list prices (December 2026). Also stands in for how much each reply counts towards the limit.
    // Input $/M and the cache-read multiplier; output is 5x input, cache writes 1.25x (5 min) or 2x (1 hour).
    public static double Weight(string model, Dictionary<string, object> u)
    {
        double input = 5, read = 0.1; // older Opus
        if (model.Contains("haiku")) input = model.Contains("haiku-4") ? 1 : 0.1;
        else if (model.Contains("sonnet"))
        {
            input = model.Contains("sonnet-4") ? 3 : 2;
            if (model.Contains("5-5") || model.Contains("5-6")) read = 0.05;
        }
        else if (model.Contains("fable") || model.Contains("mythos"))
        {
            input = model.Contains("5-2") ? 8 : 10;
            if (model.Contains("5-1") || model.Contains("5-2")) read = 0.025;
        }
        else if (model.Contains("5-5") || model.Contains("5-6")) { input = 4; read = 0.05; }

        double write = Num(u, "cache_creation_input_tokens"), hour = Num(Obj(u, "cache_creation"), "ephemeral_1h_input_tokens");
        double prompt = Num(u, "input_tokens") + Num(u, "cache_read_input_tokens") + write;
        if (input == 0.1 && prompt > 100000) input = 0.5; // Haiku 5.5 costs more for long prompts
        if (Str(u, "speed") == "fast") input *= 2;
        return input * (Num(u, "input_tokens") + 5 * Num(u, "output_tokens") + read * Num(u, "cache_read_input_tokens")
            + 2 * hour + 1.25 * Math.Max(0, write - hour));
    }
}

// Usage at one moment, split by project. Parts add up to Percent; "" is anything not seen on this PC.
class Level
{
    public DateTime Time;
    public double Percent;
    public bool Estimated; // no reading here: shaped by the token logs instead
    public Dictionary<string, double> Parts;
}

static class Breakdown
{
    static readonly TimeSpan Gap = TimeSpan.FromMinutes(20);

    // Every rise between two readings is shared out by the tokens each project used in that time.
    public static List<Level> Build(Limit l, List<Sample> samples, List<Use> uses, DateTime now)
    {
        DateTime start = l.ResetAt.Value - Forecast.Window(l);
        var readings = samples.Where(x => x.Time > start && x.Time < now).ToList();
        readings.Add(new Sample { Time = now, Percent = l.Percent });

        var parts = new Dictionary<string, double>();
        var levels = new List<Level> { new Level { Time = start, Parts = new Dictionary<string, double>() } };
        var pending = new List<Use>(); // used, but the whole-number percentage hasn't moved yet
        int next = uses.FindIndex(u => u.Time > start);
        if (next < 0) next = uses.Count;
        DateTime from = start;
        double percent = 0;

        foreach (Sample x in readings)
        {
            bool gap = x.Time - from > Gap;
            int first = pending.Count;
            while (next < uses.Count && uses[next].Time <= x.Time) pending.Add(uses[next++]);
            double rise = x.Percent - percent, total = pending.Sum(u => u.Weight);

            if (rise < 0) // usage was set back
                foreach (string k in parts.Keys.ToList()) parts[k] *= percent > 0 ? x.Percent / percent : 0;
            else if (rise > 0 && total <= 0) Raise(parts, "", rise);
            else if (rise > 0)
            {
                double at = percent;
                for (int i = 0; i < pending.Count; i++)
                {
                    double step = rise * pending[i].Weight / total;
                    if (gap && i >= first) // flat until this reply, then up
                        levels.Add(Snapshot(pending[i].Time, at, true, parts));
                    Raise(parts, pending[i].Project, step);
                    at += step;
                    if (gap && i >= first) levels.Add(Snapshot(pending[i].Time, at, true, parts));
                }
            }
            if (rise != 0) pending.Clear();
            levels.Add(Snapshot(x.Time, x.Percent, gap, parts));
            percent = x.Percent;
            from = x.Time;
        }
        return levels;
    }

    static void Raise(Dictionary<string, double> parts, string key, double by)
    {
        double v;
        parts.TryGetValue(key, out v);
        parts[key] = v + by;
    }

    static Level Snapshot(DateTime t, double p, bool estimated, Dictionary<string, double> parts)
    {
        return new Level { Time = t, Percent = p, Estimated = estimated, Parts = new Dictionary<string, double>(parts) };
    }

    // The project using the most around a given time, or null.
    public static string Busiest(List<Use> uses, DateTime t, TimeSpan around)
    {
        return uses.Where(u => (u.Time - t).Duration() <= around).GroupBy(u => u.Project)
            .OrderByDescending(g => g.Sum(u => u.Weight)).Select(g => g.Key).FirstOrDefault();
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
    public static readonly Brush[] Projects = { Clay, B("#5B7FE0"), B("#1FA08A") }; // checked for color blindness, in this order
    public static Brush Other { get { return Light ? B("#B5B2A8") : B("#6E6C66"); } }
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
// Solid line: readings. Thin line: estimated, because the bar wasn't running. Dashed: forecast.
class Chart : Canvas
{
    const double Pad = 5;

    readonly Limit limit;
    readonly List<Level> levels = new List<Level>();
    readonly Estimate estimate;
    readonly DateTime start, end, now;
    readonly Line cross;
    readonly Ellipse probe;
    readonly Action<string, DateTime?> readout; // (null, null) restores the normal text

    // colors: projects to show as their own layer, bottom first. Null draws one plain area.
    public Chart(Limit l, List<Level> data, Dictionary<string, Brush> colors, Estimate e, DateTime at,
        double w, double h, Action<string, DateTime?> show)
    {
        limit = l; estimate = e; now = at; readout = show;
        Width = w; Height = h;
        Background = Brushes.Transparent; // the whole plot is the hover target
        end = l.ResetAt.Value;
        start = end - Forecast.Window(l);

        Rule(100, new DoubleCollection { 2, 3 });
        Rule(0, null);
        Thin(data);

        if (colors == null) Area(Theme.Clay, 0.14, x => 0, x => x.Percent);
        else
        {
            Func<Level, int, double> below = (x, n) => colors.Keys.Take(n).Sum(k => Part(x, k));
            int i = 0;
            foreach (var c in colors)
            {
                int n = i++;
                Area(c.Value, 0.75, x => below(x, n), x => below(x, n + 1));
            }
            Area(Theme.Other, 0.75, x => below(x, colors.Count), x => x.Percent);
            for (int n = 1; n <= colors.Count; n++) // thin gaps, so layers never rely on color alone
            {
                var edge = Stroke(Theme.Card, 1);
                foreach (Level x in levels) edge.Points.Add(new Point(X(x.Time), Y(below(x, n))));
                Children.Add(edge);
            }
        }

        Brush ink = colors == null ? Theme.Clay : Theme.Text;
        for (int i = 1; i < levels.Count; )
        {
            bool thin = levels[i].Estimated;
            var line = Stroke(ink, thin ? 1 : colors == null ? 2 : 1.5);
            if (thin) line.Opacity = 0.6;
            line.Points.Add(At(levels[i - 1]));
            while (i < levels.Count && levels[i].Estimated == thin) line.Points.Add(At(levels[i++]));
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
        Dot(ink, 8, X(now), Y(l.Percent));

        cross = new Line { Y1 = Y(100), Y2 = Y(0), Stroke = Theme.Muted, StrokeThickness = 1, Visibility = Visibility.Hidden };
        Children.Add(cross);
        probe = Dot(Theme.Text, 7, 0, 0);
        probe.Visibility = Visibility.Hidden;
        MouseMove += delegate(object o, MouseEventArgs a) { Probe(a.GetPosition(this).X); };
        MouseLeave += delegate { cross.Visibility = probe.Visibility = Visibility.Hidden; readout(null, null); };
    }

    double X(DateTime t) { return Pad + (Width - 2 * Pad) * (t - start).TotalSeconds / (end - start).TotalSeconds; }
    double Y(double p) { return Pad + (Height - 2 * Pad) * (1 - Math.Max(0, Math.Min(100, p)) / 100); }
    Point At(Level x) { return new Point(X(x.Time), Y(x.Percent)); }

    static double Part(Level x, string project)
    {
        double v;
        return x.Parts.TryGetValue(project, out v) ? v : 0;
    }

    // One point per pixel is plenty.
    void Thin(List<Level> data)
    {
        foreach (Level x in data)
        {
            int last = levels.Count - 1;
            if (last > 0 && levels[last].Estimated == x.Estimated && (int)X(levels[last].Time) == (int)X(x.Time)) levels[last] = x;
            else levels.Add(x);
        }
    }

    void Area(Brush fill, double opacity, Func<Level, double> bottom, Func<Level, double> top)
    {
        var area = new Polygon { Fill = fill, Opacity = opacity };
        foreach (Level x in levels) area.Points.Add(new Point(X(x.Time), Y(top(x))));
        foreach (Level x in Enumerable.Reverse(levels)) area.Points.Add(new Point(X(x.Time), Y(bottom(x))));
        Children.Add(area);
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

    // Crosshair: snaps to the nearest point, or follows the forecast past "now".
    public void Probe(double mouseX)
    {
        double f = Math.Max(0, Math.Min(1, (mouseX - Pad) / (Width - 2 * Pad)));
        DateTime t = start.AddSeconds((end - start).TotalSeconds * f);
        double p;
        string mark = "";
        bool past = t <= now || estimate == null;
        if (past)
        {
            Level near = levels.OrderBy(x => Math.Abs((x.Time - t).TotalSeconds)).First();
            t = near.Time; p = near.Percent;
            if (near.Estimated && near.Time < now) mark = "~";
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
        readout(when + " · " + mark + Math.Round(p).ToString(CultureInfo.InvariantCulture) + "%", past ? t : (DateTime?)null);
    }
}

// Menu choices, kept next to the history.
class Settings
{
    readonly string file;
    readonly HashSet<string> off = new HashSet<string>();

    public Settings(string path)
    {
        file = path;
        try { if (File.Exists(file)) off.UnionWith(File.ReadAllLines(file)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public bool this[string name]
    {
        get { return !off.Contains(name); }
        set
        {
            if (value) off.Remove(name); else off.Add(name);
            try { Directory.CreateDirectory(Path.GetDirectoryName(file)); File.WriteAllLines(file, off); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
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
    static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), AppName);
    readonly History history = new History(Path.Combine(DataFolder, "history.csv"), DateTime.Now);
    readonly Settings settings = new Settings(Path.Combine(DataFolder, "turned-off.txt"));
    readonly TokenLog log = new TokenLog(TokenLog.DefaultRoot());
    Activity activity = new Activity();
    readonly string[] slots = new string[Theme.Projects.Length]; // project shown in each color
    DateTime? resetDue;     // when to announce the next reset
    System.Windows.Forms.NotifyIcon toast;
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
            Activity seen = null;
            try { seen = log.Scan(DateTime.Now); }
            catch (Exception) { } // the logs are a bonus; usage still shows without them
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
                if (seen != null) activity = seen;
                AnnounceReset(DateTime.Now);
                spark.Pulse(false);
                Render(true);
            }));
        });
    }

    void Tick()
    {
        Dock();
        if (!paused && (DateTime.Now - lastTry >= Every || (resetDue <= DateTime.Now && lastTry < resetDue))) Refresh();
        if (Theme.ReadLight() != Theme.Light)
        {
            popup.IsOpen = false;
            Theme.Light = !Theme.Light;
            Build();
        }
    }

    // ------------------------------------------------------------ limit reset

    // Chats that hit a limit which has since reset, and that nobody has continued.
    public static List<Stop> Waiting(Activity a, DateTime now)
    {
        return a.Stops.Where(s => s.ResetAt <= now && now - s.ResetAt < TimeSpan.FromDays(1)).ToList();
    }

    public static string WaitingText(List<Stop> waiting)
    {
        var names = waiting.Select(s => s.Folder).Distinct().ToList();
        string list = string.Join(", ", names.Take(3)) + (names.Count > 3 ? " +" + (names.Count - 3) : "");
        return (waiting.Count == 1 ? "1 chat is" : waiting.Count + " chats are") + " waiting to continue: " + list;
    }

    // The next reset worth announcing: a chat was stopped by it, or the limit was used up.
    // A minute's grace lets chats that continue by themselves do so first.
    public static DateTime? NextReset(Activity a, List<Limit> limits, DateTime now)
    {
        var due = a.Stops.Select(s => s.ResetAt)
            .Concat((limits ?? new List<Limit>()).Where(l => l.Percent >= 100 && l.ResetAt != null).Select(l => l.ResetAt.Value))
            .Where(t => t > now).ToList();
        return due.Count == 0 ? (DateTime?)null : due.Min().AddSeconds(75);
    }

    void AnnounceReset(DateTime now)
    {
        if (resetDue != null && now >= resetDue)
        {
            resetDue = null;
            var waiting = Waiting(activity, now);
            if (settings["reset-notification"])
                Toast("Claude limit reset", waiting.Count > 0 ? WaitingText(waiting) : "You can use Claude again.");
        }
        if (resetDue == null) resetDue = NextReset(activity, limits, now);
    }

    // Windows notifications need a tray icon; it goes away once the message has been seen.
    void Toast(string title, string text)
    {
        CloseToast();
        using (var bmp = new System.Drawing.Bitmap(32, 32))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            using (var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(0xD9, 0x77, 0x57), 3))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                for (int i = 0; i < 11; i++)
                {
                    double a = i * 2 * Math.PI / 11 - Math.PI / 2;
                    g.DrawLine(pen, 16, 16, 16 + (float)Math.Cos(a) * 14, 16 + (float)Math.Sin(a) * 14);
                }
            }
            IntPtr icon = bmp.GetHicon();
            toast = new System.Windows.Forms.NotifyIcon
            {
                Icon = (System.Drawing.Icon)System.Drawing.Icon.FromHandle(icon).Clone(), Text = title, Visible = true
            };
            Native.DestroyIcon(icon);
        }
        toast.MouseClick += delegate { CloseToast(); };
        toast.BalloonTipClicked += delegate { CloseToast(); };
        toast.ShowBalloonTip(10000, title, text, System.Windows.Forms.ToolTipIcon.None);
    }

    void CloseToast()
    {
        if (toast == null) return;
        toast.Visible = false;
        toast.Dispose();
        toast = null;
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

    void OpenPopup() { closing.Stop(); CloseToast(); FillPopup(); popup.IsOpen = true; }

    void FillPopup()
    {
        var stack = new StackPanel { Width = 232 };
        stack.Children.Add(Label("Claude usage", 13, Theme.Text, FontWeights.SemiBold));
        var waiting = Waiting(activity, DateTime.Now);
        if (waiting.Count > 0)
        {
            var w = Label(WaitingText(waiting), 11, Theme.Text, FontWeights.Normal);
            w.TextWrapping = TextWrapping.Wrap;
            w.Margin = new Thickness(0, 6, 0, 0);
            stack.Children.Add(w);
        }
        var charts = BuildLevels(DateTime.Now);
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
                List<Level> levels;
                if (charts.TryGetValue(l, out levels))
                {
                    var colors = Colors(levels);
                    var legend = colors == null ? null : Legend(levels.Last(), colors);
                    var hint = Label("", 11, Theme.Muted, FontWeights.Normal);
                    string normal = pct.Text;
                    TimeSpan around = TimeSpan.FromSeconds(Forecast.Window(l).TotalSeconds / 40);
                    stack.Children.Add(new Chart(l, levels, colors, e, DateTime.Now, 242, 58, (text, at) =>
                    {
                        pct.Text = text ?? normal;
                        if (legend == null) return;
                        legend.Visibility = text == null ? Visibility.Visible : Visibility.Hidden;
                        string busy = at == null ? null : Breakdown.Busiest(activity.Uses, at.Value, around);
                        hint.Text = text == null ? "" : at == null ? "Forecast"
                            : busy == null ? "No Claude Code use on this PC then" : "Mostly " + Short(NameOf(busy), 28);
                    }) { Margin = new Thickness(-5, 0, -5, 0) });
                    stack.Children.Add(TimeAxis(l));
                    if (legend != null)
                    {
                        var g = new Grid { Margin = new Thickness(0, 5, 0, 0) };
                        hint.VerticalAlignment = VerticalAlignment.Top;
                        g.Children.Add(legend);
                        g.Children.Add(hint);
                        stack.Children.Add(g);
                    }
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
                    string cost = l.ResetAt == null || !settings["cost"] ? null
                        : CostLabel(activity.Uses.Where(u => u.Time > l.ResetAt.Value - Forecast.Window(l)));
                    if (cost != null)
                    {
                        var c = Label(cost, 11, Theme.Muted, FontWeights.Normal);
                        c.Margin = new Thickness(0, 2, 0, 0);
                        c.TextWrapping = TextWrapping.Wrap;
                        stack.Children.Add(c);
                    }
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

    Dictionary<Limit, List<Level>> BuildLevels(DateTime now)
    {
        var all = new Dictionary<Limit, List<Level>>();
        if (limits == null) return all;
        foreach (Limit l in limits.Where(x => x.ResetAt > now))
            all[l] = Breakdown.Build(l, history.Of(l), activity.Uses, now);

        // The projects that matter most in any graph get a color, and keep it while they stay on top.
        var rank = new Dictionary<string, double>();
        foreach (Level x in all.Values.Select(v => v.Last()))
            foreach (var part in x.Parts.Where(k => k.Key != "" && k.Value >= 0.5))
            {
                double best;
                rank.TryGetValue(part.Key, out best);
                rank[part.Key] = Math.Max(best, part.Value / x.Percent);
            }
        var top = rank.OrderByDescending(k => k.Value).Take(slots.Length).Select(k => k.Key).ToList();
        for (int i = 0; i < slots.Length; i++) if (!top.Contains(slots[i])) slots[i] = null;
        foreach (string p in top.Where(p => !slots.Contains(p))) slots[Array.IndexOf(slots, null)] = p;
        return all;
    }

    // Colors for the projects in one graph, or null to draw it plain.
    Dictionary<string, Brush> Colors(List<Level> levels)
    {
        if (!settings["projects"]) return null;
        var c = new Dictionary<string, Brush>();
        for (int i = 0; i < slots.Length; i++)
            if (slots[i] != null && levels.Any(x => x.Parts.ContainsKey(slots[i]))) c[slots[i]] = Theme.Projects[i];
        return c.Count == 0 ? null : c;
    }

    string NameOf(string project)
    {
        string n;
        return activity.Names.TryGetValue(project, out n) ? n : project;
    }

    static string Short(string s, int max) { return s.Length <= max ? s : s.Substring(0, max - 1) + "…"; }

    WrapPanel Legend(Level now, Dictionary<string, Brush> colors)
    {
        var panel = new WrapPanel();
        var rows = colors.Select(c => new { Name = Short(NameOf(c.Key), 16), Brush = c.Value, Value = now.Parts.ContainsKey(c.Key) ? now.Parts[c.Key] : 0 })
            .OrderByDescending(x => x.Value).ToList();
        rows.Add(new { Name = "Other", Brush = Theme.Other, Value = now.Percent - rows.Sum(x => x.Value) });
        foreach (var x in rows.Where(x => x.Value >= 0.5))
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 2) };
            item.Children.Add(new Border
            {
                Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = x.Brush,
                Margin = new Thickness(0, 1, 5, 0), VerticalAlignment = VerticalAlignment.Center
            });
            item.Children.Add(Label(x.Name + " " + Pct(x.Value), 11, Theme.Text, FontWeights.Normal));
            panel.Children.Add(item);
        }
        return panel;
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

    // What Claude Code used on this PC would cost through the API, or null if there is nothing to show.
    public static string CostLabel(IEnumerable<Use> uses)
    {
        double dollars = 0, tokens = 0;
        foreach (Use u in uses) { dollars += u.Weight / 1e6; tokens += u.Tokens; }
        if (tokens <= 0) return null;
        var c = CultureInfo.InvariantCulture;
        string money = dollars < 0.01 ? "under $0.01" : "≈ $" + dollars.ToString(dollars < 99.995 ? "0.00" : "#,0", c);
        string count = tokens < 1e3 ? tokens.ToString("0", c) : tokens < 999.5e3 ? (tokens / 1e3).ToString("0", c) + "K"
            : tokens < 9.95e6 ? (tokens / 1e6).ToString("0.0", c) + "M" : tokens < 999.5e6 ? (tokens / 1e6).ToString("0", c) + "M"
            : (tokens / 1e9).ToString("0.0", c) + "B";
        return money + " at API prices · " + count + " tokens";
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
          <DockPanel MinWidth='170'>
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

    MenuItem Toggle(string text, string setting)
    {
        var item = new MenuItem { Header = text, IsChecked = settings[setting] };
        item.Click += delegate { settings[setting] = !settings[setting]; };
        return item;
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
        var projects = Toggle("Show projects", "projects");
        var cost = Toggle("Show API cost", "cost");
        var notify = Toggle("Notify when limit resets", "reset-notification");
        var quit = new MenuItem { Header = "Quit" };
        quit.Click += delegate { CloseToast(); Application.Current.Shutdown(); };
        menu.Items.Add(refresh);
        menu.Items.Add(projects);
        menu.Items.Add(cost);
        menu.Items.Add(notify);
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
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc cb, uint pid, uint tid, uint flags);
}
