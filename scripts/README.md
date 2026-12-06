# Example Revit MCP scripts

Each `.cs` file here becomes an MCP tool named `script_<file name>` (for example `walls_by_type.cs` becomes `script_walls_by_type`).

Scripts the AI saves with `save_script` go to your own library, **`Documents\RevitMCPGraphQL\scripts\`**, not to this folder. That library is shared by all MCP clients and Revit versions, and it survives updates of this repository. A script there with the same name replaces the example here.

Format: the same C# that `execute_csharp` accepts (statements, or classes with a static `Execute`/`Run` method), plus header comments:

```csharp
// @description What the tool does (shown to the AI and as the ribbon tooltip)
// @transaction none | commit | rollback
// @label Short Button Text         (optional, for ribbon buttons / packaged add-ins)
// @param levelName: string, optional - documentation for each arg
var levelName = ctx.Arg<string>("levelName", null);
return ...;
```

Available variables: `doc`, `uidoc`, `uiapp`, `app`, `args` (JObject), `ctx` (`ctx.Arg<T>(name, default)`), and `Log(...)`.

Reuse beyond the chat:
- `pin_script_to_ribbon`: adds a button for the script in Revit (tab **MCP Scripts**). No AI is needed to click it.
- `package_addin`: compiles several scripts into a standalone add-in to share. See the main README.
