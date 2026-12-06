using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Newtonsoft.Json.Linq;

namespace RevitMCPGraphQL.Scripting;

public sealed class PackageRequest
{
    public string Name { get; set; } = "";
    public List<string> ScriptPaths { get; set; } = new();
    public string? TabName { get; set; }
    public string? PanelName { get; set; }
    /// <summary>Install into %APPDATA%\Autodesk\Revit\Addins\&lt;version&gt; (loaded at the next Revit start).</summary>
    public bool Install { get; set; } = true;
    /// <summary>Where the source project and portable build go. Default Documents\RevitMCPGraphQL\packages.</summary>
    public string? OutputDirectory { get; set; }
    /// <summary>Optional { "scriptName": { ...args } } baked into each button.</summary>
    public JObject? ArgsByScript { get; set; }
    public string? Description { get; set; }
}

/// <summary>
/// Turns saved scripts into a standalone Revit add-in (own ribbon tab + one button per script), compiled with Roslyn.
/// The result does not depend on the MCP add-in: it can be shared with users who have neither MCP nor AI.
/// Output: a source project (open/extend it in an IDE), a portable build (copy to any Addins folder) and, optionally,
/// an installed copy for this Revit version.
/// </summary>
internal static class AddinPackager
{
    private static readonly Regex AddinName = new("^[A-Za-z][A-Za-z0-9_]{1,40}$", RegexOptions.Compiled);
    private static readonly string[] Reserved = { "RevitMCPGraphQL", "RevitAPI", "RevitAPIUI", "System", "Autodesk", "Microsoft", "Newtonsoft" };

    public static object Package(PackageRequest req, string revitVersion)
    {
        if (!AddinName.IsMatch(req.Name) || Reserved.Any(r => req.Name.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("name must be a C# identifier (letters, digits, _; e.g. 'QuantityTools'), not starting with Revit/System/Autodesk/Microsoft.");
        if (req.ScriptPaths.Count == 0) throw new ArgumentException("scripts is empty.");

        var ns = req.Name;
        var tab = string.IsNullOrWhiteSpace(req.TabName) ? req.Name : req.TabName!;
        var panel = string.IsNullOrWhiteSpace(req.PanelName) ? "Tools" : req.PanelName!;
        var scripts = req.ScriptPaths.Select(ScriptLibrary.Load).ToList();
        var dup = scripts.GroupBy(s => s.Name).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) throw new ArgumentException($"Script '{dup.Key}' is listed twice.");

        // ---- generate sources ----
        var files = new List<(string Path, string Source)>
        {
            ("Runtime.cs", ReadTemplate("PackageRuntime.template").Replace("__NS__", ns))
        };
        var buttons = new List<(ScriptInfo Script, string EntryType, string Method, string Mode, string? Args)>();
        foreach (var s in scripts)
        {
            var (source, entryType, method) = ScriptCompiler.IsSnippet(s.Code) ? WrapSnippet(ns, s) : WrapClass(ns, s);
            files.Add(($"Scripts/{s.Name}.cs", source));
            var mode = ScriptRunner.ParseMode(s.Transaction) switch
            {
                TransactionMode.None => "none",
                TransactionMode.Rollback => "rollback",
                _ => "commit"
            };
            var args = req.ArgsByScript?[s.Name] is JObject a ? a.ToString(Newtonsoft.Json.Formatting.None) : null;
            buttons.Add((s, entryType, method, mode, args));
        }
        files.Add(("App.cs", GenerateApp(ns, tab, panel, buttons)));

        // ---- compile ----
        var compiled = ScriptCompiler.CompileFiles(ns, files);
        if (!compiled.Success)
            throw new InvalidOperationException("The add-in does not compile (paths refer to the generated project / script lines):\n" +
                                                string.Join("\n", compiled.Errors));

        // ---- write source project + portable build ----
        var root = Path.GetFullPath(Path.Combine(req.OutputDirectory ?? Path.Combine(ScriptLibrary.DataDirectory, "packages"), req.Name));
        var src = Path.Combine(root, "src");
        if (Directory.Exists(src)) Directory.Delete(src, recursive: true);
        foreach (var (path, source) in files) Write(Path.Combine(src, path), source);
        foreach (var s in scripts) File.Copy(s.Path, Path.Combine(src, "Scripts", s.Name + ".original.cs.txt"), overwrite: true);
        Write(Path.Combine(src, req.Name + ".csproj"), GenerateProject(req.Name));
        Write(Path.Combine(src, req.Name + ".addin"), Manifest(req, ns, $"{req.Name}\\{req.Name}.dll"));
        Write(Path.Combine(root, "README.md"), Readme(req, revitVersion, buttons.Select(b => b.Script.Name)));

        var portable = Path.Combine(root, "bin");
        WriteBuild(Path.Combine(portable, req.Name), req.Name, compiled, out _);
        Write(Path.Combine(portable, req.Name + ".addin"), Manifest(req, ns, $"{req.Name}\\{req.Name}.dll"));

        // ---- install for this Revit version ----
        string? installedManifest = null, installedDll = null;
        if (req.Install)
        {
            var addins = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Autodesk", "Revit", "Addins", revitVersion);
            // a new folder per build: the DLL of a previous build may be loaded (locked) in this Revit session
            var buildDir = Path.Combine(addins, req.Name, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            WriteBuild(buildDir, req.Name, compiled, out installedDll);
            installedManifest = Path.Combine(addins, req.Name + ".addin");
            Write(installedManifest, Manifest(req, ns, installedDll));
            CleanOldBuilds(Path.Combine(addins, req.Name), buildDir);
        }

        var loaded = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == req.Name);
        return new
        {
            name = req.Name,
            revitVersion,
            tab,
            panel,
            buttons = buttons.Select(b => new { script = b.Script.Name, label = b.Script.Label ?? ScriptLibrary.DefaultLabel(b.Script.Name), transaction = b.Mode }),
            sourceProject = src,
            portableBuild = portable,
            installedManifest,
            installedDll,
            warnings = compiled.Warnings,
            next = req.Install
                ? (loaded ? "An older build of this add-in is loaded: restart Revit to use the new one."
                          : "Restart Revit: the new tab '" + tab + "' appears on the ribbon.")
                  + " To share it: copy the content of '" + portable + "' into %APPDATA%\\Autodesk\\Revit\\Addins\\" + revitVersion + " on the other computer."
                : "Copy the content of '" + portable + "' into %APPDATA%\\Autodesk\\Revit\\Addins\\" + revitVersion + " and restart Revit."
        };
    }

    // ---- generation ----

    private static (string Source, string EntryType, string Method) WrapSnippet(string ns, ScriptInfo s)
    {
        var lines = s.Code.Replace("\r\n", "\n").Split('\n');
        var extraUsings = new List<string>();
        for (var i = 0; i < lines.Length; i++)
            if (ScriptCompiler.UsingDirective.IsMatch(lines[i])) { extraUsings.Add(lines[i].Trim()); lines[i] = string.Empty; }

        var cls = "Script_" + s.Name;
        var sb = new StringBuilder();
        AppendUsings(sb, ns);
        foreach (var u in extraUsings) sb.AppendLine(Retarget(u, ns));
        sb.AppendLine($"namespace {ns}.Scripts");
        sb.AppendLine("{");
        sb.AppendLine($"  public static class {cls}");
        sb.AppendLine("  {");
        sb.AppendLine($"    public static object Execute(global::{ns}.Runtime.ScriptContext ctx)");
        sb.AppendLine("    {");
        sb.AppendLine("      var uiapp = ctx.UIApp; var app = ctx.App; var uidoc = ctx.UIDoc; var doc = ctx.Doc; var args = ctx.Args;");
        sb.AppendLine("      void Log(object value) => ctx.Log(value);");
        sb.AppendLine($"#line 1 \"{s.Name}.cs\"");
        sb.AppendLine(Retarget(string.Join("\n", lines), ns));
        sb.AppendLine("#line default");
        sb.AppendLine("      return null;");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return (sb.ToString(), $"{ns}.Scripts.{cls}", "Execute");
    }

    private static (string Source, string EntryType, string Method) WrapClass(string ns, ScriptInfo s)
    {
        var code = Retarget(s.Code, ns);
        var tree = CSharpSyntaxTree.ParseText(code);
        var hasNamespace = tree.GetRoot().DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Any();

        string source;
        var sb = new StringBuilder();
        AppendUsings(sb, ns);
        if (hasNamespace)
        {
            sb.AppendLine($"#line 1 \"{s.Name}.cs\"");
            sb.Append(code);
            source = sb.ToString();
        }
        else
        {
            // keep the script's own using lines in front, put its types in a namespace of their own
            var lines = code.Replace("\r\n", "\n").Split('\n');
            var usings = new List<string>();
            for (var i = 0; i < lines.Length; i++)
                if (ScriptCompiler.UsingDirective.IsMatch(lines[i])) { usings.Add(lines[i].Trim()); lines[i] = string.Empty; }
            foreach (var u in usings) sb.AppendLine(u);
            sb.AppendLine($"namespace {ns}.Scripts.S_{s.Name}");
            sb.AppendLine("{");
            sb.AppendLine($"#line 1 \"{s.Name}.cs\"");
            sb.AppendLine(string.Join("\n", lines));
            sb.AppendLine("#line default");
            sb.AppendLine("}");
            source = sb.ToString();
        }

        // entry point: first static Execute / Run / Main
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var name in new[] { "Execute", "Run", "Main" })
        {
            var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.Text == name);
            if (method == null) continue;
            if (!method.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)))
                throw new ArgumentException($"Script '{s.Name}': {name} must be static to be packaged.");
            var type = method.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.Text);
            var nsName = string.Join(".", method.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
            var full = (nsName.Length > 0 ? nsName + "." : "") + string.Join("+", type);
            return (source, full, name);
        }
        throw new ArgumentException($"Script '{s.Name}' has no static Execute/Run/Main method.");
    }

    private static void AppendUsings(StringBuilder sb, string ns)
    {
        foreach (var u in ScriptCompiler.DefaultUsings) sb.Append("using ").Append(u == "RevitMCPGraphQL.Scripting" ? ns + ".Runtime" : u).AppendLine(";");
    }

    /// <summary>Scripts reference RevitMCPGraphQL.Scripting.ScriptContext: point them at the add-in's own runtime.</summary>
    private static string Retarget(string code, string ns) => code.Replace("RevitMCPGraphQL.Scripting", ns + ".Runtime");

    private static string GenerateApp(string ns, string tab, string panel,
        List<(ScriptInfo Script, string EntryType, string Method, string Mode, string? Args)> buttons)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// Generated by RevitMCPGraphQL package_addin. One ribbon button per script.");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using Autodesk.Revit.Attributes;");
        sb.AppendLine("using Autodesk.Revit.DB;");
        sb.AppendLine("using Autodesk.Revit.UI;");
        sb.AppendLine($"namespace {ns}");
        sb.AppendLine("{");
        sb.AppendLine("  public class App : IExternalApplication");
        sb.AppendLine("  {");
        sb.AppendLine("    public Result OnStartup(UIControlledApplication a)");
        sb.AppendLine("    {");
        sb.AppendLine($"      try {{ a.CreateRibbonTab({Lit(tab)}); }} catch (Autodesk.Revit.Exceptions.ArgumentException) {{ }}");
        sb.AppendLine($"      var panel = a.GetRibbonPanels({Lit(tab)}).FirstOrDefault(p => p.Name == {Lit(panel)}) ?? a.CreateRibbonPanel({Lit(tab)}, {Lit(panel)});");
        sb.AppendLine("      var asm = typeof(App).Assembly.Location;");
        var colors = new[] { (0x1F, 0x6F, 0xB5), (0x2E, 0x8B, 0x57), (0xC0, 0x5A, 0x1F), (0x7B, 0x3F, 0xA0), (0xB0, 0x2E, 0x4A), (0x1D, 0x82, 0x86) };
        for (var i = 0; i < buttons.Count; i++)
        {
            var s = buttons[i].Script;
            var label = s.Label ?? ScriptLibrary.DefaultLabel(s.Name);
            var (r, g, b) = colors[i % colors.Length];
            sb.AppendLine($"      Add(panel, asm, \"Cmd_{s.Name}\", {Lit(label)}, {Lit(s.Description)}, {Lit(Ribbon.ScriptRibbon.Initials(label))}, {r}, {g}, {b});");
        }
        sb.AppendLine("      return Result.Succeeded;");
        sb.AppendLine("    }");
        sb.AppendLine("    public Result OnShutdown(UIControlledApplication a) => Result.Succeeded;");
        sb.AppendLine("    private static void Add(RibbonPanel panel, string asm, string cls, string label, string tip, string initials, byte r, byte g, byte b)");
        sb.AppendLine("    {");
        sb.AppendLine($"      var button = (PushButton)panel.AddItem(new PushButtonData(cls, label, asm, \"{ns}.\" + cls) {{ ToolTip = tip }});");
        sb.AppendLine("      button.LargeImage = Runtime.Runner.Icon(32, initials, r, g, b);");
        sb.AppendLine("      button.Image = Runtime.Runner.Icon(16, initials, r, g, b);");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        foreach (var (s, entry, method, mode, args) in buttons)
        {
            var label = s.Label ?? ScriptLibrary.DefaultLabel(s.Name);
            sb.AppendLine();
            sb.AppendLine("  [Transaction(TransactionMode.Manual)]");
            sb.AppendLine($"  public class Cmd_{s.Name} : IExternalCommand");
            sb.AppendLine("  {");
            sb.AppendLine("    public Result Execute(ExternalCommandData c, ref string message, ElementSet elements) =>");
            sb.AppendLine($"      Runtime.Runner.Run(c.Application, {Lit(label)}, \"{mode}\", {Lit(args)}, typeof(global::{entry.Replace('+', '.')}), \"{method}\");");
            sb.AppendLine("  }");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateProject(string name)
    {
        var revitDir = Path.GetDirectoryName(typeof(Element).Assembly.Location)!;
        var tfm = Environment.Version.Major >= 5 ? $"net{Environment.Version.Major}.0-windows" : "net48";
        return $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <!-- Generated by RevitMCPGraphQL package_addin. Build: dotnet build -c Release, then copy bin\ to the Addins folder. -->
  <PropertyGroup>
    <TargetFramework>{tfm}</TargetFramework>
    <UseWPF>true</UseWPF>
    <LangVersion>latest</LangVersion>
    <Nullable>disable</Nullable>
    <AssemblyName>{name}</AssemblyName>
    <RootNamespace>{name}</RootNamespace>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <!-- script wrappers: unused Log helper, code after the script's own return -->
    <NoWarn>$(NoWarn);CS0162;CS8321;CS0105;CS1998</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""RevitAPI""><HintPath>{revitDir}\RevitAPI.dll</HintPath><Private>false</Private></Reference>
    <Reference Include=""RevitAPIUI""><HintPath>{revitDir}\RevitAPIUI.dll</HintPath><Private>false</Private></Reference>
    <Reference Include=""Newtonsoft.Json""><HintPath>{revitDir}\NewtonSoft.Json.dll</HintPath><Private>false</Private></Reference>
    <None Include=""Scripts\*.original.cs.txt"" />
  </ItemGroup>
</Project>
";
    }

    private static string Manifest(PackageRequest req, string ns, string assemblyPath) => $@"<?xml version=""1.0"" encoding=""utf-8""?>
<RevitAddIns>
  <AddIn Type=""Application"">
    <Name>{System.Security.SecurityElement.Escape(req.Name)}</Name>
    <Assembly>{System.Security.SecurityElement.Escape(assemblyPath)}</Assembly>
    <AddInId>{StableGuid(req.Name)}</AddInId>
    <FullClassName>{ns}.App</FullClassName>
    <VendorId>RevitMCP</VendorId>
    <VendorDescription>{System.Security.SecurityElement.Escape(req.Description ?? "Generated with RevitMCPGraphQL (package_addin)")}</VendorDescription>
  </AddIn>
</RevitAddIns>
";

    private static string Readme(PackageRequest req, string version, IEnumerable<string> scripts) => $@"# {req.Name}

Revit {version} add-in generated by RevitMCPGraphQL from saved scripts: {string.Join(", ", scripts)}.
It does not need the MCP server or an AI to run.

- `bin/`: ready to use. Copy `{req.Name}.addin` and the `{req.Name}` folder to `%APPDATA%\Autodesk\Revit\Addins\{version}` and restart Revit.
- `src/`: C# project. `Scripts/*.cs` hold the code of each button, `App.cs` the ribbon. Edit and `dotnet build -c Release`.
";

    // ---- helpers ----

    private static void WriteBuild(string dir, string name, CompileResult compiled, out string dllPath)
    {
        Directory.CreateDirectory(dir);
        dllPath = Path.Combine(dir, name + ".dll");
        File.WriteAllBytes(dllPath, compiled.Image!);
        File.WriteAllBytes(Path.Combine(dir, name + ".pdb"), compiled.Pdb!);
    }

    private static void CleanOldBuilds(string parent, string keep)
    {
        foreach (var dir in Directory.GetDirectories(parent))
        {
            if (string.Equals(dir, keep, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(dir, recursive: true); }
            catch { /* loaded in this Revit session: removed next time */ }
        }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private static string Lit(string? s) => s == null ? "null" : SymbolDisplay.FormatLiteral(s, quote: true);

    private static Guid StableGuid(string name)
    {
        using var md5 = MD5.Create();
        return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes("RevitMCPGraphQL.package:" + name)));
    }

    private static string ReadTemplate(string file)
    {
        var asm = Assembly.GetExecutingAssembly();
        var resource = asm.GetManifestResourceNames().First(n => n.EndsWith(file, StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
