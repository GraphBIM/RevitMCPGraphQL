# RevitMCPGraphQL

Lets AI assistants (Claude Desktop, Claude Code, VS Code Copilot, Cline, …) read and edit the Autodesk Revit model you have open, through the **Model Context Protocol (MCP)**.

The Revit add-in hosts a GraphQL API inside Revit; a small Python MCP server turns it into AI tools.

![](./docs/Code_jYTcsr1iMW.png)

Demo

![](./docs/Code_FbfvteDnxI.png)

```
Claude / MCP client ──stdio──► python-mcp/revit_mcp_server.py ──HTTP──► Revit add-in (GraphQL, localhost) ──ExternalEvent──► Revit API
```

## Highlights
- **Zero-click start**: the add-in starts the server when Revit starts, picks a free port (5000–6000) and publishes it in a discovery file; the MCP server finds it automatically, even with several Revit sessions open.
- **Fast on big models**: `limit`/`offset` paging, and expensive fields (parameters, bounding boxes, room boundaries, elements in rooms) are only computed when requested.
- **Safe edits**: every mutation is one named, undoable transaction (`MCP: …`). Revit warnings never pop up a modal dialog that would block the session, and errors roll back the transaction and return Revit's actual message.
- **Unit-aware parameter writes**: `"3000 mm"`, `"10'"`, `"true"`, element ids. Text, number, Yes/No and element-id parameters all work.
- **Excel round trip**: export schedules (with `ElementId`), edit them in Excel, then import only the changed values.
- **Run your own code**: the AI can write C# and run it directly inside Revit (`execute_csharp`, compiled by Roslyn), or call a method from a DLL you built (`run_dll`, hot reload). Scripts it should keep go into `scripts/`, and **each script becomes a new MCP tool**. See [Code execution](#code-execution-c-dll-scripts).
- **Escape hatch**: `get_schema` and `graphql_query` let the AI run any query the schema supports.

## Install (users)

1. Download **`RevitMCPGraphQL-<version>-Setup.exe`** from the [Releases page](https://github.com/GraphBIM/RevitMCPGraphQL/releases/latest) and run it. You don't need admin rights or Python.
   Windows SmartScreen may warn because the file is not code-signed: click *More info* > *Run anyway*.
2. Restart Claude Desktop (quit it from the tray icon).
3. Open a project in Revit and ask Claude, for example: *"How many walls are in the model?"*

The installer:
- adds the add-in to every Revit 2024–2027 found on the computer (you can pick the versions);
- installs the MCP server `revit-mcp.exe` in `%LOCALAPPDATA%\Programs\RevitMCPGraphQL`;
- registers it as `revit` in Claude Desktop, keeping your other settings in a `.bak` copy, and in Claude Code when the `claude` CLI is installed.

For other MCP clients (VS Code, Cursor, Cline…), use the command `%LOCALAPPDATA%\Programs\RevitMCPGraphQL\revit-mcp.exe` (stdio, no arguments).
To update, run a newer Setup.exe. To uninstall, use *Windows Settings › Apps › Revit MCP GraphQL*. Your scripts in `Documents\RevitMCPGraphQL` are kept.

Other ways to add the MCP server. Revit still needs the add-in from Setup.exe; untick *Register in Claude Desktop / Claude Code* there if you use one of these:
- **Claude Desktop extension**: double-click `RevitMCPGraphQL-<version>.mcpb` from the Releases page.
- **PyPI** ([revit-mcp-graphql](https://pypi.org/project/revit-mcp-graphql/)): `uvx revit-mcp-graphql`, e.g. `claude mcp add revit -- uvx revit-mcp-graphql`.
- **MCP Registry**: listed as `io.github.GraphBIM/revit-mcp-graphql`, so registry-aware clients and directories can find it.

## Releases (maintainers)

Push a tag. The [Release workflow](.github/workflows/release.yml) then:
- builds the installer and the `.mcpb` extension and publishes them on GitHub Releases;
- publishes the Python server to PyPI;
- publishes [server.json](server.json) to the MCP Registry.
```powershell
git tag v1.0.0; git push origin v1.0.0
```
One-time setup before the first PyPI release: on pypi.org, *Account › Publishing › Add a new pending publisher*. Use project `revit-mcp-graphql`, owner `GraphBIM`, repository `RevitMCPGraphQL`, workflow `release.yml`, environment `pypi`. No token is stored in the repository: PyPI and the MCP Registry both trust the GitHub Actions identity.
[CI](.github/workflows/ci.yml) builds the add-in for Revit 2024–2027 and checks the MCP server on every push.
Build the installer locally with [build/package.ps1](build/package.ps1). It needs the .NET 8 and .NET 10 SDKs, Python 3.12 and NSIS 3:
```powershell
./build/package.ps1 -Version 1.0.0 -Python py     # -> dist\RevitMCPGraphQL-1.0.0-Setup.exe
```

## Requirements (development)
- Windows 10/11, Autodesk Revit 2024–2027. Tested on **Revit 2027 (.NET 10)**; builds for R24 (net48) and R25/R26 (net8) too.
- Python 3.10+ for the MCP server when you run it from source (`mcp` 1.x, `httpx`). The installer ships it as an exe.

## 1. Build and deploy the add-in (from source)
```powershell
dotnet build RevitMCPGraphQL/RevitMCPGraphQL.csproj -c "Debug R27"   # or "Debug R25", "Debug R24"…
```
Debug builds deploy the add-in to `%AppData%\Autodesk\Revit\Addins\<version>` (Nice3point.Revit.Build.Tasks). Close Revit before building.

Start Revit and open a model. The server starts on its own. The **Add-Ins › MCP GraphQL** panel shows the URL (**Start**) or stops the server (**Stop**).

| Environment variable (set before starting Revit) | Effect |
|---|---|
| `REVIT_MCP_AUTOSTART=0` | don't start the server automatically |
| `REVIT_MCP_PORT=5050` | preferred port |
| `REVIT_MCP_TIMEOUT_SECONDS=120` | max time a request waits for Revit to **start** it (Revit busy, dialog open). It is then cancelled: nothing changes in the model |
| `REVIT_MCP_MAX_RUN_SECONDS=600` | max time a request may **run** once Revit has started it. Revit work cannot be stopped midway, so past this the answer says it is still running (not "failed") |
| `REVIT_MCP_ALLOW_CODE=0` | turn off `executeCode` / `executeAssembly` (on by default) |
| `REVIT_MCP_SCRIPT_REFERENCES=C:\libs\a.dll;C:\libs\b.dll` | extra assemblies that C# scripts can use |
| `REVIT_MCP_TOKEN=<secret>` | fixed token instead of a random per-session one (`none` turns the check off, not recommended) |

HTTP endpoints (localhost only): `GET /health`, `GET /schema` (SDL), `POST /graphql` (`{ "query", "variables", "operationName" }`).

**Security**: the API can edit the model and run code, so `/graphql` and `/schema` require the per-session token from the discovery file `%LOCALAPPDATA%\RevitMCPGraphQL\servers\<pid>.json` (header `X-Revit-MCP-Token: <token>` or `Authorization: Bearer <token>`). Only your Windows user can read that file. Requests from browsers (with an `Origin` header) are rejected, and POST bodies must be `application/json`. The MCP server, the tests and `mcp_client.py` read the token automatically.

## 2. Connect an AI client

```powershell
py -m pip install -r python-mcp/requirements.txt
```

**Claude Desktop**: add this to `%APPDATA%\Claude\claude_desktop_config.json`, then restart Claude Desktop:
```json
{
  "mcpServers": {
    "revit": {
      "command": "C:\\Path\\To\\python.exe",
      "args": ["C:\\Path\\To\\RevitMCPGraphQL\\python-mcp\\revit_mcp_server.py"]
    }
  }
}
```
Use the full path to `python.exe` (`py -c "import sys; print(sys.executable)"`). The Windows Store `python` alias does not work with stdio.

**Claude Code**: this repository ships a `.mcp.json`, so opening the folder is enough. Elsewhere, run:
`claude mcp add revit -- py C:\Path\To\python-mcp\revit_mcp_server.py`

**VS Code** (`.vscode/mcp.json`):
```json
{ "servers": { "revit": { "command": "py", "args": ["${workspaceFolder}/python-mcp/revit_mcp_server.py"] } } }
```
`python-mcp/revit_mcp_server.cmd` is a launcher that installs dependencies on first run and keeps stdout clean.

## MCP tools

| Group | Tools |
|---|---|
| Session | `revit_status`, `use_revit_session`, `get_schema`, `graphql_query` |
| Model | `model_overview`, `project_data`, `warnings`, `categories`, `levels`, `materials` |
| Elements | `elements` (category/family/type/level/active-view filters, parameters, bbox), `elements_by_id`, `elements_in_bounding_box`, `element_relationship`, `element_types` |
| Families | `families`, `family_types`, `family_instances` |
| Spaces & docs | `rooms` (area, level, boundaries, elements inside), `views`, `sheets`, `schedules` |
| UI | `active_view_and_selection`, `select_elements` (highlight + zoom) |
| Edit | `set_element_parameter`, `set_element_parameters_batch`, `set_element_type`, `move_elements`, `rotate_elements`, `delete_elements`, `create_family_instance`, `duplicate_view`, `create_sheet` |
| Excel | `export_schedules_to_excel`, `import_schedule_from_excel` |
| Code | `execute_csharp`, `run_dll`, `list_scripts`, `save_script`, `run_script`, and one `script_<name>` tool per saved script |
| Reuse | `pin_script_to_ribbon`, `update_ribbon_button`, `unpin_script_from_ribbon`, `clear_ribbon`, `reload_ribbon`, `run_ribbon_button`, `list_ribbon_buttons`, `package_addin` |
| Large results | `read_result`, `summarize_result`, `export_result`, `list_results` (see below) |

Units: geometry is in Revit internal units (**feet**). Parameter values are display strings in project units.

### Large results: stored, not dumped into the chat

An AI reads tool results in its context window, which a big model fills quickly. Every list a real model returns (all walls with their parameters: 6,500 rows, 7 MB) would fill it before the AI could work on the data. So:
- Small answers (under about 20,000 characters, roughly 5k tokens) come back as they are.
- A larger answer is saved to `Documents\RevitMCPGraphQL\results\<id>.json`, and the tool returns a **handle** instead: `storedResult` id, row count, column names, 3 sample rows and per-column stats (min/max/sum, or the most frequent values).
- The AI then works on the saved data without asking Revit again:
  - `summarize_result` counts rows and adds up columns by group, over all rows. For example, `group_by=['parameters.Type'], sum=['parameters.Area']` gives the area per wall type.
  - `read_result` reads filtered pages with only the columns it needs. Example: `where={'parameters.Length': '>20', 'name': 'Basic*'}`.
  - `export_result` writes a CSV for the user to open in Excel.
- `limit=0` on `elements`, `family_instances` and `rooms` reads **everything**, in pages of 1,000. Each request stays short, so Revit is not frozen by one long call.

Measured on a 68,000-element model: all 6,538 walls with every parameter took 20 s and sent the AI about 7,000 characters instead of 7.4 MB. The totals per type then took 0.2 s.

| Variable | Default | Effect |
|---|---|---|
| `REVIT_MCP_INLINE_RESULT_CHARS` | `20000` | above this, a result is stored and a handle is returned |
| `REVIT_MCP_RESULTS_DIR` | `Documents\RevitMCPGraphQL\results` | where stored results go (kept 7 days, at most 200 files) |
| `REVIT_MCP_FETCH_PAGE` | `1000` | page size used by `limit=0` |

Example prompts: *"List all doors on Level 1 with their Mark and Fire Rating"*, *"Which rooms have no area?"*, *"Set Comments = 'checked' on every wall of type Generic - 200mm"*, *"Export the Door Schedule to C:\Temp\doors.xlsx"*.

## Code execution (C#, DLL, scripts)

When no built-in tool fits, the AI writes the Revit API code itself:

**1. `execute_csharp`**: compiles C# with Roslyn inside Revit and runs it on the Revit API thread.
```csharp
// method body: doc, uidoc, uiapp, app, args (JObject), ctx and Log(...) are available; common usings are included
var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>();
Log($"{walls.Count()} walls");
return walls.GroupBy(w => w.WallType.Name).Select(g => new { type = g.Key, count = g.Count() });
```
- The returned value comes back as JSON. Elements, `ElementId`, `XYZ`, `BoundingBoxXYZ` and `Parameter` get readable shapes, and large results are capped.
- `transaction`:
  - `commit` (default): one undo step named `MCP: …`.
  - `rollback`: dry run. The code runs, then every change is discarded, so the AI can test edits safely.
  - `none`: read-only, or code that manages its own `Transaction`.
- Compile errors come back with line and column of the snippet, so the AI fixes its own code. Runtime exceptions return message, type and stack trace.
- Full classes also work. The entry point is a static `Execute`, `Run` or `Main` method. Its parameters are bound by type (`Document`, `UIDocument`, `UIApplication`, `Application`, `ScriptContext`) or by name from `args`.

**2. `run_dll`**: runs a method from a .NET class library you built yourself, against the Revit API (`Nice3point.Revit.Api.*` or a RevitAPI.dll reference, same target framework as Revit).
```csharp
public static class MyTools
{
    public static object Execute(Document doc, string prefix = "A-")   // bound by type / by name from args
        => new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Count(v => v.Name.StartsWith(prefix));
}
```
`run_dll(assembly_path="C:\dev\MyTools\bin\Debug\MyTools.dll", args={"prefix": "S-"})`
- The DLL is read into memory, never locked. Rebuild it and run it again without restarting Revit (on Revit 2025+ the old version is unloaded).
- Dependencies are resolved from the DLL's folder.

**3. Script library → new MCP tools**: once code works, `save_script` stores it in the **user library** `Documents\RevitMCPGraphQL\scripts\` (change with `REVIT_MCP_SCRIPTS_DIR`, or move all data with `REVIT_MCP_DATA_DIR`). It is in Documents, not `%APPDATA%`, because MSIX apps such as Claude Desktop write AppData to a private folder that Revit cannot see.
- The library is shared by every MCP client and Revit version, and survives updates of this repository.
- The examples in [`scripts/`](scripts/README.md) are also available. A user script with the same name replaces an example.
- A header describes each script:
```csharp
// @description Wall quantities grouped by wall type
// @transaction none
// @label Walls by Type          (optional ribbon label)
// @param levelName: string, optional - only walls on this level
```
- Each file is registered as an MCP tool named `script_<file>`. `run_script(name, args)` works in clients that don't refresh their tool list.

## Reuse: script → ribbon button → standalone add-in

| Level | How | Who can use it | Updates |
|---|---|---|---|
| Script tool | `save_script` | the AI (`script_<name>`) | edit the `.cs` file, applies on the next run |
| Ribbon button | `pin_script_to_ribbon` / `update_ribbon_button` / `unpin_script_from_ribbon` | anyone at this Revit, no AI needed | live: every click reads the `.cs` file; Ctrl+click edits it |
| Standalone add-in | `package_addin(name, scripts, tab_name?, panel_name?, install?)` | anyone, also without MCP: share the folder | snapshot: package again for a new version |

**Ribbon buttons**: managed live, with no Revit restart.

| Action | MCP tool | In Revit, without AI |
|---|---|---|
| Add | `pin_script_to_ribbon(name, button?, label?, panel?, args?, icon_path?)` | |
| Change the code | `save_script` (same name), or edit the `.cs` file | **Ctrl+click** the button opens its script. Save, then click again. |
| Change script / label / args / icon / panel | `update_ribbon_button(button, script?, label?, args?, ...)` | edit `ribbon.json`, then **Reload Scripts** |
| Test without clicking | `run_ribbon_button(button, dry_run?)` returns the result | click the button |
| Remove one / all | `unpin_script_from_ribbon(button)` / `clear_ribbon()` | remove the entry in `ribbon.json`, then **Reload Scripts** |
| See them | `list_ribbon_buttons`, `reload_ribbon` | **Scripts Folder** opens the library |

- Buttons go in the **MCP Scripts** tab and are stored in `Documents\RevitMCPGraphQL\ribbon.json`. They are rebuilt at every start.
- **Reload Scripts** and **Scripts Folder** sit in the *Add-Ins › MCP GraphQL* panel.
- A click runs the current file content with the pinned `args` and the script's `@transaction`, then shows the result in a dialog.
- The same script can be pinned twice with different `args` by giving another `button` id.
- Revit's API cannot delete ribbon items: removed buttons are hidden, along with empty panels and the empty tab, and they are gone at the next start.
- Up to 50 buttons can be created per Revit session.

**Standalone add-in** (`package_addin`): compiles the chosen scripts with Roslyn into `<Name>.dll` with its own ribbon tab, one button per script.
- Output in `Documents\RevitMCPGraphQL\packages\<Name>\`:
  - `bin/`: `<Name>.addin` plus the `<Name>` folder. Copy both into `%APPDATA%\Autodesk\Revit\Addins\<version>` on any computer.
  - `src/`: a normal C# project (`dotnet build -c Release`). Open it in Rider or Visual Studio to keep developing it as a classic add-in.
- `install=true` (default) also installs it for the current Revit version. The new tab shows after a Revit restart.
- Each build goes into a new folder, so packaging again while an older build is loaded never hits a locked file.
- The add-in has its own small runtime (`ScriptContext`, transactions, result dialog). It does not depend on RevitMCPGraphQL.

Example conversation: *"Count doors per level"* → the AI writes and tests C# (`execute_csharp`, dry run) → *"keep it"* → `save_script` → *"put it on the ribbon"* → `pin_script_to_ribbon` → *"make an add-in QuantityTools with my 3 scripts for the team"* → `package_addin`.

GraphQL equivalents: `executeCode(code, transactionMode, transactionName, argsJson)` and `executeAssembly(assemblyPath, typeName, methodName, argsJson, transactionMode, transactionName)`, both returning `{ success result output error errorType stackTrace compileErrors warnings transaction durationMs }`.

> Code runs with your Revit's full rights (file system, network…). Only connect MCP clients you trust, or set `REVIT_MCP_ALLOW_CODE=0`.

## GraphQL API (selection)
Queries: `health`, `document`, `projectInfo`, `modelHealth`, `categories`, `elements`, `elementsById`, `elementsInBoundingBox`, `elementTypes`, `elementRelationship`, `families`, `familyTypes`, `familyInstances`, `rooms`, `levels`, `views`, `sheets`, `schedules`, `grids`, `materials`, `worksets`, `phases`, `designOptions`, `links`, `warnings`, `units`, `coordinates`, `projectBasePoint`, `sharedBasePoint`, `basePoints`, `projectLocation`, `activeView`, `selection`.
Most take `documentId` (a RevitLinkInstance id) to query a linked model; list queries with `limit` also take `offset`.

Mutations: `setElementParameter`, `setElementParametersBatch`, `setElementType`, `moveElements`, `rotateElements`, `deleteElements` (returns deleted ids), `createFamilyInstance` (`levelId`, `hostId`, `structuralType`), `duplicateView` (`withDetailing`, `asDependent`, `newName`), `createSheet`, `selectElements`, `exportSchedulesToExcel`, `importScheduleFromExcel`, `executeCode`, `executeAssembly`, `pinScriptToRibbon` (create or partial update), `unpinScriptFromRibbon`, `clearRibbon`, `reloadRibbon`, `runRibbonButton`, `ribbonButtons`, `packageAddin`.

The full SDL is served at `GET http://localhost:<port>/schema`.

```graphql
query { elements(categoryName: "Walls", limit: 20, parameterNames: ["Length", "Comments"]) { id name parameters } }
mutation { setElementParameter(elementId: 123456, parameterName: "Comments", value: "checked") }
```

## Troubleshooting
- **`revit_status` says it cannot reach Revit**: open a project in Revit and close any open dialogs. Check `%LOCALAPPDATA%\RevitMCPGraphQL\servers\` for a `<pid>.json` file, and open `http://localhost:<port>/health`.
- **A request times out**: Revit only processes requests when it is idle. Close modal dialogs or finish the running command.
- **HTTP 401**: the request is missing the token. Send the `X-Revit-MCP-Token` header, using the token from the discovery file.
- **MCP error -32000 / connection closed**: use the full `python.exe` path, and run `py -m pip install -r python-mcp/requirements.txt`.

## Project structure
- `RevitMCPGraphQL/Server/`: HttpListener host, lifecycle and discovery file
- `RevitMCPGraphQL/GraphQL/Queries`, `Executes`: one contributor class per query or mutation; `Types`, `Models`: GraphQL types and DTOs
- `RevitMCPGraphQL/Scripting/`: Roslyn compiler, collectible assembly loader, parameter binding, result serializer, runner (transactions, console capture), script library, add-in packager (`Templates/PackageRuntime.template`)
- `RevitMCPGraphQL/Ribbon/`: script buttons on the ribbon (`ScriptRibbon`, one command class per slot)
- `scripts/`: example scripts (each `.cs` file is an MCP tool)
- `RevitMCPGraphQL/RevitUtils/`: `RevitDispatcher` (ExternalEvent queue), `RevitTx` (transactions and failure handling), `ParameterSetter`, `ElementDtoBuilder`, …
- `python-mcp/`: MCP stdio server (`revit_mcp_server.py`) and a sample client
- `TestRevitMCPGraphQL/`: integration tests against a running Revit (port and token auto-discovered; override with `GRAPHQL_BASE_URL` / `REVIT_MCP_TOKEN`)
- `installer/RevitMCPGraphQL.nsi`: NSIS script of the single-file installer; `build/package.ps1` builds it (add-ins + `revit-mcp.exe` via PyInstaller + makensis)
- `.github/workflows/`: `ci.yml` (build on every push) and `release.yml` (installer, `.mcpb`, PyPI and MCP Registry on a `v*` tag)
- `server.json`: MCP Registry entry; `installer/mcpb/manifest.json`: Claude Desktop extension manifest; `python-mcp/pyproject.toml`: PyPI package

## License
MIT — © chuongmep.com
