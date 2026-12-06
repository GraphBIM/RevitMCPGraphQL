using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using RevitMCPGraphQL.Server;

namespace RevitMCPGraphQL;

public class GraphQlRevitAddIn : IExternalApplication
{
    public Result OnStartup(UIControlledApplication application)
    {
        AppDomain.CurrentDomain.AssemblyResolve += AssemblyResolve;

        var panel = application.CreateRibbonPanel("MCP GraphQL");
        var assemblyPath = Assembly.GetExecutingAssembly().Location;

        var startButton = new PushButtonData("StartButton", "Start", assemblyPath, "RevitMCPGraphQL.Command.StartCommand")
        {
            ToolTip = "Start the Revit MCP GraphQL server (also shows the current URL if it is already running)",
            LargeImage = DrawSquare(32, 0, 200, 0),
            Image = DrawSquare(16, 0, 200, 0)
        };
        var stopButton = new PushButtonData("StopButton", "Stop", assemblyPath, "RevitMCPGraphQL.Command.StopCommand")
        {
            ToolTip = "Stop the Revit MCP GraphQL server",
            LargeImage = DrawSquare(32, 220, 0, 0),
            Image = DrawSquare(16, 220, 0, 0)
        };
        panel.AddItem(startButton);
        panel.AddItem(stopButton);
        panel.AddSeparator();
        var reload = (PushButton)panel.AddItem(new PushButtonData("ReloadScripts", "Reload\nScripts", assemblyPath, "RevitMCPGraphQL.Command.ReloadScriptsCommand")
        {
            ToolTip = @"Re-read Documents\RevitMCPGraphQL\ribbon.json and update the 'MCP Scripts' tab (no restart). Ctrl+click a script button to edit its code."
        });
        var folder = (PushButton)panel.AddItem(new PushButtonData("ScriptsFolder", "Scripts\nFolder", assemblyPath, "RevitMCPGraphQL.Command.OpenScriptsFolderCommand")
        {
            ToolTip = @"Open the script library folder (Documents\RevitMCPGraphQL\scripts)."
        });
        SetLetterIcon(reload, "R", "reload");
        SetLetterIcon(folder, "SF", "folder");

        // Scripts pinned to the ribbon: Documents/RevitMCPGraphQL/ribbon.json, tab "MCP Scripts"
        try { Ribbon.ScriptRibbon.Startup(application); }
        catch { /* never block Revit startup */ }

        // The ExternalEvent must be created in a valid API context: OnStartup is one.
        RevitDispatcher.Init();
        GraphQlServerManager.SetRevitVersion(application.ControlledApplication.VersionNumber);

        // Auto-start so MCP clients work without clicking anything. Opt out with REVIT_MCP_AUTOSTART=0.
        var autostart = Environment.GetEnvironmentVariable("REVIT_MCP_AUTOSTART");
        if (!string.Equals(autostart, "0", StringComparison.Ordinal) &&
            !string.Equals(autostart, "false", StringComparison.OrdinalIgnoreCase))
        {
            try { GraphQlServerManager.StartServer(); }
            catch { /* user can still start it from the ribbon */ }
        }

        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        GraphQlServerManager.Shutdown();
        return Result.Succeeded;
    }

    private static void SetLetterIcon(PushButton button, string text, string seed)
    {
        var color = Ribbon.ScriptRibbon.ColorFor(seed);
        button.LargeImage = Ribbon.ScriptRibbon.LetterIcon(32, text, color);
        button.Image = Ribbon.ScriptRibbon.LetterIcon(16, text, color);
    }

    private static BitmapSource DrawSquare(int size, byte r, byte g, byte b)
    {
        var bitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[size * size * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }
        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, size, size), pixels, size * 4, 0);
        bitmap.Freeze();
        return bitmap;
    }

    private static readonly string AssemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;

    private static Assembly? AssemblyResolve(object? sender, ResolveEventArgs args)
    {
        var filename = new AssemblyName(args.Name).Name + ".dll";
        var path = Path.Combine(AssemblyDirectory, filename);
        return File.Exists(path) ? Assembly.LoadFrom(path) : null;
    }
}
