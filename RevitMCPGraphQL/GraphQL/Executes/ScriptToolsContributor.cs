using GraphQL;
using GraphQL.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPGraphQL.Ribbon;
using RevitMCPGraphQL.Scripting;

namespace RevitMCPGraphQL.GraphQL.Executes;

/// <summary>
/// Reuse of saved scripts outside the AI chat:
/// pinScriptToRibbon / unpinScriptFromRibbon / ribbonButtons: buttons in Revit's "MCP Scripts" tab (live, persistent);
/// packageAddin: compile scripts into a standalone add-in (own tab) that can be shared without MCP.
/// All return JSON strings.
/// </summary>
internal sealed class ScriptToolsContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        var buttonArgs = new QueryArguments(
            new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "name", Description = "Button id (snake_case), usually the script name" },
            new QueryArgument<StringGraphType> { Name = "scriptPath", Description = "Absolute path of the .cs file (required for a new button; changes the script of an existing one)" },
            new QueryArgument<StringGraphType> { Name = "label" },
            new QueryArgument<StringGraphType> { Name = "tooltip" },
            new QueryArgument<StringGraphType> { Name = "panel" },
            new QueryArgument<StringGraphType> { Name = "argsJson", Description = "JSON object passed to the script on every click; \"{}\" clears it" },
            new QueryArgument<StringGraphType> { Name = "iconPath", Description = "PNG path; \"\" = letter icon" });

        Func<IResolveFieldContext<object?>, RibbonButtonUpdate> readUpdate = ctx => new RibbonButtonUpdate
        {
            Name = ctx.GetArgument<string>("name"),
            ScriptPath = NullIfEmpty(ctx.GetArgument<string?>("scriptPath")),
            Label = NullIfEmpty(ctx.GetArgument<string?>("label")),
            Tooltip = NullIfEmpty(ctx.GetArgument<string?>("tooltip")),
            Panel = NullIfEmpty(ctx.GetArgument<string?>("panel")),
            ArgsJson = ctx.GetArgument<string?>("argsJson"),
            IconPath = ctx.GetArgument<string?>("iconPath")
        };

        mutation.Field<StringGraphType>("pinScriptToRibbon")
            .Description("Add a ribbon button for a script, or update an existing button (only the fields given). Live, no Revit restart. Returns JSON.")
            .Arguments(buttonArgs)
            .Resolve(ctx =>
            {
                var u = readUpdate(ctx);
                return Guard(() => JsonConvert.SerializeObject(RevitDispatcher.Invoke(app => ScriptRibbon.Pin(app, u))));
            });

        mutation.Field<BooleanGraphType>("unpinScriptFromRibbon")
            .Description("Remove a ribbon button now (empty panels / the empty tab disappear too). Returns false if it was not pinned.")
            .Arguments(new QueryArguments(new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "name" }))
            .Resolve(ctx =>
            {
                var name = ctx.GetArgument<string>("name");
                return Guard(() => RevitDispatcher.Invoke(() => ScriptRibbon.Unpin(name)));
            });

        mutation.Field<IntGraphType>("clearRibbon")
            .Description("Remove every script button (the 'MCP Scripts' tab disappears). Scripts stay saved. Returns how many were removed.")
            .Resolve(_ => Guard(() => RevitDispatcher.Invoke(() => ScriptRibbon.Clear())));

        mutation.Field<StringGraphType>("reloadRibbon")
            .Description("Re-read ribbon.json (edited by hand) and make the ribbon match it. Returns JSON.")
            .Resolve(_ => Guard(() => JsonConvert.SerializeObject(RevitDispatcher.Invoke(app => ScriptRibbon.Reload(app)))));

        mutation.Field<StringGraphType>("ribbonButtons")
            .Description("Pinned script buttons (JSON).")
            .Resolve(_ => Guard(() => JsonConvert.SerializeObject(RevitDispatcher.Invoke(() => new
            {
                configFile = ScriptRibbon.ConfigPath,
                tab = ScriptRibbon.Config.Tab,
                buttons = ScriptRibbon.List()
            }))));

        mutation.Field<NonNullGraphType<CodeExecutionResultType>>("runRibbonButton")
            .Description("Run a ribbon button's script exactly like a click (current file content + pinned args) and return the result. " +
                         "dryRun=true rolls model changes back.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "name" },
                new QueryArgument<BooleanGraphType> { Name = "dryRun", DefaultValue = false }))
            .Resolve(ctx =>
            {
                var name = ctx.GetArgument<string>("name");
                var dry = ctx.GetArgument("dryRun", false);
                return Guard(() => RevitDispatcher.Invoke(app => ScriptRibbon.Run(app, name, dry)));
            });

        mutation.Field<StringGraphType>("packageAddin")
            .Description("Compile saved scripts into a standalone Revit add-in (own ribbon tab, one button per script). " +
                         "Writes a source project + portable build and installs it for this Revit version (active after restart). Returns JSON.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "name", Description = "Add-in / assembly name, e.g. QuantityTools" },
                new QueryArgument<NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>> { Name = "scriptPaths" },
                new QueryArgument<StringGraphType> { Name = "tabName" },
                new QueryArgument<StringGraphType> { Name = "panelName" },
                new QueryArgument<BooleanGraphType> { Name = "install", DefaultValue = true },
                new QueryArgument<StringGraphType> { Name = "outputDirectory" },
                new QueryArgument<StringGraphType> { Name = "argsJson", Description = "{ \"scriptName\": { ...args } } baked into the buttons" },
                new QueryArgument<StringGraphType> { Name = "description" }
            ))
            .Resolve(ctx =>
            {
                var req = new PackageRequest
                {
                    Name = ctx.GetArgument<string>("name"),
                    ScriptPaths = ctx.GetArgument<List<string>>("scriptPaths"),
                    TabName = NullIfEmpty(ctx.GetArgument<string?>("tabName")),
                    PanelName = NullIfEmpty(ctx.GetArgument<string?>("panelName")),
                    Install = ctx.GetArgument("install", true),
                    OutputDirectory = NullIfEmpty(ctx.GetArgument<string?>("outputDirectory")),
                    Description = NullIfEmpty(ctx.GetArgument<string?>("description"))
                };
                return Guard(() =>
                {
                    var json = ctx.GetArgument<string?>("argsJson");
                    if (!string.IsNullOrWhiteSpace(json)) req.ArgsByScript = JObject.Parse(json!);
                    var version = RevitDispatcher.Invoke(app => app.Application.VersionNumber);
                    // Roslyn runs here, off the Revit thread: Revit stays responsive
                    return JsonConvert.SerializeObject(AddinPackager.Package(req, version));
                });
            });
    }

    private static T Guard<T>(Func<T> f)
    {
        try { return f(); }
        catch (TimeoutException) { throw; }
        catch (ExecutionError) { throw; }
        catch (Exception ex) { throw new ExecutionError(ex.Message, ex); }
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
