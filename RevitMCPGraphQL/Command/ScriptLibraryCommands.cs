using System.Diagnostics;
using System.IO;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.UI;
using RevitMCPGraphQL.Ribbon;
using RevitMCPGraphQL.Scripting;

namespace RevitMCPGraphQL.Command;

/// <summary>Re-read ribbon.json and make the "MCP Scripts" tab match it (after editing the file by hand).</summary>
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)]
public class ReloadScriptsCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        ScriptRibbon.Reload(commandData.Application);
        var buttons = ScriptRibbon.Config.Buttons;
        TaskDialog.Show("MCP Scripts",
            $"{buttons.Count} script button(s) loaded from\n{ScriptRibbon.ConfigPath}\n\n" +
            string.Join("\n", buttons.Select(b => $"• {b.Label} ({b.Panel}) → {Path.GetFileName(b.ScriptPath)}")) +
            "\n\nTip: Ctrl+click a script button to edit its code; changes apply at the next click.");
        return Result.Succeeded;
    }
}

/// <summary>Open the user script library in Explorer.</summary>
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)]
public class OpenScriptsFolderCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var dir = ScriptLibrary.UserScriptsDirectory;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        return Result.Succeeded;
    }
}
