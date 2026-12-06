# Revit MCP server (Python)

`revit_mcp_server.py` is an MCP stdio server built on the official MCP Python SDK. It exposes the Revit model as AI tools by calling the GraphQL endpoint that the RevitMCPGraphQL add-in hosts inside Revit.

```powershell
py -m pip install -r requirements.txt
py revit_mcp_server.py            # speaks MCP over stdio; normally your MCP client starts it
```

The Revit endpoint is found automatically: from `REVIT_GRAPHQL_URL` if set, otherwise from the discovery files the add-in writes to `%LOCALAPPDATA%\RevitMCPGraphQL\servers\`, otherwise by probing ports 5000–5010.
The session token is read from the same discovery file (or `REVIT_MCP_TOKEN`) and sent as `X-Revit-MCP-Token`.

| Variable | Default | |
|---|---|---|
| `REVIT_GRAPHQL_URL` | auto | fixed endpoint |
| `REVIT_GRAPHQL_TIMEOUT` | 780 | per-request timeout (seconds). Keep it above the add-in's `REVIT_MCP_TIMEOUT_SECONDS` + `REVIT_MCP_MAX_RUN_SECONDS` so the add-in's precise answer arrives first |
| `REVIT_MCP_TOKEN` | from discovery file | token for a fixed `REVIT_GRAPHQL_URL` |
| `REVIT_MCP_DATA_DIR` | `Documents\RevitMCPGraphQL` | per-user data shared with the add-in (`scripts/`, `ribbon.json`, `packages/`). Set it for Revit too if you change it. Not `%APPDATA%`: Claude Desktop is an MSIX app, and its AppData writes go to a private folder Revit cannot see |
| `REVIT_MCP_SCRIPTS_DIR` | `Documents\RevitMCPGraphQL\scripts` | user script library (`save_script` writes here; `../scripts` examples are also loaded) |

`revit_mcp_server.cmd` installs missing dependencies (output goes to stderr, so the protocol channel stays clean) and then starts the server.

Client configuration and the tool list are in the [main README](../README.md#2-connect-an-ai-client).

`mcp_client.py` is a small example client: `MCPClient` talks MCP, and `RevitGraphQLClient()` calls GraphQL directly with the port and token discovered automatically.
