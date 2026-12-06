using System.IO;
using System.Text.RegularExpressions;

namespace RevitMCPGraphQL.Scripting;

/// <summary>Header of a script file: <c>// @description</c>, <c>// @transaction</c>, <c>// @param</c>, <c>// @label</c>.</summary>
public sealed class ScriptInfo
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public string Transaction { get; set; } = "commit";
    public string? Label { get; set; }
    public List<string> Params { get; set; } = new();
    public string Code { get; set; } = "";
}

/// <summary>
/// Per-user storage shared by every MCP client and Revit version:
/// Documents\RevitMCPGraphQL\scripts (script library), ribbon.json (pinned buttons), packages\ (generated add-in sources).
/// Not %APPDATA%: MCP hosts installed as MSIX packages (Claude Desktop) have their AppData writes redirected
/// to a private folder that Revit and Explorer cannot see. Documents is not virtualized. Override: REVIT_MCP_DATA_DIR.
/// </summary>
public static class ScriptLibrary
{
    public static string DataDirectory =>
        Environment.GetEnvironmentVariable("REVIT_MCP_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RevitMCPGraphQL");

    public static string UserScriptsDirectory =>
        Environment.GetEnvironmentVariable("REVIT_MCP_SCRIPTS_DIR") is { Length: > 0 } custom
            ? custom
            : System.IO.Path.Combine(DataDirectory, "scripts");

    private static readonly Regex NameRegex = new("^[a-z][a-z0-9_]{1,48}$", RegexOptions.Compiled);

    public static bool IsValidName(string? name) => name != null && NameRegex.IsMatch(name);

    public static ScriptInfo Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Script not found: {path}");
        var info = Parse(File.ReadAllText(path));
        info.Path = path;
        info.Name = System.IO.Path.GetFileNameWithoutExtension(path);
        return info;
    }

    public static ScriptInfo Parse(string code)
    {
        var info = new ScriptInfo { Code = code };
        foreach (var raw in code.Replace("\r\n", "\n").Split('\n'))
        {
            var t = raw.Trim();
            if (!t.StartsWith("//", StringComparison.Ordinal))
            {
                if (t.Length > 0) break; // header ends at the first code line
                continue;
            }
            t = t.Substring(2).Trim();
            if (TryTag(t, "@description", out var v)) info.Description = (info.Description + " " + v).Trim();
            else if (TryTag(t, "@transaction", out v)) info.Transaction = v.Length > 0 ? v : "commit";
            else if (TryTag(t, "@label", out v)) info.Label = v;
            else if (TryTag(t, "@param", out v)) info.Params.Add(v);
        }
        return info;
    }

    /// <summary>"walls_by_type" -> "Walls By Type"</summary>
    public static string DefaultLabel(string name) =>
        string.Join(" ", name.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1)));

    private static bool TryTag(string line, string tag, out string value)
    {
        value = string.Empty;
        if (!line.StartsWith(tag, StringComparison.Ordinal)) return false;
        value = line.Substring(tag.Length).Trim();
        return true;
    }
}
