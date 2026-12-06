<h1 align="center">RevitMCPGraphQL</h1>

<p align="center">
  Let Claude (or any MCP client) read and edit the Autodesk Revit model you have open:<br>
  ask questions, change parameters, export schedules, run C# scripts and turn them into ribbon buttons.
</p>

<p align="center">
  <a href="https://github.com/GraphBIM/RevitMCPGraphQL/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/GraphBIM/RevitMCPGraphQL?label=release&color=2ea44f"></a>
  <a href="https://github.com/GraphBIM/RevitMCPGraphQL/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/GraphBIM/RevitMCPGraphQL/total?label=downloads&color=2ea44f"></a>
  <a href="https://pypi.org/project/revit-mcp-graphql/"><img alt="PyPI" src="https://img.shields.io/pypi/v/revit-mcp-graphql?label=PyPI&color=3775A9"></a>
  <a href="https://pypi.org/project/revit-mcp-graphql/"><img alt="PyPI downloads" src="https://img.shields.io/pypi/dm/revit-mcp-graphql?label=PyPI%20downloads&color=3775A9"></a>
  <br>
  <a href="https://github.com/GraphBIM/RevitMCPGraphQL/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/GraphBIM/RevitMCPGraphQL/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/GraphBIM/RevitMCPGraphQL/actions/workflows/release.yml"><img alt="Release build" src="https://github.com/GraphBIM/RevitMCPGraphQL/actions/workflows/release.yml/badge.svg"></a>
  <img alt="Revit 2024–2027" src="https://img.shields.io/badge/Revit-2024%E2%80%932027-0696D7">
  <img alt="Windows" src="https://img.shields.io/badge/platform-Windows-0078D6">
  <a href="https://registry.modelcontextprotocol.io/v0/servers?search=io.github.GraphBIM/revit-mcp-graphql"><img alt="MCP Registry" src="https://img.shields.io/badge/MCP%20Registry-io.github.GraphBIM%2Frevit--mcp--graphql-6E56CF"></a>
  <a href="#license"><img alt="License MIT" src="https://img.shields.io/badge/license-MIT-lightgrey"></a>
</p>

<p align="center">
  <a href="https://github.com/GraphBIM/RevitMCPGraphQL/releases/latest"><b>⬇ Download Setup.exe</b></a> ·
  <a href="#install">Install</a> ·
  <a href="#what-to-ask">What to ask</a> ·
  <a href="#scripts-and-ribbon-buttons">Scripts</a> ·
  <a href="#troubleshooting">Troubleshooting</a>
</p>

![](./docs/Code_jYTcsr1iMW.png)

![](./docs/Code_FbfvteDnxI.png)

## Packages

| Package | Use it for | Get it |
|---|---|---|
| **`RevitMCPGraphQL-<version>-Setup.exe`** | Start here. Installs the Revit add-in and the MCP server, and registers it in Claude Desktop and Claude Code | [GitHub Releases](https://github.com/GraphBIM/RevitMCPGraphQL/releases/latest) |
| `RevitMCPGraphQL-<version>.mcpb` | One-click Claude Desktop extension (MCP server only) | [GitHub Releases](https://github.com/GraphBIM/RevitMCPGraphQL/releases/latest) |
| `revit-mcp-graphql` | MCP server for any client: `uvx revit-mcp-graphql` | [PyPI](https://pypi.org/project/revit-mcp-graphql/) |
| `io.github.GraphBIM/revit-mcp-graphql` | Listing for registry-aware MCP clients and directories | [MCP Registry](https://registry.modelcontextprotocol.io/v0/servers?search=io.github.GraphBIM/revit-mcp-graphql) |

Revit always needs the add-in, which only `Setup.exe` installs. The other packages give you other ways to start the MCP server.

## Install

1. Download **`RevitMCPGraphQL-<version>-Setup.exe`** from [Releases](https://github.com/GraphBIM/RevitMCPGraphQL/releases/latest) and run it. You don't need admin rights or Python.
   If SmartScreen warns, click *More info › Run anyway* (the file is not code-signed).
2. Restart Claude Desktop (quit it from the tray icon).
3. Open a project in Revit 2024–2027 and ask Claude: *"How many walls are in the model?"*

The installer adds the Revit add-in and registers the MCP server in Claude Desktop and Claude Code.
To update, run a newer Setup.exe. To uninstall, use *Windows Settings › Apps*.

**Other MCP clients** (VS Code, Cursor, Cline…): use the command `%LOCALAPPDATA%\Programs\RevitMCPGraphQL\revit-mcp.exe`, or `uvx revit-mcp-graphql`:
```json
{ "mcpServers": { "revit": { "command": "uvx", "args": ["revit-mcp-graphql"] } } }
```

## What to ask

- *"List all doors on Level 1 with their Mark and Fire Rating"*
- *"Which rooms are not enclosed? Select them in Revit"*
- *"Total wall area and volume per wall type"*
- *"Set Comments = 'checked' on every wall of type Generic - 200mm"*
- *"Export the Door Schedule to C:\Temp\doors.xlsx"*, edit it in Excel, then *"import it back"*
- *"Write a script that renumbers sheets, test it, then put it on the ribbon"*

## What it can do

| Area | Tools |
|---|---|
| Model | overview, warnings, categories, levels, materials, views, sheets, schedules |
| Elements | filter by category / family / type / level / view, parameters, bounding box, by id, by region |
| Rooms | area, level, boundaries, elements inside |
| Edit | set parameters (one or batch, with units like `"3000 mm"`), change type, move, rotate, delete, place families, duplicate views, create sheets, select in Revit |
| Excel | export schedules, import edited values back |
| Code | `execute_csharp` (C# run inside Revit), `run_dll` (your own DLL, hot reload), saved scripts |
| Ribbon | pin a script as a button, update or remove it without restarting Revit, package scripts as a standalone add-in |
| Large results | stored to a file and summarized instead of filling the chat |
| Anything else | `graphql_query` and `get_schema` |

Every edit is a single undoable step named `MCP: …`. If an edit fails it is rolled back, and the AI gets Revit's error message. Revit warnings never open a dialog that would block the session.

## Scripts and ribbon buttons

1. The AI writes C# and tests it with `execute_csharp`. It can use `transaction="rollback"` for a dry run.
2. `save_script` keeps it in `Documents\RevitMCPGraphQL\scripts\`. Each script becomes a new tool named `script_<name>`.
3. `pin_script_to_ribbon` adds a button in the **MCP Scripts** tab. Anyone can click it without AI. Ctrl+click opens the script to edit it.
4. `package_addin` compiles scripts into a standalone add-in you can share with your team. It doesn't need MCP to run.

Script header:
```csharp
// @description Wall quantities grouped by wall type
// @transaction none
// @param levelName: string, optional - only walls on this level
var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>();
return walls.GroupBy(w => w.WallType.Name).Select(g => new { type = g.Key, count = g.Count() });
```

## Large results

Results larger than about 20,000 characters are saved to `Documents\RevitMCPGraphQL\results\`. The AI gets a short summary instead: row count, columns, sample rows and stats. It then uses `summarize_result` (group and sum), `read_result` (filter and page) or `export_result` (CSV) without querying Revit again. Use `limit=0` to fetch every element.

## Settings

Set these as environment variables before you start Revit or the MCP client. All are optional.

| Variable | Default | Effect |
|---|---|---|
| `REVIT_MCP_ALLOW_CODE` | `1` | `0` turns off running C# and DLLs |
| `REVIT_MCP_PORT` | auto (5000+) | preferred port of the add-in |
| `REVIT_MCP_TIMEOUT_SECONDS` | `120` | how long a request waits for Revit to be free before it is cancelled |
| `REVIT_MCP_MAX_RUN_SECONDS` | `600` | how long a started request may run |
| `REVIT_GRAPHQL_TIMEOUT` | `780` | MCP server timeout. Keep it above the two values above added together |
| `REVIT_MCP_DATA_DIR` | `Documents\RevitMCPGraphQL` | where scripts, ribbon buttons, packages and results are kept |

## Troubleshooting

- **Claude can't reach Revit**: open a project in Revit and close any open dialogs. Revit answers only when it is idle.
- **The new tools don't show up**: fully quit and restart Claude Desktop.
- **A request times out**: finish the running Revit command or close the dialog, then ask again. A long job that has already started keeps running and is not repeated.

## Security

The add-in listens on localhost only. It requires a per-session token that only your Windows user can read, and it rejects requests coming from browsers. The AI can edit the model and run code with your Revit's rights, so connect only MCP clients you trust. Set `REVIT_MCP_ALLOW_CODE=0` to turn off code execution.

## Development

```powershell
dotnet build RevitMCPGraphQL/RevitMCPGraphQL.csproj -c "Debug R27"   # builds and deploys the add-in (close Revit first)
py -m pip install -r python-mcp/requirements.txt                    # this repo's .mcp.json then runs the server for Claude Code
./build/package.ps1 -Version 1.0.0 -Python py                       # Setup.exe + .mcpb in dist\ (needs .NET 8/10, Python 3.12, NSIS 3, Node)
```

Integration tests in `TestRevitMCPGraphQL/` need a running Revit. Server details are in [python-mcp/README.md](python-mcp/README.md).

**Release**: push a tag such as `git tag v1.2.0; git push origin v1.2.0`. The workflow then:
- publishes `Setup.exe` and the `.mcpb` on GitHub Releases;
- publishes the server to PyPI;
- publishes it to the MCP Registry as `io.github.GraphBIM/revit-mcp-graphql`.

## License

MIT — © chuongmep.com
