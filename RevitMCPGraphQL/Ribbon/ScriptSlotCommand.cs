using Autodesk.Revit.Attributes;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPGraphQL.Scripting;

namespace RevitMCPGraphQL.Ribbon;

/// <summary>Runs the script mapped to this button's slot and shows the result in a dialog.</summary>
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)]
public abstract class ScriptSlotCommand : IExternalCommand
{
    protected abstract int Slot { get; }

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var cfg = ScriptRibbon.ForSlot(Slot);
        if (cfg == null)
        {
            TaskDialog.Show("MCP Scripts", "This button is no longer pinned to a script.");
            return Result.Cancelled;
        }

        // Ctrl+click: edit the script instead of running it (saved changes apply at the next click)
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0)
        {
            ScriptRibbon.OpenInEditor(cfg.ScriptPath);
            return Result.Succeeded;
        }

        var label = cfg.Label ?? cfg.Name;
        CodeExecutionResult result;
        try
        {
            result = ScriptRibbon.Run(commandData.Application, cfg.Name, dryRun: false);
        }
        catch (Exception ex)
        {
            result = new CodeExecutionResult { Success = false, Error = ex.Message, ErrorType = ex.GetType().Name };
        }

        ShowResult(label, cfg.ScriptPath, result);
        return result.Success ? Result.Succeeded : Result.Failed;
    }

    internal static void ShowResult(string label, string scriptPath, CodeExecutionResult r)
    {
        var content = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(r.Output)) content.AppendLine(r.Output!.Trim()).AppendLine();
        if (r.Success && r.Result != null && r.Result != "null")
        {
            string pretty;
            try { pretty = JToken.Parse(r.Result).ToString(Formatting.Indented); }
            catch { pretty = r.Result; }
            content.AppendLine(pretty);
        }
        if (!r.Success) content.AppendLine(r.Error);
        var text = content.ToString().Trim();
        if (text.Length > 3000) text = text.Substring(0, 3000) + "\n…";

        var dlg = new TaskDialog(label)
        {
            MainInstruction = r.Success ? $"{label}: done" : $"{label}: failed ({r.ErrorType})",
            MainContent = text.Length == 0 ? "Completed." : text,
            FooterText = $"{r.Transaction} · {r.DurationMs} ms · {System.IO.Path.GetFileName(scriptPath)}",
            ExpandedContent = r.StackTrace ?? string.Empty
        };
        dlg.Show();
    }
}

// One concrete command class per ribbon slot (Revit binds buttons to class names).
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot00 : ScriptSlotCommand { protected override int Slot => 0; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot01 : ScriptSlotCommand { protected override int Slot => 1; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot02 : ScriptSlotCommand { protected override int Slot => 2; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot03 : ScriptSlotCommand { protected override int Slot => 3; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot04 : ScriptSlotCommand { protected override int Slot => 4; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot05 : ScriptSlotCommand { protected override int Slot => 5; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot06 : ScriptSlotCommand { protected override int Slot => 6; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot07 : ScriptSlotCommand { protected override int Slot => 7; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot08 : ScriptSlotCommand { protected override int Slot => 8; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot09 : ScriptSlotCommand { protected override int Slot => 9; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot10 : ScriptSlotCommand { protected override int Slot => 10; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot11 : ScriptSlotCommand { protected override int Slot => 11; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot12 : ScriptSlotCommand { protected override int Slot => 12; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot13 : ScriptSlotCommand { protected override int Slot => 13; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot14 : ScriptSlotCommand { protected override int Slot => 14; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot15 : ScriptSlotCommand { protected override int Slot => 15; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot16 : ScriptSlotCommand { protected override int Slot => 16; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot17 : ScriptSlotCommand { protected override int Slot => 17; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot18 : ScriptSlotCommand { protected override int Slot => 18; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot19 : ScriptSlotCommand { protected override int Slot => 19; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot20 : ScriptSlotCommand { protected override int Slot => 20; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot21 : ScriptSlotCommand { protected override int Slot => 21; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot22 : ScriptSlotCommand { protected override int Slot => 22; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot23 : ScriptSlotCommand { protected override int Slot => 23; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot24 : ScriptSlotCommand { protected override int Slot => 24; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot25 : ScriptSlotCommand { protected override int Slot => 25; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot26 : ScriptSlotCommand { protected override int Slot => 26; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot27 : ScriptSlotCommand { protected override int Slot => 27; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot28 : ScriptSlotCommand { protected override int Slot => 28; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot29 : ScriptSlotCommand { protected override int Slot => 29; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot30 : ScriptSlotCommand { protected override int Slot => 30; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot31 : ScriptSlotCommand { protected override int Slot => 31; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot32 : ScriptSlotCommand { protected override int Slot => 32; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot33 : ScriptSlotCommand { protected override int Slot => 33; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot34 : ScriptSlotCommand { protected override int Slot => 34; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot35 : ScriptSlotCommand { protected override int Slot => 35; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot36 : ScriptSlotCommand { protected override int Slot => 36; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot37 : ScriptSlotCommand { protected override int Slot => 37; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot38 : ScriptSlotCommand { protected override int Slot => 38; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot39 : ScriptSlotCommand { protected override int Slot => 39; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot40 : ScriptSlotCommand { protected override int Slot => 40; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot41 : ScriptSlotCommand { protected override int Slot => 41; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot42 : ScriptSlotCommand { protected override int Slot => 42; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot43 : ScriptSlotCommand { protected override int Slot => 43; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot44 : ScriptSlotCommand { protected override int Slot => 44; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot45 : ScriptSlotCommand { protected override int Slot => 45; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot46 : ScriptSlotCommand { protected override int Slot => 46; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot47 : ScriptSlotCommand { protected override int Slot => 47; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot48 : ScriptSlotCommand { protected override int Slot => 48; }
[Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)] public sealed class ScriptSlot49 : ScriptSlotCommand { protected override int Slot => 49; }
