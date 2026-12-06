"""Revit MCP server (stdio) -- bridges MCP clients (Claude Desktop, Claude Code, VS Code, Cline...)
to the GraphQL endpoint hosted inside Revit by the RevitMCPGraphQL add-in.

Endpoint discovery (first match wins):
  1. REVIT_GRAPHQL_URL environment variable (e.g. http://localhost:5000/graphql)
  2. Discovery files written by the add-in: %LOCALAPPDATA%/RevitMCPGraphQL/servers/<pid>.json
     (newest live Revit session wins; use the `revit_status` / `use_revit_session` tools to pick another)
  3. Probe http://localhost:5000-5010/health

Units: Revit internal units are used for geometry (feet for length, radians internally).
Parameter values are read/written as display strings in project units (e.g. "3000 mm").

Environment:
  REVIT_GRAPHQL_URL       fixed endpoint (skips discovery)
  REVIT_GRAPHQL_TIMEOUT   request timeout in seconds (default 780, above the add-in limits)
"""

from __future__ import annotations

import glob
import json
import logging
import os
import sys
from typing import Any, Optional

import httpx

import result_store
from mcp.server.fastmcp import Context, FastMCP
from mcp.types import ToolAnnotations

# stdout is the MCP protocol channel: log to stderr only.
logging.basicConfig(level=logging.INFO, stream=sys.stderr, format="%(levelname)s %(name)s: %(message)s")
log = logging.getLogger("revit-mcp")

INSTRUCTIONS = """Tools to read and modify the Autodesk Revit model that is open on this computer.
Workflow tips:
- Start with `revit_status` (connection + active document) or `model_overview`.
- Prefer narrow queries: filter `elements` by category/family/type/level and request parameters only when needed
  (`parameter_names` keeps responses small). Page with `limit`/`offset`.
- Big answers are NOT returned inline: they are saved and you get a `storedResult` handle (rows, columns,
  sample, column stats). Work on it with `summarize_result` (counts/sums by group, on all rows),
  `read_result` (filtered pages, chosen columns) and `export_result` (CSV for the user) - don't re-query Revit.
  For whole-model statistics use limit=0 on `elements` / `family_instances` / `rooms`, then summarize_result.
- Category names: display names ("Walls", "Doors") or BuiltInCategory names ("OST_Walls"); `categories` lists them.
- Geometry (locations, bounding boxes, move vectors) is in Revit internal units: FEET. 1 m = 3.28084 ft.
- Parameter values are strings in project display units; when writing a number you may include a unit ("3000 mm").
- Type parameters belong to the type element: set them on the type id (`typeId`), not on the instance.
- Every modification is one undoable Revit transaction (Ctrl+Z in Revit). Confirm destructive edits with the user.
- For anything not covered by a tool, read `get_schema` and use `graphql_query`.
- No tool fits? Write C# with `execute_csharp` (test with transaction="rollback" first).
- Reuse: `save_script` stores tested code in the user's library (becomes tool script_<name>);
  `pin_script_to_ribbon` adds a Revit ribbon button for it (usable without AI);
  `package_addin` compiles scripts into a standalone add-in that can be shared with colleagues.
"""

mcp = FastMCP("revit", instructions=INSTRUCTIONS)

# Longer than the add-in's own limits (120 s to start + 600 s to run): the add-in answers first, with a precise
# message (cancelled before it started, or still running). This only catches a Revit that stopped answering.
TIMEOUT = float(os.environ.get("REVIT_GRAPHQL_TIMEOUT", "780"))
_fixed_url: Optional[str] = os.environ.get("REVIT_GRAPHQL_URL") or None
_selected_url: Optional[str] = None
_selected_token: Optional[str] = None

READ = ToolAnnotations(readOnlyHint=True, openWorldHint=False)
WRITE = ToolAnnotations(readOnlyHint=False, destructiveHint=False, openWorldHint=False)
DESTRUCTIVE = ToolAnnotations(readOnlyHint=False, destructiveHint=True, openWorldHint=False)


class RevitError(RuntimeError):
    pass


# --------------------------------------------------------------------------------------------
# Endpoint discovery
# --------------------------------------------------------------------------------------------

def _discovery_dir() -> str:
    base = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")
    return os.path.join(base, "RevitMCPGraphQL", "servers")


def _pid_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    if sys.platform == "win32":
        import ctypes

        kernel32 = ctypes.windll.kernel32
        handle = kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
        if not handle:
            return False
        try:
            code = ctypes.c_ulong()
            kernel32.GetExitCodeProcess(handle, ctypes.byref(code))
            return code.value == 259  # STILL_ACTIVE
        finally:
            kernel32.CloseHandle(handle)
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def _discovered_sessions() -> list[dict[str, Any]]:
    sessions = []
    for path in glob.glob(os.path.join(_discovery_dir(), "*.json")):
        try:
            with open(path, encoding="utf-8-sig") as f:
                info = json.load(f)
        except Exception:
            continue
        if not info.get("url"):
            continue
        if not _pid_alive(int(info.get("pid") or 0)):
            # stale file from a crashed Revit session
            try:
                os.remove(path)
            except OSError:
                pass
            continue
        sessions.append(info)
    sessions.sort(key=lambda s: s.get("startedAt") or "", reverse=True)
    return sessions


async def _probe(client: httpx.AsyncClient, url: str) -> bool:
    health = url.rsplit("/graphql", 1)[0] + "/health"
    try:
        r = await client.get(health, timeout=2.0)
        return r.status_code == 200 and "Revit" in r.text
    except Exception:
        return False


def _token_for(url: str) -> Optional[str]:
    """The API token of the Revit session serving `url` (from its discovery file), or REVIT_MCP_TOKEN."""
    env = os.environ.get("REVIT_MCP_TOKEN")
    if env:
        return env
    for s in _discovered_sessions():
        if s.get("url", "").rstrip("/") == url.rstrip("/"):
            return s.get("token")
    return None


def _headers() -> dict[str, str]:
    return {"X-Revit-MCP-Token": _selected_token} if _selected_token else {}


async def _resolve_url(client: httpx.AsyncClient) -> str:
    global _selected_url, _selected_token
    if _fixed_url:
        _selected_token = _token_for(_fixed_url)
        return _fixed_url
    if _selected_url and await _probe(client, _selected_url):
        _selected_token = _token_for(_selected_url)
        return _selected_url
    for s in _discovered_sessions():
        if await _probe(client, s["url"]):
            _selected_url, _selected_token = s["url"], s.get("token")
            return _selected_url
    for port in range(5000, 5011):
        url = f"http://localhost:{port}/graphql"
        if await _probe(client, url):
            _selected_url, _selected_token = url, _token_for(url)
            return url
    raise RevitError(
        "Cannot reach Revit. Open Revit with a project: the RevitMCPGraphQL add-in starts the server automatically "
        "(or click Add-Ins > MCP GraphQL > Start). If Revit shows a dialog, close it first."
    )


# --------------------------------------------------------------------------------------------
# GraphQL transport
# --------------------------------------------------------------------------------------------

async def gql(query: str, variables: Optional[dict[str, Any]] = None) -> Any:
    """Execute GraphQL and return `data`, raising RevitError with the server's messages on failure."""
    global _selected_url
    payload: dict[str, Any] = {"query": query}
    if variables:
        payload["variables"] = {k: v for k, v in variables.items() if v is not None}
    async with httpx.AsyncClient(timeout=TIMEOUT) as client:
        url = await _resolve_url(client)
        try:
            r = await client.post(url, json=payload, headers=_headers())
        except httpx.TimeoutException:
            raise RevitError(
                f"Revit did not answer within {TIMEOUT:.0f}s. The request may still be running there: do not resend a "
                "change. Ask the user to check Revit, or narrow the query (limit, filters)."
            )
        except httpx.HTTPError as ex:
            _selected_url = None
            raise RevitError(f"Connection to Revit failed ({ex}). Is Revit still open?")
    if r.status_code == 401:
        raise RevitError("Revit rejected the request (invalid token). Restart this MCP server, or set REVIT_MCP_TOKEN "
                         "to the token in %LOCALAPPDATA%/RevitMCPGraphQL/servers/<pid>.json.")
    try:
        body = r.json()
    except ValueError:
        raise RevitError(f"Invalid response from Revit (HTTP {r.status_code}): {r.text[:300]}")
    errors = body.get("errors")
    if errors:
        msgs = "; ".join(e.get("message", str(e)) for e in errors)
        if body.get("data") and any(v is not None for v in body["data"].values()):
            # partial success: keep data, surface errors
            return {"data": body["data"], "errors": msgs}
        raise RevitError(msgs)
    return body.get("data")


def _page(items: Optional[list], limit: Optional[int], offset: int = 0) -> dict[str, Any]:
    """Client-side paging for list fields that have no server-side limit."""
    items = items or []
    total = len(items)
    end = total if not limit else offset + limit
    page = items[offset:end]
    out: dict[str, Any] = {"total": total, "count": len(page), "items": page}
    if end < total:
        out["next_offset"] = end
    return result_store.offer(out, sys._getframe(1).f_code.co_name)


def _list_result(items: Optional[list], limit: Optional[int], offset: int) -> dict[str, Any]:
    """Wrap a server-paged list with paging hints."""
    items = items or []
    out: dict[str, Any] = {"count": len(items), "offset": offset, "items": items}
    if limit and len(items) >= limit:
        out["next_offset"] = offset + len(items)
    return result_store.offer(out, sys._getframe(1).f_code.co_name)


def _element_fields(include_parameters: bool, include_bbox: bool) -> str:
    fields = "id uniqueId name categoryName typeId"
    if include_parameters:
        fields += " parameters"
    if include_bbox:
        fields += " bbox { minX minY minZ maxX maxY maxZ }"
    return fields


# --------------------------------------------------------------------------------------------
# Session / meta tools
# --------------------------------------------------------------------------------------------

@mcp.tool(annotations=READ)
async def revit_status() -> dict[str, Any]:
    """Check the connection to Revit: endpoint, running Revit sessions, active document and active view."""
    sessions = [{k: v for k, v in s.items() if k != "token"} for s in _discovered_sessions()]
    data = await gql("{ health document { title pathName isFamilyDocument } activeView { id name viewType } }")
    return {"endpoint": _fixed_url or _selected_url, "revitSessions": sessions, **(data or {})}


@mcp.tool(annotations=READ)
async def use_revit_session(pid: Optional[int] = None, url: Optional[str] = None) -> dict[str, Any]:
    """Choose which Revit session to talk to when several are open (by process id from revit_status, or by URL)."""
    global _selected_url, _fixed_url
    if url:
        _fixed_url, _selected_url = None, url
    elif pid is not None:
        match = [s for s in _discovered_sessions() if int(s.get("pid", 0)) == pid]
        if not match:
            raise RevitError(f"No running Revit session with pid {pid}. Sessions: {_discovered_sessions()}")
        _fixed_url, _selected_url = None, match[0]["url"]
    else:
        raise RevitError("Pass pid or url.")
    return await revit_status()


@mcp.tool(annotations=READ)
async def get_schema(type_name: Optional[str] = None) -> str:
    """Return the GraphQL schema (SDL) of the Revit server, to build custom queries for `graphql_query`.
    Pass type_name (e.g. 'Query', 'Mutation', 'Room') to get only that type."""
    async with httpx.AsyncClient(timeout=TIMEOUT) as client:
        url = await _resolve_url(client)
        r = await client.get(url.rsplit("/graphql", 1)[0] + "/schema", headers=_headers())
        r.raise_for_status()
        sdl = r.text
    # drop the giant BuiltInCategory enum unless explicitly requested
    if not type_name:
        import re

        sdl = re.sub(r"enum BuiltInCategoryEnum \{[\s\S]*?\}\n?", "enum BuiltInCategoryEnum { ...Revit BuiltInCategory names... }\n", sdl)
        return sdl
    import re

    m = re.search(r'((?:"""[\s\S]*?"""\s*)?(?:type|input|enum|scalar) ' + re.escape(type_name) + r'\b[^{]*\{[\s\S]*?\n\})', sdl)
    if not m:
        raise RevitError(f"Type '{type_name}' not found in schema.")
    return m.group(1)


@mcp.tool(annotations=ToolAnnotations(readOnlyHint=False, destructiveHint=True, openWorldHint=False))
async def graphql_query(query: str, variables: Optional[dict[str, Any]] = None) -> Any:
    """Run any GraphQL query or mutation against Revit (see `get_schema`). Mutations modify the model.
    On big models pass `limit`/`offset` to list fields. A large answer is saved as a stored result
    (see read_result / summarize_result) instead of being returned."""
    return result_store.offer(await gql(query, variables), "graphql", {"query": query[:500]})


# ---- Stored results: big answers are saved to a file and returned as a handle -----------------------------------

@mcp.tool(annotations=READ)
async def read_result(
    result_id: str,
    offset: int = 0,
    limit: int = 50,
    columns: Optional[list[str]] = None,
    where: Optional[dict[str, Any]] = None,
    sort_by: Optional[str] = None,
    descending: bool = False,
) -> Any:
    """Read rows of a stored result (returned as `storedResult` by a tool whose answer was too large), without
    asking Revit again. Rows are flat: nested fields become 'bbox.minX', 'parameters.Area'...
    columns: only these columns (keeps pages small). where: {"column": value} filters, case-insensitive:
    'Level 1', wildcards 'Basic Wall*', a list = any of, '>10' / '<=2.5' / '!=x' compare.
    Prefer summarize_result for counts and totals."""
    return result_store.read(result_id, offset, limit, columns, where, sort_by, descending)


@mcp.tool(annotations=READ)
async def summarize_result(
    result_id: str,
    group_by: Optional[list[str]] = None,
    sum: Optional[list[str]] = None,
    where: Optional[dict[str, Any]] = None,
    top: int = 100,
) -> Any:
    """Count rows of a stored result per group and add up numeric columns, computed on the full data
    (e.g. group_by=['categoryName','parameters.Level'], sum=['parameters.Area']). Values like '12.5 m²' count
    as numbers; the unit is reported. Use this instead of reading every row."""
    return result_store.summarize(result_id, group_by, sum, where, top)


@mcp.tool(annotations=WRITE)
async def export_result(
    result_id: str,
    columns: Optional[list[str]] = None,
    where: Optional[dict[str, Any]] = None,
    path: Optional[str] = None,
) -> Any:
    """Write a stored result as a CSV file the user can open in Excel (UTF-8). Default location:
    Documents/RevitMCPGraphQL/results/<id>.csv. Give the user the path."""
    return result_store.export_csv(result_id, columns, where, path)


@mcp.tool(annotations=READ)
async def list_results(limit: int = 30) -> Any:
    """Stored results, newest first (kept 7 days)."""
    return result_store.list_stored(limit)


FETCH_ALL_PAGE = int(os.environ.get("REVIT_MCP_FETCH_PAGE", "1000"))


async def _fetch_all(query: str, variables: dict[str, Any], field: str) -> list:
    """Every item of a paged list field, read in pages: each request stays short, so Revit stays responsive
    between pages and no single request hits the time limit."""
    items: list = []
    offset = 0
    while True:
        data = await gql(query, {**variables, "l": FETCH_ALL_PAGE, "o": offset})
        page = data[field] or []
        items.extend(page)
        if len(page) < FETCH_ALL_PAGE:
            return items
        offset += len(page)


# --------------------------------------------------------------------------------------------
# Model information
# --------------------------------------------------------------------------------------------

@mcp.tool(annotations=READ)
async def model_overview(document_id: Optional[int] = None) -> Any:
    """Summary of the active model (or a linked model by RevitLinkInstance id): document, project info,
    health metrics (warnings, rooms, views, imports, links, in-place families...) and levels."""
    q = """query($d:ID){
      document(documentId:$d){ title pathName isFamilyDocument }
      projectInfo(documentId:$d){ projectName projectNumber organizationName buildingName }
      modelHealth(documentId:$d){ warnings elementsTotal roomsTotal roomsPlaced roomsUnplaced areasTotal areasUnplaced
        levels phases viewsTotal viewsOnSheet viewsNotOnSheet viewTemplatesUsed importInstances linkedImports
        revitLinksTotal revitLinksLoaded revitLinksUnloaded inPlaceFamilies groups designOptions designOptionSets
        worksets workshared }
      levels(documentId:$d){ id name elevation }
    }"""
    return await gql(q, {"d": document_id})


@mcp.tool(annotations=READ)
async def active_view_and_selection() -> Any:
    """The active view and the ids of the elements currently selected by the user in Revit."""
    return await gql("{ activeView { id name viewType isTemplate } selection }")


@mcp.tool(annotations=READ)
async def categories(limit: int = 200, offset: int = 0, document_id: Optional[int] = None) -> Any:
    """List categories of the document (name, builtInCategory, type). Useful to find valid category names."""
    q = "query($l:Int,$o:Int,$d:ID){ categories(limit:$l, offset:$o, documentId:$d){ id name builtInCategory categoryType } }"
    data = await gql(q, {"l": limit, "o": offset, "d": document_id})
    return _list_result(data["categories"], limit, offset)


@mcp.tool(annotations=READ)
async def elements(
    category: Optional[str] = None,
    family_name: Optional[str] = None,
    type_name: Optional[str] = None,
    level_id: Optional[int] = None,
    in_active_view: bool = False,
    include_parameters: bool = False,
    parameter_names: Optional[list[str]] = None,
    include_type_parameters: bool = False,
    include_bbox: bool = False,
    numeric_values: bool = False,
    limit: int = 100,
    offset: int = 0,
    document_id: Optional[int] = None,
) -> Any:
    """Find model elements (instances). Filters: category ('Walls' / 'OST_Walls'), family_name, type_name, level_id,
    in_active_view. Set include_parameters (optionally restricted with parameter_names) to get parameter values,
    include_bbox for bounding boxes (feet). numeric_values=True returns numbers without unit symbols.
    limit=0 reads ALL matching items (in pages, Revit stays responsive); a big answer comes back as a stored result."""
    want_params = include_parameters or bool(parameter_names)
    q = (
        "query($c:String,$f:String,$t:String,$lv:ID,$av:Boolean,$l:Int,$o:Int,$d:ID,$u:Boolean,$tp:Boolean,$pn:[String]){"
        " elements(categoryName:$c, familyName:$f, typeName:$t, levelId:$lv, inActiveView:$av, limit:$l, offset:$o,"
        " documentId:$d, isUnit:$u, isIncludeTypeParams:$tp, parameterNames:$pn){ "
        + _element_fields(want_params, include_bbox)
        + " } }"
    )
    variables = {
        "c": category, "f": family_name, "t": type_name, "lv": level_id, "av": in_active_view,
        "d": document_id, "u": not numeric_values, "tp": include_type_parameters, "pn": parameter_names,
    }
    if limit <= 0:
        items = await _fetch_all(q, variables, "elements")
        return result_store.offer({"count": len(items), "items": items}, "elements",
                                  {"filters": {k: v for k, v in variables.items() if v not in (None, False)}})
    data = await gql(q, {**variables, "l": limit, "o": offset})
    return _list_result(data["elements"], limit, offset)


@mcp.tool(annotations=READ)
async def elements_by_id(
    element_ids: list[int],
    include_parameters: bool = True,
    parameter_names: Optional[list[str]] = None,
    include_type_parameters: bool = False,
    include_bbox: bool = True,
    numeric_values: bool = False,
    document_id: Optional[int] = None,
) -> Any:
    """Get elements (instances or types) by id, with their parameters and bounding box (feet)."""
    q = (
        "query($ids:[ID],$d:ID,$u:Boolean,$tp:Boolean,$pn:[String]){ elementsById(ids:$ids, documentId:$d, isUnit:$u,"
        " isIncludeTypeParams:$tp, parameterNames:$pn){ " + _element_fields(include_parameters, include_bbox) + " } }"
    )
    data = await gql(q, {"ids": element_ids, "d": document_id, "u": not numeric_values,
                         "tp": include_type_parameters, "pn": parameter_names})
    return data["elementsById"]


@mcp.tool(annotations=READ)
async def elements_in_bounding_box(
    min_x: float, min_y: float, min_z: float, max_x: float, max_y: float, max_z: float,
    include_parameters: bool = False,
    parameter_names: Optional[list[str]] = None,
    limit: int = 100,
    offset: int = 0,
    document_id: Optional[int] = None,
) -> Any:
    """Elements whose bounding box intersects the given box. Coordinates in FEET (Revit internal units)."""
    want_params = include_parameters or bool(parameter_names)
    q = (
        "query($a:Float!,$b:Float!,$c:Float!,$x:Float!,$y:Float!,$z:Float!,$l:Int,$o:Int,$d:ID,$pn:[String]){"
        " elementsInBoundingBox(minX:$a,minY:$b,minZ:$c,maxX:$x,maxY:$y,maxZ:$z,limit:$l,offset:$o,documentId:$d,"
        " parameterNames:$pn){ " + _element_fields(want_params, True) + " } }"
    )
    data = await gql(q, {"a": min_x, "b": min_y, "c": min_z, "x": max_x, "y": max_y, "z": max_z,
                         "l": limit, "o": offset, "d": document_id, "pn": parameter_names})
    return _list_result(data["elementsInBoundingBox"], limit, offset)


@mcp.tool(annotations=READ)
async def element_relationship(element_id: int, document_id: Optional[int] = None) -> Any:
    """Host, super-component, dependent and joined element ids of an element."""
    q = "query($id:ID!,$d:ID){ elementRelationship(elementId:$id, documentId:$d){ elementId superComponentId hostId dependentIds joinedIds } }"
    return (await gql(q, {"id": element_id, "d": document_id}))["elementRelationship"]


@mcp.tool(annotations=READ)
async def element_types(
    category: Optional[str] = None,
    name_contains: Optional[str] = None,
    include_parameters: bool = False,
    parameter_names: Optional[list[str]] = None,
    limit: int = 100,
    offset: int = 0,
    document_id: Optional[int] = None,
) -> Any:
    """All element types (wall types, floor types, family symbols...). Filter by category and/or name substring."""
    fields = "id name categoryName" + (" parameters { name value }" if include_parameters or parameter_names else "")
    q = "query($d:ID,$pn:[String]){ elementTypes(documentId:$d, parameterNames:$pn){ " + fields + " } }"
    items = (await gql(q, {"d": document_id, "pn": parameter_names}))["elementTypes"] or []
    if category:
        c = category.lower().removeprefix("ost_")
        items = [i for i in items if (i.get("categoryName") or "").lower() == c]
    if name_contains:
        n = name_contains.lower()
        items = [i for i in items if n in (i.get("name") or "").lower()]
    return _page(items, limit, offset)


@mcp.tool(annotations=READ)
async def family_types(
    category: Optional[str] = None,
    family_name: Optional[str] = None,
    include_parameters: bool = False,
    limit: int = 100,
    offset: int = 0,
    document_id: Optional[int] = None,
) -> Any:
    """Loadable family types (FamilySymbols) - the `symbol_id` needed by create_family_instance."""
    fields = "id name familyName categoryName" + (" parameters" if include_parameters else "")
    q = "query($c:String,$f:String,$l:Int,$o:Int,$d:ID){ familyTypes(categoryName:$c, familyName:$f, limit:$l, offset:$o, documentId:$d){ " + fields + " } }"
    data = await gql(q, {"c": category, "f": family_name, "l": limit, "o": offset, "d": document_id})
    return _list_result(data["familyTypes"], limit, offset)


@mcp.tool(annotations=READ)
async def families(category: Optional[str] = None, limit: int = 100, offset: int = 0, document_id: Optional[int] = None) -> Any:
    """Loaded families, optionally filtered by category."""
    q = "query($c:String,$l:Int,$o:Int,$d:ID){ families(categoryName:$c, limit:$l, offset:$o, documentId:$d){ id name categoryName } }"
    data = await gql(q, {"c": category, "l": limit, "o": offset, "d": document_id})
    return _list_result(data["families"], limit, offset)


@mcp.tool(annotations=READ)
async def family_instances(
    category: Optional[str] = None,
    family_name: Optional[str] = None,
    type_name: Optional[str] = None,
    include_parameters: bool = False,
    limit: int = 100,
    offset: int = 0,
    document_id: Optional[int] = None,
) -> Any:
    """Placed family instances (doors, windows, furniture, equipment...) with family/type/level.
    limit=0 reads ALL matching items (in pages, Revit stays responsive); a big answer comes back as a stored result."""
    fields = "id name familyName typeName categoryName levelId" + (" parameters { name value }" if include_parameters else "")
    q = ("query($c:String,$f:String,$t:String,$l:Int,$o:Int,$d:ID){ familyInstances(categoryName:$c, familyName:$f,"
         " typeName:$t, limit:$l, offset:$o, documentId:$d){ " + fields + " } }")
    variables = {"c": category, "f": family_name, "t": type_name, "d": document_id}
    if limit <= 0:
        items = await _fetch_all(q, variables, "familyInstances")
        return result_store.offer({"count": len(items), "items": items}, "family_instances",
                                  {"filters": {k: v for k, v in variables.items() if v}})
    data = await gql(q, {**variables, "l": limit, "o": offset})
    return _list_result(data["familyInstances"], limit, offset)


@mcp.tool(annotations=READ)
async def rooms(
    include_parameters: bool = False,
    include_boundaries: bool = False,
    include_elements_inside: bool = False,
    limit: int = 100,
    offset: int = 0,
    document_id: Optional[int] = None,
) -> Any:
    """Rooms with number, name, area (project units) and level. Boundaries (feet) and elements located inside
    each room are expensive: request them only when needed. limit=0 reads ALL matching items (in pages, Revit stays responsive); a big answer comes back as a stored result."""
    fields = "id number name area areaInternal levelName levelId"
    if include_parameters:
        fields += " parameters"
    if include_boundaries:
        fields += " boundaries bbox { minX minY minZ maxX maxY maxZ }"
    if include_elements_inside:
        fields += " elementsInside"
    q = "query($l:Int,$o:Int,$d:ID){ rooms(limit:$l, offset:$o, documentId:$d){ " + fields + " } }"
    if limit <= 0:
        items = await _fetch_all(q, {"d": document_id}, "rooms")
        return result_store.offer({"count": len(items), "items": items}, "rooms")
    data = await gql(q, {"l": limit, "o": offset, "d": document_id})
    return _list_result(data["rooms"], limit, offset)


@mcp.tool(annotations=READ)
async def levels(include_parameters: bool = False, document_id: Optional[int] = None) -> Any:
    """Levels with elevation (feet)."""
    fields = "id name elevation" + (" parameters { name value }" if include_parameters else "")
    return (await gql("query($d:ID){ levels(documentId:$d){ " + fields + " } }", {"d": document_id}))["levels"]


@mcp.tool(annotations=READ)
async def views(
    view_type: Optional[str] = None,
    include_templates: bool = False,
    limit: int = 200,
    offset: int = 0,
    document_id: Optional[int] = None,
) -> Any:
    """Views (plans, sections, 3D, schedules...). view_type e.g. FloorPlan, CeilingPlan, Section, Elevation, ThreeD, DraftingView, Legend."""
    q = ("query($t:String,$tp:Boolean,$l:Int,$o:Int,$d:ID){ views(viewType:$t, includeTemplates:$tp, limit:$l, offset:$o,"
         " documentId:$d){ id name viewType isTemplate } }")
    data = await gql(q, {"t": view_type, "tp": include_templates, "l": limit, "o": offset, "d": document_id})
    return _list_result(data["views"], limit, offset)


@mcp.tool(annotations=READ)
async def sheets(limit: int = 200, offset: int = 0, document_id: Optional[int] = None) -> Any:
    """Sheets with number, name and the views placed on them."""
    items = (await gql("query($d:ID){ sheets(documentId:$d){ id sheetNumber name placedViews } }", {"d": document_id}))["sheets"]
    return _page(items, limit, offset)


@mcp.tool(annotations=READ)
async def schedules(document_id: Optional[int] = None) -> Any:
    """Schedules (id, name) - use with export_schedules_to_excel / import_schedule_from_excel."""
    return (await gql("query($d:ID){ schedules(documentId:$d){ id name isTemplate } }", {"d": document_id}))["schedules"]


@mcp.tool(annotations=READ)
async def warnings(limit: int = 100, offset: int = 0, document_id: Optional[int] = None) -> Any:
    """Model warnings (description + offending element ids), grouped count by description included."""
    items = (await gql("query($d:ID){ warnings(documentId:$d){ description elementIds } }", {"d": document_id}))["warnings"] or []
    counts: dict[str, int] = {}
    for w in items:
        counts[w.get("description") or ""] = counts.get(w.get("description") or "", 0) + 1
    out = _page(items, limit, offset)
    out["byDescription"] = dict(sorted(counts.items(), key=lambda kv: -kv[1]))
    return out


@mcp.tool(annotations=READ)
async def project_data(document_id: Optional[int] = None) -> Any:
    """Grids, materials, worksets, phases, design options, links, units, coordinates (base points) and location."""
    q = """query($d:ID){
      grids(documentId:$d){ id name }
      worksets(documentId:$d){ id name kind isOpen owner }
      phases(documentId:$d){ id name }
      designOptions(documentId:$d){ id name isPrimary }
      links{ id name path isLoaded }
      coordinates(documentId:$d){ projectBasePoint{ x y z } sharedBasePoint{ x y z } }
      projectLocation(documentId:$d){ siteName latitude longitude elevation }
      units(documentId:$d){ typeId name symbol }
    }"""
    return await gql(q, {"d": document_id})


@mcp.tool(annotations=READ)
async def materials(limit: int = 200, offset: int = 0, document_id: Optional[int] = None) -> Any:
    """Materials (name, class, appearance asset)."""
    q = "query($l:Int,$o:Int,$d:ID){ materials(limit:$l, offset:$o, documentId:$d){ id name class appearanceAssetName } }"
    data = await gql(q, {"l": limit, "o": offset, "d": document_id})
    return _list_result(data["materials"], limit, offset)


@mcp.tool(annotations=ToolAnnotations(readOnlyHint=False, destructiveHint=False, idempotentHint=True, openWorldHint=False))
async def select_elements(element_ids: list[int], zoom_to: bool = True) -> Any:
    """Highlight elements for the user by selecting them in Revit (and zooming the active view to them).
    An empty list clears the selection. Does not modify the model."""
    q = "mutation($ids:[ID!]!,$z:Boolean){ selectElements(elementIds:$ids, zoomTo:$z) }"
    return {"selected": (await gql(q, {"ids": element_ids, "z": zoom_to}))["selectElements"]}


# --------------------------------------------------------------------------------------------
# Modifications (each call = one undoable Revit transaction)
# --------------------------------------------------------------------------------------------

@mcp.tool(annotations=WRITE)
async def set_element_parameter(element_id: int, parameter_name: str, value: str) -> Any:
    """Set one parameter. value is a string: text as-is; numbers in project units or with unit ('3000 mm', "10'");
    Yes/No as 'true'/'false'; element-id parameters as an id. Errors explain read-only / unknown parameters."""
    q = "mutation($e:ID!,$p:String!,$v:String!){ setElementParameter(elementId:$e, parameterName:$p, value:$v) }"
    return await gql(q, {"e": element_id, "p": parameter_name, "v": value})


@mcp.tool(annotations=WRITE)
async def set_element_parameters_batch(updates: list[dict[str, Any]]) -> Any:
    """Set many parameters in ONE transaction (all-or-nothing).
    updates: [{"element_id": 123, "parameters": {"Mark": "A1", "Comments": "checked"}}, ...]"""
    inputs = []
    for u in updates:
        eid = u.get("element_id", u.get("elementId"))
        params = u.get("parameters") or {}
        if isinstance(params, dict):
            plist = [{"parameterName": k, "value": "" if v is None else str(v)} for k, v in params.items()]
        else:
            plist = [{"parameterName": p.get("parameterName") or p.get("name"), "value": str(p.get("value", ""))} for p in params]
        inputs.append({"elementId": eid, "parameters": plist})
    q = "mutation($i:[ElementParametersInput!]!){ setElementParametersBatch(inputs:$i) }"
    return await gql(q, {"i": inputs})


@mcp.tool(annotations=WRITE)
async def set_element_type(element_id: int, type_id: int) -> Any:
    """Change an element's type (e.g. swap wall type / door type). type_id must be a compatible type."""
    return await gql("mutation($e:ID!,$t:ID!){ setElementType(elementId:$e, typeId:$t) }", {"e": element_id, "t": type_id})


@mcp.tool(annotations=WRITE)
async def move_elements(element_ids: list[int], dx_feet: float, dy_feet: float, dz_feet: float = 0.0) -> Any:
    """Move elements by a vector in FEET (1 m = 3.28084 ft)."""
    q = "mutation($ids:[ID!]!,$t:VectorInput!){ moveElements(elementIds:$ids, translation:$t) }"
    return await gql(q, {"ids": element_ids, "t": {"x": dx_feet, "y": dy_feet, "z": dz_feet}})


@mcp.tool(annotations=WRITE)
async def rotate_elements(
    element_ids: list[int], angle_degrees: float,
    center_x_feet: float, center_y_feet: float, center_z_feet: float = 0.0,
    axis_x: float = 0.0, axis_y: float = 0.0, axis_z: float = 1.0,
) -> Any:
    """Rotate elements by angle_degrees (counter-clockwise) around an axis through the center point (feet).
    Default axis is vertical (Z)."""
    import math

    q = "mutation($ids:[ID!]!,$p:PointInput!,$a:VectorInput!,$ang:Float!){ rotateElements(elementIds:$ids, point:$p, axis:$a, angle:$ang) }"
    return await gql(q, {
        "ids": element_ids,
        "p": {"x": center_x_feet, "y": center_y_feet, "z": center_z_feet},
        "a": {"x": axis_x, "y": axis_y, "z": axis_z},
        "ang": math.radians(angle_degrees),
    })


@mcp.tool(annotations=DESTRUCTIVE)
async def delete_elements(element_ids: list[int]) -> Any:
    """Delete elements. Returns every deleted id, including dependents (hosted doors, tags...).
    Confirm with the user before deleting. Undo with Ctrl+Z in Revit."""
    data = await gql("mutation($ids:[ID!]!){ deleteElements(elementIds:$ids) }", {"ids": element_ids})
    deleted = data["deleteElements"] or []
    return {"deletedCount": len(deleted), "deletedIds": deleted}


@mcp.tool(annotations=WRITE)
async def create_family_instance(
    symbol_id: int, x_feet: float, y_feet: float, z_feet: float = 0.0,
    level_id: Optional[int] = None, host_id: Optional[int] = None, structural_type: Optional[str] = None,
) -> Any:
    """Place a family instance (symbol_id from family_types) at a point in FEET. Use level_id for level-based
    families; host_id to host doors/windows in a wall. structural_type: NonStructural|Beam|Brace|Column|Footing."""
    q = ("mutation($s:ID!,$p:PointInput!,$l:ID,$h:ID,$st:String){ createFamilyInstance(symbolId:$s, location:$p,"
         " levelId:$l, hostId:$h, structuralType:$st) }")
    data = await gql(q, {"s": symbol_id, "p": {"x": x_feet, "y": y_feet, "z": z_feet}, "l": level_id, "h": host_id, "st": structural_type})
    return {"elementId": data["createFamilyInstance"]}


@mcp.tool(annotations=WRITE)
async def duplicate_view(view_id: int, mode: str = "duplicate", new_name: Optional[str] = None) -> Any:
    """Duplicate a view. mode: 'duplicate' | 'with_detailing' | 'dependent'. Returns the new view id."""
    m = mode.lower()
    q = "mutation($v:ID!,$wd:Boolean,$dep:Boolean,$n:String){ duplicateView(viewId:$v, withDetailing:$wd, asDependent:$dep, newName:$n) }"
    data = await gql(q, {"v": view_id, "wd": m == "with_detailing", "dep": m == "dependent", "n": new_name})
    return {"viewId": data["duplicateView"]}


@mcp.tool(annotations=WRITE)
async def create_sheet(sheet_number: Optional[str] = None, sheet_name: Optional[str] = None,
                       title_block_type_id: Optional[int] = None) -> Any:
    """Create a sheet. title_block_type_id: from family_types(category='Title Blocks'). Returns the sheet id."""
    q = "mutation($tb:ID,$no:String,$n:String){ createSheet(titleBlockTypeId:$tb, sheetNumber:$no, sheetName:$n) }"
    data = await gql(q, {"tb": title_block_type_id, "no": sheet_number, "n": sheet_name})
    return {"sheetId": data["createSheet"]}


@mcp.tool(annotations=WRITE)
async def export_schedules_to_excel(file_path: str, schedule_ids: Optional[list[int]] = None) -> Any:
    """Export schedules to an .xlsx (absolute path on the Revit machine). Itemized schedules get an ElementId column
    so the file can be edited and re-imported. All schedules if schedule_ids is omitted."""
    q = "mutation($f:String!,$ids:[ID]){ exportSchedulesToExcel(filePath:$f, scheduleIds:$ids) }"
    return {"file": (await gql(q, {"f": file_path, "ids": schedule_ids}))["exportSchedulesToExcel"]}


@mcp.tool(annotations=WRITE)
async def import_schedule_from_excel(file_path: str, schedule_id: int, sheet_name: Optional[str] = None) -> Any:
    """Import edited values from an .xlsx produced by export_schedules_to_excel back into the model.
    Only changed, writable values are applied (one transaction). Returns the number of values updated."""
    q = "mutation($f:String!,$s:ID!,$n:String){ importScheduleFromExcel(filePath:$f, scheduleId:$s, sheetName:$n) }"
    return {"updated": (await gql(q, {"f": file_path, "s": schedule_id, "n": sheet_name}))["importScheduleFromExcel"]}


# --------------------------------------------------------------------------------------------
# Code execution: C# compiled inside Revit, user DLLs, and a library of saved scripts
# --------------------------------------------------------------------------------------------

CSHARP_GUIDE = """
HOW TO WRITE THE CODE
- Snippet style (simplest): just statements. Variables: uiapp (UIApplication), app (Application),
  uidoc (UIDocument), doc (Document), args (Newtonsoft JObject with your `args`), ctx (ScriptContext);
  helper Log(obj) (Console.WriteLine also works). `return` a value to get it back as JSON
  (anonymous objects, lists, dictionaries, Elements, XYZ, ElementId... are converted).
- Class style: full C# with classes; entry point = static method Execute/Run/Main. Parameters are
  bound by type (ScriptContext, UIApplication, UIDocument, Document, Application) or by NAME from args,
  e.g. `public static object Run(Document doc, double offsetMm = 100)`.
- Pre-imported: System, System.Linq, System.Collections.Generic, System.IO, System.Text, Autodesk.Revit.DB
  (+ .Architecture, .Structure, .Mechanical, .Plumbing, .Electrical), Autodesk.Revit.UI(.Selection),
  Newtonsoft.Json(.Linq). Add other `using` lines at the top.
- ctx.Arg<T>("name", default) reads typed args.
- Revit internal units: feet / radians. Convert: UnitUtils.ConvertToInternalUnits(3000, UnitTypeId.Millimeters).
- In Revit 2024+, ElementId uses .Value (long), not .IntegerValue.
TRANSACTIONS (transaction parameter)
- "commit" (default): code runs inside ONE transaction, committed (one Ctrl+Z in Revit). Do NOT open your own
  Transaction in this mode.
- "rollback": DRY RUN - same as commit but everything is rolled back. Use it to test edits safely first.
- "none": no transaction - for read-only code, or code that manages Transaction/TransactionGroup itself.
Return small results (counts, ids, summaries) instead of huge lists. Compile errors come back with line numbers.
"""


def _format_execution(r: dict[str, Any]) -> dict[str, Any]:
    out = {k: v for k, v in r.items() if v not in (None, [], "")}
    if isinstance(out.get("result"), str):
        try:
            out["result"] = json.loads(out["result"])
        except ValueError:
            pass
    if not r.get("success"):
        raise RevitError(json.dumps(out, ensure_ascii=False, indent=1))
    if "result" in out:
        out["result"] = result_store.offer(out["result"], "script")
    return out


_EXEC_FIELDS = "success result output error errorType stackTrace compileErrors warnings transaction durationMs"


async def _execute_code(code: str, args: Optional[dict[str, Any]], transaction: str, name: Optional[str]) -> dict[str, Any]:
    q = ("mutation($c:String!,$m:String,$n:String,$a:String){ executeCode(code:$c, transactionMode:$m, "
         "transactionName:$n, argsJson:$a){ " + _EXEC_FIELDS + " } }")
    data = await gql(q, {"c": code, "m": transaction, "n": name, "a": json.dumps(args) if args else None})
    return _format_execution(data["executeCode"])


EXECUTE_CSHARP_DESCRIPTION = """Compile and run C# code INSIDE Revit with full Revit API access - use it for anything the
other tools cannot do (complex queries, geometry, bulk edits, creating elements/views/sheets, exports...).
transaction: 'commit' | 'rollback' (dry run) | 'none'. args: JSON object exposed to the code as `args`.
Prefer 'rollback' first for risky edits, and confirm destructive changes with the user.
""" + CSHARP_GUIDE


@mcp.tool(annotations=DESTRUCTIVE, description=EXECUTE_CSHARP_DESCRIPTION)
async def execute_csharp(
    code: str,
    transaction: str = "commit",
    args: Optional[dict[str, Any]] = None,
    transaction_name: Optional[str] = None,
) -> Any:
    return await _execute_code(code, args, transaction, transaction_name)


@mcp.tool(annotations=DESTRUCTIVE)
async def run_dll(
    assembly_path: str,
    type_name: Optional[str] = None,
    method_name: Optional[str] = None,
    args: Optional[dict[str, Any]] = None,
    transaction: str = "commit",
) -> Any:
    """Run a method from a .NET DLL you built yourself (e.g. a class library referencing RevitAPI).
    The DLL is read into memory (not locked), so you can rebuild it and run again without restarting Revit.
    Entry point: type_name/method_name, or the first method named Execute/Run/Main. Its parameters are bound by type
    (UIApplication, UIDocument, Document, Application, RevitMCPGraphQL.Scripting.ScriptContext) or by name from args.
    Dependencies are loaded from the DLL's folder. transaction: 'commit' | 'rollback' | 'none'.
    The DLL must target the same .NET as Revit (Revit 2027: net10.0-windows, 2025/2026: net8.0-windows, 2024: net48)."""
    q = ("mutation($p:String!,$t:String,$m:String,$a:String,$tm:String){ executeAssembly(assemblyPath:$p, typeName:$t, "
         "methodName:$m, argsJson:$a, transactionMode:$tm){ " + _EXEC_FIELDS + " } }")
    data = await gql(q, {"p": assembly_path, "t": type_name, "m": method_name,
                         "a": json.dumps(args) if args else None, "tm": transaction})
    return _format_execution(data["executeAssembly"])


# ---- Script library: every .cs file in the scripts folder becomes its own MCP tool `script_<name>` ----

def _documents_dir() -> str:
    """The real Documents folder (follows OneDrive / folder redirection), same as .NET MyDocuments."""
    if os.name == "nt":
        try:
            import ctypes
            buf = ctypes.create_unicode_buffer(260)
            if ctypes.windll.shell32.SHGetFolderPathW(None, 5, None, 0, buf) == 0:  # CSIDL_PERSONAL
                return buf.value
        except Exception:
            pass
    return os.path.join(os.path.expanduser("~"), "Documents")


# Per-user data shared with the add-in: Documents/RevitMCPGraphQL (scripts/, ribbon.json, packages/).
# Not %APPDATA%: MSIX hosts such as Claude Desktop redirect AppData writes to a private folder Revit cannot see.
DATA_DIR = os.environ.get("REVIT_MCP_DATA_DIR") or os.path.join(_documents_dir(), "RevitMCPGraphQL")
# User library (writable, shared by every MCP client / Revit version, survives repo updates)
SCRIPTS_DIR = os.environ.get("REVIT_MCP_SCRIPTS_DIR") or os.path.join(DATA_DIR, "scripts")
# Big results are saved here and returned as a handle (see result_store.py)
result_store.configure(os.environ.get("REVIT_MCP_RESULTS_DIR") or os.path.join(DATA_DIR, "results"))
# Examples shipped with this repository (read-only fallback; a user script with the same name wins)
#   - from the repo: <repo>/scripts
#   - from a release (revit-mcp.exe built with PyInstaller): <install dir>/scripts next to the exe
EXAMPLES_DIR = os.environ.get("REVIT_MCP_EXAMPLES_DIR") or (
    os.path.join(os.path.dirname(sys.executable), "scripts") if getattr(sys, "frozen", False)
    else os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "scripts"))
_SCRIPT_NAME = __import__("re").compile(r"^[a-z][a-z0-9_]{1,48}$")
_registered_scripts: set[str] = set()


def _script_path(name: str) -> str:
    """Where save_script writes a script."""
    if not _SCRIPT_NAME.match(name):
        raise RevitError("Script name must be snake_case: lowercase letters, digits, underscore (2-49 chars).")
    return os.path.join(SCRIPTS_DIR, name + ".cs")


def _find_script(name: str) -> str:
    """Existing script file: user library first, then the bundled examples."""
    path = _script_path(name)
    if os.path.exists(path):
        return path
    example = os.path.join(EXAMPLES_DIR, name + ".cs")
    if os.path.exists(example):
        return example
    raise RevitError(f"Script '{name}' not found in {SCRIPTS_DIR} or {EXAMPLES_DIR}. Use list_scripts.")


def _parse_script(path: str) -> dict[str, Any]:
    """Header comments: // @description ..., // @transaction commit|rollback|none, // @param name: text"""
    with open(path, encoding="utf-8-sig") as f:
        code = f.read()
    meta: dict[str, Any] = {"name": os.path.splitext(os.path.basename(path))[0], "description": "",
                            "transaction": "commit", "params": [], "code": code}
    for line in code.splitlines():
        t = line.strip()
        if not t.startswith("//"):
            if t:
                break
            continue
        t = t[2:].strip()
        if t.startswith("@description"):
            meta["description"] = (meta["description"] + " " + t[len("@description"):].strip()).strip()
        elif t.startswith("@transaction"):
            meta["transaction"] = t[len("@transaction"):].strip() or "commit"
        elif t.startswith("@param"):
            meta["params"].append(t[len("@param"):].strip())
    return meta


def _list_script_files() -> list[str]:
    by_name: dict[str, str] = {}
    for folder in (EXAMPLES_DIR, SCRIPTS_DIR):  # user scripts override examples of the same name
        if os.path.isdir(folder):
            for path in glob.glob(os.path.join(folder, "*.cs")):
                by_name[os.path.splitext(os.path.basename(path))[0]] = path
    return [by_name[k] for k in sorted(by_name)]


async def _run_saved_script(name: str, args: Optional[dict[str, Any]], dry_run: bool) -> dict[str, Any]:
    path = _find_script(name)
    meta = _parse_script(path)  # read every time: edits apply immediately
    mode = "rollback" if dry_run and meta["transaction"] != "none" else meta["transaction"]
    return await _execute_code(meta["code"], args, mode, f"script {name}")


def _register_script_tool(meta: dict[str, Any]) -> bool:
    name = meta["name"]
    if name in _registered_scripts or not _SCRIPT_NAME.match(name):
        return False

    async def tool(args: Optional[dict[str, Any]] = None, dry_run: bool = False) -> Any:
        return await _run_saved_script(name, args, dry_run)

    desc = meta["description"] or f"Saved Revit script '{name}'."
    if meta["params"]:
        desc += "\nargs: " + "; ".join(meta["params"])
    desc += f"\n(transaction: {meta['transaction']}; dry_run=True rolls changes back)"
    read_only = meta["transaction"] == "none"
    mcp.add_tool(tool, name=f"script_{name}", description=desc,
                 annotations=ToolAnnotations(readOnlyHint=read_only, destructiveHint=not read_only, openWorldHint=False))
    _registered_scripts.add(name)
    return True


@mcp.tool(annotations=READ)
async def list_scripts(include_code: bool = False) -> Any:
    """List the saved Revit C# scripts (each is also exposed as an MCP tool named script_<name>)."""
    items = []
    for path in _list_script_files():
        meta = _parse_script(path)
        if not include_code:
            meta.pop("code")
        meta["source"] = "user" if os.path.dirname(os.path.abspath(path)) == os.path.abspath(SCRIPTS_DIR) else "example"
        meta["path"] = path
        items.append(meta)
    return {"userLibrary": SCRIPTS_DIR, "examples": EXAMPLES_DIR, "scripts": items}


@mcp.tool(annotations=WRITE)
async def save_script(name: str, code: str, description: str, transaction: str = "commit",
                      params: Optional[list[str]] = None, ctx: Context = None) -> Any:  # type: ignore[assignment]
    """Save C# code (same format as execute_csharp) as a reusable script; it becomes a new MCP tool `script_<name>`
    with arguments `args` and `dry_run`. Test the code with execute_csharp first. Overwrites an existing script:
    ribbon buttons and the script_<name> tool use the new code at their next run (no restart).
    name: snake_case. transaction: commit | rollback | none. params: descriptions of the args it reads,
    e.g. ["levelName: string, optional level filter"]."""
    path = _script_path(name)
    if transaction not in ("commit", "rollback", "none"):
        raise RevitError("transaction must be commit, rollback or none")
    header = [f"// @description {line}" for line in description.strip().splitlines() or [""]]
    header.append(f"// @transaction {transaction}")
    header += [f"// @param {p}" for p in (params or [])]
    body = "\n".join(line for line in code.splitlines()
                     if not line.strip().startswith(("// @description", "// @transaction", "// @param")))
    os.makedirs(SCRIPTS_DIR, exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(header) + "\n" + body.strip("\n") + "\n")
    added = _register_script_tool(_parse_script(path))
    if added and ctx is not None:
        try:
            await ctx.session.send_tool_list_changed()
        except Exception:
            pass
    return {"saved": path, "tool": f"script_{name}", "newTool": added,
            "note": "Also callable via run_script(name, args) if the client does not refresh its tool list."}


@mcp.tool(annotations=DESTRUCTIVE)
async def run_script(name: str, args: Optional[dict[str, Any]] = None, dry_run: bool = False) -> Any:
    """Run a saved script by name (see list_scripts). dry_run=True rolls back any model change."""
    return await _run_saved_script(name, args, dry_run)


# ---- Reuse outside the chat: ribbon buttons and standalone add-ins ----

def _own_script(name: str) -> str:
    """Path of the script in the user library; an example is copied there first, so a ribbon button always points at
    a file the user owns (save_script / Ctrl+click edit that file, never the repository example)."""
    path = _find_script(name)
    own = _script_path(name)
    if os.path.abspath(path) != os.path.abspath(own):
        import shutil
        os.makedirs(SCRIPTS_DIR, exist_ok=True)
        shutil.copyfile(path, own)
    return os.path.abspath(own)


_PIN_Q = ("mutation($n:String!,$p:String,$l:String,$t:String,$pa:String,$a:String,$i:String){ pinScriptToRibbon(name:$n, "
          "scriptPath:$p, label:$l, tooltip:$t, panel:$pa, argsJson:$a, iconPath:$i) }")


@mcp.tool(annotations=WRITE)
async def pin_script_to_ribbon(name: str, button: Optional[str] = None, label: Optional[str] = None,
                               tooltip: Optional[str] = None, panel: Optional[str] = None,
                               args: Optional[dict[str, Any]] = None, icon_path: Optional[str] = None) -> Any:
    """Add a button for saved script `name` to Revit's ribbon (tab "MCP Scripts"), live and kept after restarts.
    Anyone at this computer can click it without an AI; a click runs the CURRENT script file (save_script / editing the
    file updates the button immediately) with `args`, and shows the result in a Revit dialog. Ctrl+click opens the script.
    button: button id (default = script name; use another id to pin the same script twice with different args).
    panel: default "Scripts". icon_path: optional PNG (else a letter icon). Pinning an existing button updates it."""
    path = _own_script(name)
    data = await gql(_PIN_Q, {"n": button or name, "p": path, "l": label, "t": tooltip, "pa": panel,
                              "a": json.dumps(args) if args is not None else None, "i": icon_path})
    return json.loads(data["pinScriptToRibbon"])


@mcp.tool(annotations=WRITE)
async def update_ribbon_button(button: str, script: Optional[str] = None, label: Optional[str] = None,
                               tooltip: Optional[str] = None, panel: Optional[str] = None,
                               args: Optional[dict[str, Any]] = None, icon_path: Optional[str] = None) -> Any:
    """Change an existing ribbon button live (no restart): only the fields given change.
    script: point the button at another saved script. args: new args ({} clears them). panel: move it.
    icon_path: PNG, or "" for the letter icon. To change the CODE of a button, just save_script the same script name."""
    path = _own_script(script) if script else None
    data = await gql(_PIN_Q, {"n": button, "p": path, "l": label, "t": tooltip, "pa": panel,
                              "a": json.dumps(args) if args is not None else None, "i": icon_path})
    return json.loads(data["pinScriptToRibbon"])


@mcp.tool(annotations=WRITE)
async def unpin_script_from_ribbon(button: str) -> Any:
    """Remove a button from Revit's ribbon now (empty panels and the empty tab disappear too). The script stays saved."""
    data = await gql("mutation($n:String!){ unpinScriptFromRibbon(name:$n) }", {"n": button})
    return {"removed": data["unpinScriptFromRibbon"]}


@mcp.tool(annotations=DESTRUCTIVE)
async def clear_ribbon() -> Any:
    """Remove ALL script buttons from Revit's ribbon (the "MCP Scripts" tab disappears). Scripts stay saved."""
    return {"removed": (await gql("mutation { clearRibbon }"))["clearRibbon"]}


@mcp.tool(annotations=WRITE)
async def reload_ribbon() -> Any:
    """Re-read Documents/RevitMCPGraphQL/ribbon.json (e.g. after editing it by hand) and update the ribbon to match."""
    return json.loads((await gql("mutation { reloadRibbon }"))["reloadRibbon"])


@mcp.tool(annotations=DESTRUCTIVE)
async def run_ribbon_button(button: str, dry_run: bool = False) -> Any:
    """Run a ribbon button exactly like a click (current script + pinned args) and return the result instead of a dialog.
    Use it to check a button after changing its script. dry_run=True rolls model changes back."""
    data = await gql("mutation($n:String!,$d:Boolean){ runRibbonButton(name:$n, dryRun:$d){ " + _EXEC_FIELDS + " } }",
                     {"n": button, "d": dry_run})
    return _format_execution(data["runRibbonButton"])


@mcp.tool(annotations=READ)
async def list_ribbon_buttons() -> Any:
    """Script buttons pinned to Revit's ribbon (tab "MCP Scripts")."""
    return json.loads((await gql("mutation { ribbonButtons }"))["ribbonButtons"])


@mcp.tool(annotations=WRITE)
async def package_addin(name: str, scripts: list[str], tab_name: Optional[str] = None, panel_name: str = "Tools",
                        install: bool = True, output_directory: Optional[str] = None,
                        args: Optional[dict[str, dict[str, Any]]] = None, description: Optional[str] = None) -> Any:
    """Compile saved scripts into a standalone Revit add-in: its own ribbon tab (default: the add-in name) with one button
    per script. It does not need MCP or an AI, so it can be given to colleagues.
    name: C# identifier, e.g. "QuantityTools". scripts: script names (see list_scripts).
    install=True installs it for this Revit version (visible after a Revit restart).
    Output: `sourceProject` (C# project to open in an IDE), `portableBuild` (copy into another computer's Addins folder).
    args: optional {"script_name": {...}} baked into each button. Test each script first (execute_csharp / dry_run)."""
    paths = [os.path.abspath(_find_script(s)) for s in scripts]
    q = ("mutation($n:String!,$s:[String!]!,$t:String,$p:String,$i:Boolean,$o:String,$a:String,$d:String){ packageAddin("
         "name:$n, scriptPaths:$s, tabName:$t, panelName:$p, install:$i, outputDirectory:$o, argsJson:$a, description:$d) }")
    data = await gql(q, {"n": name, "s": paths, "t": tab_name, "p": panel_name, "i": install, "o": output_directory,
                         "a": json.dumps(args) if args else None, "d": description})
    return json.loads(data["packageAddin"])


def _bundled_version() -> str:
    """Release version: version.txt next to revit-mcp.exe (written by build/package.ps1),
    else the installed PyPI package's version, else "dev" (running from the repository)."""
    base = os.path.dirname(sys.executable if getattr(sys, "frozen", False) else os.path.abspath(__file__))
    try:
        with open(os.path.join(base, "version.txt"), encoding="utf-8") as f:
            return f.read().strip() or "dev"
    except OSError:
        pass
    try:
        from importlib.metadata import PackageNotFoundError, version
        return version("revit-mcp-graphql")
    except (ImportError, PackageNotFoundError):
        return "dev"


def _claude_desktop_configs() -> list[str]:
    """Claude Desktop config files: the classic one, plus the MSIX package copy when it exists."""
    found = []
    appdata = os.environ.get("APPDATA")
    if appdata:
        found.append(os.path.join(appdata, "Claude", "claude_desktop_config.json"))
    local = os.environ.get("LOCALAPPDATA")
    if local:
        found += [p for p in glob.glob(os.path.join(local, "Packages", "Claude_*", "LocalCache", "Roaming", "Claude",
                                                    "claude_desktop_config.json")) if os.path.exists(p)]
    return found


def _register_claude_desktop(remove: bool) -> int:
    """`revit-mcp --register-claude` / `--unregister-claude`: add or remove the "revit" server in Claude Desktop.
    Keeps every other setting; writes a .bak copy first. Used by the release installer."""
    exe = os.path.abspath(sys.executable if getattr(sys, "frozen", False) else __file__)
    entry = ({"command": exe, "args": [], "env": {"PYTHONUTF8": "1"}} if getattr(sys, "frozen", False)
             else {"command": sys.executable, "args": [exe], "env": {"PYTHONUTF8": "1"}})
    for path in _claude_desktop_configs():
        cfg: dict = {}
        if os.path.exists(path):
            with open(path, encoding="utf-8-sig") as f:
                text = f.read()
            cfg = json.loads(text) if text.strip() else {}
            with open(path + ".bak", "w", encoding="utf-8") as f:
                f.write(text)
        elif remove:
            continue
        servers = cfg.setdefault("mcpServers", {})
        if remove:
            if servers.pop("revit", None) is None:
                continue
        else:
            servers["revit"] = entry
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            json.dump(cfg, f, indent=2, ensure_ascii=False)
        print(("Removed from " if remove else "Registered in ") + path)
    return 0


def main() -> None:
    if len(sys.argv) > 1 and sys.argv[1] in ("--register-claude", "--unregister-claude"):
        sys.exit(_register_claude_desktop(sys.argv[1] == "--unregister-claude"))
    if len(sys.argv) > 1 and sys.argv[1] == "--version":
        print(os.environ.get("REVIT_MCP_VERSION") or _bundled_version())
        return
    for path in _list_script_files():
        try:
            _register_script_tool(_parse_script(path))
        except Exception as ex:  # a broken script file must not stop the server
            log.warning("Skipping script %s: %s", path, ex)
    log.info("Revit MCP server starting (endpoint: %s, scripts: %s + examples %s, %d script tools)",
             _fixed_url or "auto-discovery", SCRIPTS_DIR, EXAMPLES_DIR, len(_registered_scripts))
    mcp.run(transport="stdio")


if __name__ == "__main__":
    main()
