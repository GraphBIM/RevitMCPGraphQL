using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using FormattedText = System.Windows.Media.FormattedText;
using Point = System.Windows.Point;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPGraphQL.Scripting;

namespace RevitMCPGraphQL.Ribbon;

public sealed class RibbonButtonConfig
{
    /// <summary>Unique button id (snake_case; by default the script name).</summary>
    public string Name { get; set; } = "";
    /// <summary>Absolute path of the .cs file; read at every click so edits apply immediately.</summary>
    public string ScriptPath { get; set; } = "";
    public string? Label { get; set; }
    public string? Tooltip { get; set; }
    public string Panel { get; set; } = "Scripts";
    /// <summary>JSON object passed to the script as args.</summary>
    public string? ArgsJson { get; set; }
    /// <summary>Optional PNG/ICO; default: generated letter icon.</summary>
    public string? IconPath { get; set; }
}

public sealed class RibbonConfig
{
    public string Tab { get; set; } = "MCP Scripts";
    public List<RibbonButtonConfig> Buttons { get; set; } = new();
}

/// <summary>Partial update of a button: null = keep the current value.</summary>
public sealed class RibbonButtonUpdate
{
    public string Name { get; set; } = "";
    public string? ScriptPath { get; set; }
    public string? Label { get; set; }
    public string? Tooltip { get; set; }
    public string? Panel { get; set; }
    /// <summary>"{}" clears the args.</summary>
    public string? ArgsJson { get; set; }
    /// <summary>"" goes back to the letter icon.</summary>
    public string? IconPath { get; set; }
}

/// <summary>
/// Ribbon buttons that run saved scripts, managed live (no Revit restart):
/// add / update (script, label, args, icon, panel) / remove / clear / reload from ribbon.json.
/// Persisted in Documents\RevitMCPGraphQL\ribbon.json and rebuilt at startup.
/// Revit cannot delete ribbon items: removed buttons are hidden (and empty panels / the tab too); they are gone after a restart.
/// Revit needs one command class per button: <see cref="ScriptSlotCommand"/> subclasses are mapped to buttons at runtime.
/// All members must run on the Revit UI thread.
/// </summary>
public static class ScriptRibbon
{
    public const int SlotCount = 50;
    private static readonly object Sync = new();
    /// <summary>Every button created in this session, key "panel|name" (hidden ones are reused).</summary>
    private static readonly Dictionary<string, (PushButton Button, int Slot)> Created = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Button name -> key of the visible button.</summary>
    private static readonly Dictionary<string, string> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, RibbonPanel> Panels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string?[] SlotNames = new string?[SlotCount];
    private static readonly HashSet<string> CreatedTabs = new();
    private static RibbonConfig? _config;

    public static string ConfigPath => Path.Combine(ScriptLibrary.DataDirectory, "ribbon.json");

    public static RibbonConfig Config
    {
        get
        {
            lock (Sync)
            {
                if (_config != null) return _config;
                try
                {
                    _config = File.Exists(ConfigPath)
                        ? JsonConvert.DeserializeObject<RibbonConfig>(File.ReadAllText(ConfigPath)) ?? new RibbonConfig()
                        : new RibbonConfig();
                }
                catch
                {
                    _config = new RibbonConfig(); // a broken file must not break Revit startup
                }
                return _config;
            }
        }
    }

    private sealed class Host
    {
        public Host(Action<string> createTab, Func<string, string, RibbonPanel> createPanel, Func<string, List<RibbonPanel>> getPanels)
        {
            CreateTab = createTab;
            CreatePanel = createPanel;
            GetPanels = getPanels;
        }

        public Action<string> CreateTab { get; }
        public Func<string, string, RibbonPanel> CreatePanel { get; }
        public Func<string, List<RibbonPanel>> GetPanels { get; }
    }

    private static Host HostOf(UIApplication app) =>
        new(t => app.CreateRibbonTab(t), (t, p) => app.CreateRibbonPanel(t, p), t => app.GetRibbonPanels(t));

    /// <summary>Called from OnStartup: recreate the pinned buttons.</summary>
    public static void Startup(UIControlledApplication app)
    {
        var host = new Host(t => app.CreateRibbonTab(t), (t, p) => app.CreateRibbonPanel(t, p), t => app.GetRibbonPanels(t));
        lock (Sync)
        {
            foreach (var b in Config.Buttons.ToList())
            {
                try { AddOrUpdate(host, b); }
                catch { /* skip a broken entry */ }
            }
        }
    }

    /// <summary>Create a button, or update an existing one (only the fields given). Live, no restart.</summary>
    public static object Pin(UIApplication app, RibbonButtonUpdate u)
    {
        if (!ScriptLibrary.IsValidName(u.Name)) throw new ArgumentException("name must be snake_case (a-z, 0-9, _).");
        lock (Sync)
        {
            var existing = Find(u.Name);
            if (existing == null && string.IsNullOrWhiteSpace(u.ScriptPath))
                throw new ArgumentException($"Button '{u.Name}' does not exist: give the script to pin.");

            var scriptPath = u.ScriptPath ?? existing!.ScriptPath;
            if (!File.Exists(scriptPath)) throw new FileNotFoundException($"Script not found: {scriptPath}");
            var info = ScriptLibrary.Load(scriptPath);
            var scriptChanged = existing == null || !string.Equals(existing.ScriptPath, scriptPath, StringComparison.OrdinalIgnoreCase);

            if (u.ArgsJson != null && u.ArgsJson.Trim().Length > 0) JObject.Parse(u.ArgsJson); // validate
            var cfg = new RibbonButtonConfig
            {
                Name = u.Name,
                ScriptPath = scriptPath,
                Label = u.Label ?? (scriptChanged ? null : existing!.Label) ?? info.Label ?? ScriptLibrary.DefaultLabel(u.Name),
                Tooltip = u.Tooltip ?? (scriptChanged ? null : existing!.Tooltip) ?? info.Description,
                Panel = u.Panel ?? existing?.Panel ?? "Scripts",
                ArgsJson = u.ArgsJson == null ? existing?.ArgsJson : (u.ArgsJson.Trim() is "" or "{}" ? null : u.ArgsJson),
                IconPath = u.IconPath == null ? existing?.IconPath : (u.IconPath.Length == 0 ? null : u.IconPath)
            };
            if (string.IsNullOrWhiteSpace(cfg.Panel)) cfg.Panel = "Scripts";

            AddOrUpdate(HostOf(app), cfg);
            var index = Config.Buttons.FindIndex(b => Same(b.Name, cfg.Name));
            if (index >= 0) Config.Buttons[index] = cfg; else Config.Buttons.Add(cfg);
            Save();
            RefreshVisibility();
            return Describe(cfg);
        }
    }

    /// <summary>Remove a button (hidden now, gone after restart). Empty panels and the empty tab are hidden too.</summary>
    public static bool Unpin(string name)
    {
        lock (Sync)
        {
            Hide(name);
            var removed = Config.Buttons.RemoveAll(x => Same(x.Name, name)) > 0;
            if (removed) Save();
            RefreshVisibility();
            return removed;
        }
    }

    /// <summary>Remove every script button (the "MCP Scripts" tab disappears).</summary>
    public static int Clear()
    {
        lock (Sync)
        {
            var n = Config.Buttons.Count;
            foreach (var b in Config.Buttons.ToList()) Hide(b.Name);
            Config.Buttons.Clear();
            Save();
            RefreshVisibility();
            return n;
        }
    }

    /// <summary>Re-read ribbon.json (e.g. edited by hand) and make the ribbon match it.</summary>
    public static object Reload(UIApplication app)
    {
        lock (Sync)
        {
            _config = null;
            var wanted = new HashSet<string>(Config.Buttons.Select(b => b.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var name in Active.Keys.ToList())
                if (!wanted.Contains(name)) Hide(name);
            var errors = new List<string>();
            var host = HostOf(app);
            foreach (var b in Config.Buttons.ToList())
            {
                try { AddOrUpdate(host, b); }
                catch (Exception ex) { errors.Add($"{b.Name}: {ex.Message}"); }
            }
            RefreshVisibility();
            return new { configFile = ConfigPath, buttons = Config.Buttons.Select(Describe).ToList(), errors };
        }
    }

    public static List<object> List()
    {
        lock (Sync) return Config.Buttons.Select(Describe).ToList();
    }

    public static RibbonButtonConfig? Find(string name)
    {
        lock (Sync) return Config.Buttons.FirstOrDefault(b => Same(b.Name, name));
    }

    /// <summary>Run a button's script exactly like a click (current file content + pinned args), returning the result.</summary>
    public static CodeExecutionResult Run(UIApplication app, string name, bool dryRun)
    {
        var cfg = Find(name) ?? throw new ArgumentException($"No ribbon button '{name}'. Use list_ribbon_buttons.");
        var info = ScriptLibrary.Load(cfg.ScriptPath);
        var mode = ScriptRunner.ParseMode(info.Transaction);
        if (dryRun && mode == TransactionMode.Commit) mode = TransactionMode.Rollback;
        var args = string.IsNullOrWhiteSpace(cfg.ArgsJson) ? null : JObject.Parse(cfg.ArgsJson!);
        return ScriptRunner.RunCodeInContext(app, info.Code, args, mode, cfg.Label ?? cfg.Name);
    }

    internal static RibbonButtonConfig? ForSlot(int slot)
    {
        lock (Sync)
        {
            var name = slot >= 0 && slot < SlotCount ? SlotNames[slot] : null;
            return name == null ? null : Config.Buttons.FirstOrDefault(b => Same(b.Name, name));
        }
    }

    /// <summary>Open a script in the default editor for .cs files (Notepad if there is none).</summary>
    public static void OpenInEditor(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true }); }
    }

    // ---- internals ----

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static object Describe(RibbonButtonConfig b) => new
    {
        b.Name, b.Label, b.Panel, tab = Config.Tab, b.ScriptPath, b.ArgsJson, b.Tooltip, b.IconPath,
        live = Active.TryGetValue(b.Name, out var key) && Created[key].Button.Visible,
        scriptExists = File.Exists(b.ScriptPath)
    };

    private static void Hide(string name)
    {
        if (Active.TryGetValue(name, out var key))
        {
            Created[key].Button.Visible = false;
            Active.Remove(name);
        }
    }

    private static void AddOrUpdate(Host host, RibbonButtonConfig cfg)
    {
        cfg.Label ??= ScriptLibrary.DefaultLabel(cfg.Name);
        var tooltip = (cfg.Tooltip ?? "").Trim() + $"\n\nScript: {cfg.ScriptPath}\nCtrl+click: edit the script (changes apply at the next click).";
        var key = cfg.Panel + "|" + cfg.Name;

        // moved to another panel: hide the old button
        if (Active.TryGetValue(cfg.Name, out var oldKey) && !Same(oldKey, key)) Hide(cfg.Name);

        if (!Created.TryGetValue(key, out var entry))
        {
            var slot = Array.FindIndex(SlotNames, n => n == null);
            if (slot < 0) throw new InvalidOperationException($"All {SlotCount} ribbon slots are used in this session. Restart Revit to free them.");

            var tab = Config.Tab;
            if (!CreatedTabs.Contains(tab))
            {
                try { host.CreateTab(tab); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { /* already exists */ }
                CreatedTabs.Add(tab);
            }
            if (!Panels.TryGetValue(cfg.Panel, out var panel))
            {
                panel = host.GetPanels(tab).FirstOrDefault(p => p.Name == cfg.Panel) ?? host.CreatePanel(tab, cfg.Panel);
                Panels[cfg.Panel] = panel;
            }
            var data = new PushButtonData("mcp_" + cfg.Name, cfg.Label, typeof(ScriptRibbon).Assembly.Location,
                $"{typeof(ScriptSlotCommand).Namespace}.ScriptSlot{slot:00}");
            entry = ((PushButton)panel.AddItem(data), slot);
            Created[key] = entry;
        }

        SlotNames[entry.Slot] = cfg.Name;
        entry.Button.ItemText = cfg.Label;
        entry.Button.ToolTip = tooltip;
        entry.Button.Visible = true;
        entry.Button.Enabled = true;
        SetIcons(entry.Button, cfg);
        Active[cfg.Name] = key;
        if (Panels.TryGetValue(cfg.Panel, out var p) && !p.Visible) p.Visible = true;
    }

    /// <summary>Hide panels without visible buttons, and the tab when nothing is pinned.</summary>
    private static void RefreshVisibility()
    {
        foreach (var kv in Panels)
        {
            var any = Active.Values.Any(k => k.StartsWith(kv.Key + "|", StringComparison.OrdinalIgnoreCase));
            if (kv.Value.Visible != any) kv.Value.Visible = any;
        }
        SetTabVisible(Config.Tab, Active.Count > 0);
    }

    /// <summary>The Revit API cannot hide a tab: use AdWindows (Revit's ribbon library) by reflection.</summary>
    private static void SetTabVisible(string tabName, bool visible)
    {
        try
        {
            var adWindows = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "AdWindows");
            var ribbon = adWindows?.GetType("Autodesk.Windows.ComponentManager")?.GetProperty("Ribbon")?.GetValue(null);
            if (ribbon?.GetType().GetProperty("Tabs")?.GetValue(ribbon) is not IEnumerable tabs) return;
            foreach (var tab in tabs)
            {
                var t = tab.GetType();
                if (Same(t.GetProperty("Id")?.GetValue(tab) as string ?? "", tabName) || Same(t.GetProperty("Title")?.GetValue(tab) as string ?? "", tabName))
                    t.GetProperty("IsVisible")?.SetValue(tab, visible);
            }
        }
        catch
        {
            // cosmetic only
        }
    }

    private static void SetIcons(PushButton button, RibbonButtonConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.IconPath) && File.Exists(cfg.IconPath))
        {
            button.LargeImage = LoadImage(cfg.IconPath!, 32);
            button.Image = LoadImage(cfg.IconPath!, 16);
        }
        else
        {
            var initials = Initials(cfg.Label ?? cfg.Name);
            var color = ColorFor(cfg.Name);
            button.LargeImage = LetterIcon(32, initials, color);
            button.Image = LetterIcon(16, initials, color);
        }
    }

    private static void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, JsonConvert.SerializeObject(Config, Formatting.Indented));
    }

    // ---- icons ----

    internal static string Initials(string label)
    {
        var words = label.Split(new[] { ' ', '_', '-', '/', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var s = words.Length >= 2 ? $"{words[0][0]}{words[1][0]}" : label.Length >= 2 ? label.Substring(0, 2) : label;
        return s.ToUpperInvariant();
    }

    internal static Color ColorFor(string name)
    {
        Color[] palette =
        {
            Color.FromRgb(0x1F, 0x6F, 0xB5), Color.FromRgb(0x2E, 0x8B, 0x57), Color.FromRgb(0xC0, 0x5A, 0x1F),
            Color.FromRgb(0x7B, 0x3F, 0xA0), Color.FromRgb(0xB0, 0x2E, 0x4A), Color.FromRgb(0x1D, 0x82, 0x86)
        };
        var h = 0;
        foreach (var c in name) h = unchecked(h * 31 + c);
        return palette[(h & 0x7fffffff) % palette.Length];
    }

    internal static BitmapSource LetterIcon(int size, string text, Color color)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var radius = size / 5.0;
            dc.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(0, 0, size, size), radius, radius);
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                size * (text.Length > 1 ? 0.42 : 0.6), Brushes.White, 1.0);
            dc.DrawText(ft, new Point((size - ft.Width) / 2, (size - ft.Height) / 2));
        }
        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    private static BitmapSource LoadImage(string path, int size)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.UriSource = new Uri(path);
        img.CacheOption = BitmapCacheOption.OnLoad; // do not lock the file
        img.DecodePixelWidth = size;
        img.EndInit();
        img.Freeze();
        return img;
    }
}
