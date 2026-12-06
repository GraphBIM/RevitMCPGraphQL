using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace RevitMCPGraphQL.Scripting;

internal sealed class CompileResult
{
    public byte[]? Image { get; init; }
    public byte[]? Pdb { get; init; }
    public List<string> Errors { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public bool Success => Image != null;
}

/// <summary>
/// Compiles C# source with Roslyn against the assemblies loaded in Revit.
/// Two input styles:
///  1. Snippet (no type declarations): a method body. Variables available: uiapp, app, uidoc, doc, args, ctx, Log(...).
///     'return' a value to send it back (optional).
///  2. Full source: one or more classes; the entry point is a method named Execute / Run / Main whose parameters
///     are bound by type (ScriptContext, UIApplication, UIDocument, Document, Application) or by name from args.
/// </summary>
internal static class ScriptCompiler
{
    public const string ScriptTypeName = "RevitMcpScript";
    public const string ScriptMethodName = "Execute";

    internal static readonly string[] DefaultUsings =
    {
        "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Text", "System.Globalization",
        "Autodesk.Revit.DB", "Autodesk.Revit.DB.Architecture", "Autodesk.Revit.DB.Structure", "Autodesk.Revit.DB.Mechanical",
        "Autodesk.Revit.DB.Plumbing", "Autodesk.Revit.DB.Electrical", "Autodesk.Revit.UI", "Autodesk.Revit.UI.Selection",
        "Newtonsoft.Json", "Newtonsoft.Json.Linq", "RevitMCPGraphQL.Scripting"
    };

    private static readonly Regex TypeDeclaration = new(
        @"^\s*(?:(?:public|internal|static|sealed|abstract|partial|file)\s+)*(?:class|struct|record|interface|enum)\s+\w+",
        RegexOptions.Multiline | RegexOptions.Compiled);

    internal static readonly Regex UsingDirective = new(
        @"^\s*using\s+(?:static\s+)?[\w.]+(?:\s*=\s*[\w.<>, ]+)?\s*;\s*$", RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, CompileResult> Cache = new();
    private static List<MetadataReference>? _references;
    private static int _referencesAssemblyCount;
    private static readonly object RefLock = new();

    public static bool IsSnippet(string code) => !TypeDeclaration.IsMatch(code);

    public static CompileResult Compile(string code)
    {
        // Same code => same assembly: skip recompiling (saved scripts are run repeatedly).
        var key = Hash(code);
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var source = IsSnippet(code) ? WrapSnippet(code) : WrapFull(code);
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8),
            new CSharpParseOptions(LanguageVersion.Latest), path: "script.cs");

        var compilation = CSharpCompilation.Create(
            "RevitMcpScript_" + key.Substring(0, 12) + "_" + Guid.NewGuid().ToString("N").Substring(0, 6),
            new[] { tree },
            GetReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug,
                nullableContextOptions: NullableContextOptions.Disable,
                allowUnsafe: true,
                concurrentBuild: false)
                .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
                {
                    // binding-redirect noise between Revit's and the runtime's assembly versions
                    ["CS1701"] = ReportDiagnostic.Suppress,
                    ["CS1702"] = ReportDiagnostic.Suppress,
                }));

        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));

        var result = new CompileResult
        {
            Image = emit.Success ? pe.ToArray() : null,
            Pdb = emit.Success ? pdb.ToArray() : null,
            Errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                .OrderBy(d => d.Location.GetMappedLineSpan().StartLinePosition.Line).Select(Format).Take(30).ToList(),
            Warnings = emit.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Warning && d.Id is not ("CS0105" or "CS0162" or "CS1998" or "CS8321"))
                .Select(Format).Take(10).ToList()
        };
        if (result.Success)
        {
            if (Cache.Count > 200) Cache.Clear();
            Cache[key] = result;
        }
        return result;
    }

    /// <summary>
    /// Compile several files into one normal (non-script) assembly, e.g. a generated add-in.
    /// The host assembly (RevitMCPGraphQL) is not referenced: the result must not depend on it.
    /// </summary>
    internal static CompileResult CompileFiles(string assemblyName, IEnumerable<(string Path, string Source)> files)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = files.Select(f => CSharpSyntaxTree.ParseText(SourceText.From(f.Source, Encoding.UTF8), parse, path: f.Path)).ToList();
        var hostName = typeof(ScriptCompiler).Assembly.GetName().Name;
        // also skip an older build of the same add-in that may be loaded in this Revit session
        var references = GetReferences().Where(r =>
        {
            var n = System.IO.Path.GetFileNameWithoutExtension(r.Display);
            return !string.Equals(n, hostName, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(n, assemblyName, StringComparison.OrdinalIgnoreCase);
        }).ToList();
        // Add-ins build ribbon icons with WPF: reference it even if not loaded yet in this process.
        var present = new HashSet<string>(references.Select(r => System.IO.Path.GetFileNameWithoutExtension(r.Display) ?? ""),
            StringComparer.OrdinalIgnoreCase);
        foreach (var wpf in new[]
                 {
                     typeof(System.Windows.Media.DrawingVisual).Assembly, // PresentationCore
                     typeof(System.Windows.Rect).Assembly,                // WindowsBase
                     typeof(System.Windows.Window).Assembly,              // PresentationFramework
                     typeof(System.Xaml.XamlReader).Assembly              // System.Xaml
                 })
        {
            if (!string.IsNullOrEmpty(wpf.Location) && present.Add(wpf.GetName().Name!))
                references.Add(MetadataReference.CreateFromFile(wpf.Location));
        }
        var compilation = CSharpCompilation.Create(assemblyName, trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release,
                    nullableContextOptions: NullableContextOptions.Disable,
                    allowUnsafe: true)
                .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
                {
                    ["CS1701"] = ReportDiagnostic.Suppress,
                    ["CS1702"] = ReportDiagnostic.Suppress,
                }));

        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        string FormatWithFile(Diagnostic d)
        {
            var span = d.Location.GetMappedLineSpan();
            var where = d.Location.IsInSource ? $"{span.Path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): " : "";
            return $"{where}{d.Id} {d.GetMessage()}";
        }
        return new CompileResult
        {
            Image = emit.Success ? pe.ToArray() : null,
            Pdb = emit.Success ? pdb.ToArray() : null,
            Errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(FormatWithFile).Take(30).ToList(),
            Warnings = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning && d.Id is not ("CS0105" or "CS0162" or "CS1998" or "CS8321"))
                .Select(FormatWithFile).Take(10).ToList()
        };
    }

    private static string WrapSnippet(string code)
    {
        // Move leading 'using X;' lines to the file header, keep line numbers stable.
        var lines = code.Replace("\r\n", "\n").Split('\n');
        var extraUsings = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (UsingDirective.IsMatch(lines[i]))
            {
                extraUsings.Add(lines[i].Trim());
                lines[i] = string.Empty;
            }
        }

        var sb = new StringBuilder();
        foreach (var u in DefaultUsings) sb.Append("using ").Append(u).AppendLine(";");
        foreach (var u in extraUsings) sb.AppendLine(u);
        sb.AppendLine($"public static class {ScriptTypeName} {{");
        sb.AppendLine($"  public static object {ScriptMethodName}(RevitMCPGraphQL.Scripting.ScriptContext ctx) {{");
        sb.AppendLine("    var uiapp = ctx.UIApp; var app = ctx.App; var uidoc = ctx.UIDoc; var doc = ctx.Doc; var args = ctx.Args;");
        sb.AppendLine("    void Log(object value) => ctx.Log(value);");
        sb.AppendLine("#line 1 \"script.cs\"");
        sb.AppendLine(string.Join("\n", lines));
        sb.AppendLine("#line default");
        sb.AppendLine("    return null;");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string WrapFull(string code)
    {
        var sb = new StringBuilder();
        // default usings first: duplicates in user code only produce (suppressed) warnings
        var userUsings = new HashSet<string>(code.Split('\n').Where(l => UsingDirective.IsMatch(l)).Select(l => l.Trim()));
        foreach (var u in DefaultUsings)
        {
            var line = $"using {u};";
            if (!userUsings.Contains(line)) sb.AppendLine(line);
        }
        sb.AppendLine("#line 1 \"script.cs\"");
        sb.Append(code);
        return sb.ToString();
    }

    private static string Format(Diagnostic d)
    {
        var span = d.Location.GetMappedLineSpan();
        var pos = d.Location.IsInSource ? $"line {span.StartLinePosition.Line + 1}, col {span.StartLinePosition.Character + 1}: " : string.Empty;
        return $"{pos}{d.Id} {d.GetMessage()}";
    }

    private static List<MetadataReference> GetReferences()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        lock (RefLock)
        {
            // Rebuild only when new assemblies were loaded into Revit.
            if (_references != null && _referencesAssemblyCount == assemblies.Length) return _references;

            var byName = new Dictionary<string, (Version Version, string Path)>(StringComparer.OrdinalIgnoreCase);

            void Add(string? path, Version? version = null)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                string name;
                try
                {
                    var an = AssemblyName.GetAssemblyName(path);
                    name = an.Name!;
                    version ??= an.Version;
                }
                catch { return; } // native dll
                version ??= new Version(0, 0);
                if (name.StartsWith("RevitMcpScript_", StringComparison.Ordinal)) return;
                if (!byName.TryGetValue(name, out var existing) || existing.Version < version)
                    byName[name] = (version, path!);
            }

#if NET
            // Framework reference assemblies (System.Runtime, ...)
            if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
                foreach (var p in tpa.Split(Path.PathSeparator)) Add(p);
#endif
            foreach (var a in assemblies)
            {
                if (a.IsDynamic) continue;
                string? location;
                try { location = a.Location; } catch { continue; }
                Add(location, a.GetName().Version);
            }

            // Revit API assemblies (metadata only), even if not loaded yet in this context.
            var revitApi = typeof(Element).Assembly.Location;
            if (!string.IsNullOrEmpty(revitApi))
            {
                var revitDir = Path.GetDirectoryName(revitApi)!;
                Add(Path.Combine(revitDir, "RevitAPIUI.dll"));
                Add(Path.Combine(revitDir, "AdWindows.dll"));
            }

            // Extra libraries for scripts: REVIT_MCP_SCRIPT_REFERENCES="C:\libs\a.dll;C:\libs\b.dll"
            var extra = Environment.GetEnvironmentVariable("REVIT_MCP_SCRIPT_REFERENCES");
            if (!string.IsNullOrWhiteSpace(extra))
                foreach (var p in extra!.Split(';')) Add(p.Trim());

            _references = byName.Values.Select(v => (MetadataReference)MetadataReference.CreateFromFile(v.Path)).ToList();
            _referencesAssemblyCount = assemblies.Length;
            return _references;
        }
    }

    private static string Hash(string s)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "");
    }
}
