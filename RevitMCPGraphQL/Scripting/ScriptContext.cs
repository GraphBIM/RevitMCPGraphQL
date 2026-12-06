using System.Globalization;
using System.Text;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;

namespace RevitMCPGraphQL.Scripting;

/// <summary>
/// Everything a script / external DLL method receives. In C# snippets the members are also exposed as
/// plain variables: <c>uiapp, app, uidoc, doc, args, ctx</c> and the helper <c>Log(...)</c>.
/// </summary>
public sealed class ScriptContext
{
    private readonly StringBuilder _log = new();

    public ScriptContext(UIApplication uiApp, JObject? args)
    {
        UIApp = uiApp;
        UIDoc = uiApp.ActiveUIDocument;
        Doc = UIDoc?.Document;
        Args = args ?? new JObject();
    }

    public UIApplication UIApp { get; }
    public Autodesk.Revit.ApplicationServices.Application App => UIApp.Application;
    public UIDocument? UIDoc { get; }
    public Document? Doc { get; }

    /// <summary>Arguments passed by the caller (JSON object).</summary>
    public JObject Args { get; }

    /// <summary>Text written with <see cref="Log"/> or Console.WriteLine during the run.</summary>
    public string Output => _log.ToString();

    public void Log(object? value)
    {
        _log.AppendLine(value switch
        {
            null => "null",
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        });
    }

    internal void AppendRaw(string text) => _log.Append(text);

    /// <summary>Typed argument with default: <c>ctx.Arg("offset", 1.0)</c>.</summary>
    public T Arg<T>(string name, T defaultValue = default!)
    {
        if (!Args.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out var token) || token.Type == JTokenType.Null)
            return defaultValue;
        try { return token.ToObject<T>()!; }
        catch { return defaultValue; }
    }

    public bool HasArg(string name) => Args.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out _);

    /// <summary>Document required: throws a clear error if no project is open.</summary>
    public Document RequireDoc() => Doc ?? throw new InvalidOperationException("No active Revit document. Open a project first.");
}
