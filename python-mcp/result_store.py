"""Result store: keeps big tool results out of the AI's context.

A result over INLINE_CHARS is written to Documents/RevitMCPGraphQL/results/<id>.json and the tool returns a
small *handle* instead: id, row count, columns, a few sample rows and quick column stats. The AI then works on
the stored data with read_result (pages, filters, columns), summarize_result (group by / sums computed here,
not in the context) and export_result (CSV for Excel), without asking Revit again.
"""
from __future__ import annotations

import csv
import fnmatch
import json
import os
import re
import secrets
import time
from typing import Any, Iterable, Optional

INLINE_CHARS = int(os.environ.get("REVIT_MCP_INLINE_RESULT_CHARS", "20000"))  # ~5k tokens
KEEP_DAYS = float(os.environ.get("REVIT_MCP_RESULT_KEEP_DAYS", "7"))
KEEP_FILES = 200
_PREVIEW_ROWS = 3
_MAX_COLUMNS_LISTED = 80
_MAX_STATS_COLUMNS = 25
_CELL_CHARS = 120

_dir: Optional[str] = None
_ID = re.compile(r"^[a-z0-9_-]{3,80}$")
_NUMBER = re.compile(r"^\s*([-+]?\d+(?:[.,]\d+)?(?:[eE][-+]?\d+)?)")


def configure(results_dir: str) -> None:
    global _dir
    _dir = results_dir


def results_dir() -> str:
    if not _dir:
        raise RuntimeError("result_store.configure() was not called")
    os.makedirs(_dir, exist_ok=True)
    return _dir


# ---- storing --------------------------------------------------------------------------------------------------

def offer(value: Any, kind: str, meta: Optional[dict[str, Any]] = None) -> Any:
    """Return `value` itself when small, else store it and return a handle."""
    text = json.dumps(value, ensure_ascii=False, default=str)
    if len(text) <= INLINE_CHARS:
        return value
    return store(value, kind, meta, text)


def store(value: Any, kind: str, meta: Optional[dict[str, Any]] = None, text: Optional[str] = None) -> dict[str, Any]:
    folder = results_dir()
    _cleanup(folder)
    safe_kind = re.sub(r"[^a-z0-9_]+", "_", kind.lower()).strip("_") or "result"
    rid = f"{safe_kind}-{time.strftime('%Y%m%d-%H%M%S')}-{secrets.token_hex(2)}"
    path_in_value, rows = _main_list(value)
    record = {"id": rid, "kind": kind, "createdAt": time.strftime("%Y-%m-%dT%H:%M:%S"), "meta": meta or {},
              "rowsPath": path_in_value, "data": value}
    file = os.path.join(folder, rid + ".json")
    with open(file, "w", encoding="utf-8") as f:
        json.dump(record, f, ensure_ascii=False, default=str)
    return _handle(rid, file, kind, meta, value, path_in_value, rows, len(text or json.dumps(value, default=str)))


def _handle(rid, file, kind, meta, value, path, rows, size) -> dict[str, Any]:
    flat = [_flatten(r) for r in rows] if rows is not None else []
    columns = _columns(flat)
    out: dict[str, Any] = {
        "storedResult": rid,
        "why": f"Result too large to show here ({size:,} characters); it was saved instead of being returned.",
        "file": file,
    }
    if rows is not None:
        out["rows"] = len(rows)
        if path:
            out["rowsAt"] = path
        out["columns"] = columns[:_MAX_COLUMNS_LISTED]
        if len(columns) > _MAX_COLUMNS_LISTED:
            out["moreColumns"] = len(columns) - _MAX_COLUMNS_LISTED
        out["sample"] = [_short_row(r, columns[:12]) for r in flat[:_PREVIEW_ROWS]]
        out["columnStats"] = _stats(flat, columns[:_MAX_STATS_COLUMNS])
        rest = _without(value, path)
        if rest not in (None, {}, []):
            text = json.dumps(rest, ensure_ascii=False, default=str)
            out["otherFields"] = rest if len(text) < 2000 else text[:2000] + "..."
    if meta:
        out["meta"] = meta
    out["next"] = (f"Use summarize_result('{rid}', group_by=[...], sum=[...]) for counts/totals, "
                   f"read_result('{rid}', limit=..., columns=[...], where={{...}}) to look at rows, "
                   f"export_result('{rid}') to give the user a CSV. Don't re-query Revit for the same data.")
    return out


# ---- reading ------------------------------------------------------------------------------------------------

def load(rid: str) -> dict[str, Any]:
    if not _ID.match(rid or ""):
        raise ValueError(f"Invalid result id '{rid}'")
    file = os.path.join(results_dir(), rid + ".json")
    if not os.path.exists(file):
        raise ValueError(f"No stored result '{rid}' (results are kept {KEEP_DAYS:g} days). Use list_results.")
    with open(file, encoding="utf-8") as f:
        return json.load(f)


def rows_of(record: dict[str, Any]) -> list[dict[str, Any]]:
    node = _at(record["data"], record.get("rowsPath"))
    if not isinstance(node, list):
        raise ValueError("This stored result has no rows (it is a single object); read its file instead.")
    return [_flatten(r) for r in node]


def read(rid: str, offset: int = 0, limit: int = 50, columns: Optional[list[str]] = None,
         where: Optional[dict[str, Any]] = None, sort_by: Optional[str] = None, descending: bool = False) -> dict[str, Any]:
    rows = _filter(rows_of(load(rid)), where)
    if sort_by:
        rows.sort(key=lambda r: _sort_key(r.get(sort_by)), reverse=descending)
    total = len(rows)
    page: list[dict[str, Any]] = []
    for r in rows[offset:offset + max(1, limit)]:
        item = {c: r.get(c) for c in columns} if columns else r
        page.append(item)
        if len(json.dumps(page, ensure_ascii=False, default=str)) > INLINE_CHARS:
            page.pop()  # keep the answer readable: stop early and say where to continue
            break
    out: dict[str, Any] = {"storedResult": rid, "matched": total, "offset": offset, "count": len(page), "rows": page}
    if offset + len(page) < total:
        out["next_offset"] = offset + len(page)
        if len(page) < limit:
            out["note"] = "Page shortened to stay readable: pass fewer `columns`."
    return out


def summarize(rid: str, group_by: Optional[list[str]] = None, sum_columns: Optional[list[str]] = None,
              where: Optional[dict[str, Any]] = None, top: int = 100) -> dict[str, Any]:
    rows = _filter(rows_of(load(rid)), where)
    group_by = group_by or []
    sums = sum_columns or []
    groups: dict[tuple, dict[str, Any]] = {}
    for r in rows:
        key = tuple(_text(r.get(g)) for g in group_by)
        g = groups.get(key)
        if g is None:
            g = groups[key] = {**dict(zip(group_by, key)), "count": 0, **{f"sum({c})": 0.0 for c in sums}}
        g["count"] += 1
        for c in sums:
            n = _number(r.get(c))
            if n is not None:
                g[f"sum({c})"] += n
    out_groups = sorted(groups.values(), key=lambda g: -g["count"])
    for g in out_groups:
        for c in sums:
            g[f"sum({c})"] = round(g[f"sum({c})"], 6)
    total = {"count": len(rows), **{f"sum({c})": round(sum(_number(r.get(c)) or 0 for r in rows), 6) for c in sums}}
    out = {"storedResult": rid, "matched": len(rows), "total": total, "groups": out_groups[:top]}
    if len(out_groups) > top:
        out["moreGroups"] = len(out_groups) - top
    if sums:
        units = {c: _unit(rows, c) for c in sums}
        units = {c: u for c, u in units.items() if u}
        if units:
            out["units"] = units
    return out


def export_csv(rid: str, columns: Optional[list[str]] = None, where: Optional[dict[str, Any]] = None,
               path: Optional[str] = None) -> dict[str, Any]:
    rows = _filter(rows_of(load(rid)), where)
    cols = columns or _columns(rows)
    path = path or os.path.join(results_dir(), rid + ".csv")
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    with open(path, "w", encoding="utf-8-sig", newline="") as f:  # BOM: Excel opens UTF-8 correctly
        w = csv.writer(f)
        w.writerow(cols)
        for r in rows:
            w.writerow(["" if r.get(c) is None else r.get(c) for c in cols])
    return {"file": os.path.abspath(path), "rows": len(rows), "columns": len(cols)}


def list_stored(limit: int = 30) -> dict[str, Any]:
    folder = results_dir()
    files = sorted((f for f in os.listdir(folder) if f.endswith(".json")),
                   key=lambda f: os.path.getmtime(os.path.join(folder, f)), reverse=True)
    items = []
    for f in files[:limit]:
        p = os.path.join(folder, f)
        items.append({"storedResult": f[:-5], "sizeKB": round(os.path.getsize(p) / 1024),
                      "savedAt": time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(os.path.getmtime(p)))})
    return {"folder": folder, "count": len(files), "results": items}


# ---- helpers ------------------------------------------------------------------------------------------------

def _main_list(value: Any) -> tuple[str, Optional[list]]:
    """The list that holds the rows: the value itself, or its biggest list (e.g. data.elements / items / result)."""
    if isinstance(value, list):
        return "", value
    best: tuple[int, str, Optional[list]] = (-1, "", None)

    def walk(node: Any, path: str, depth: int):
        nonlocal best
        if depth > 4:
            return
        if isinstance(node, list):
            size = len(json.dumps(node, default=str)) if len(node) < 50 else len(node) * 100_000
            if size > best[0]:
                best = (size, path, node)
            return
        if isinstance(node, dict):
            for k, v in node.items():
                walk(v, f"{path}.{k}" if path else k, depth + 1)

    walk(value, "", 0)
    return best[1], best[2]


def _at(value: Any, path: Optional[str]) -> Any:
    node = value
    for part in (path or "").split("."):
        if part:
            node = node[part]
    return node


def _without(value: Any, path: str) -> Any:
    if not path or not isinstance(value, dict):
        return None
    head, _, rest = path.partition(".")
    out = {k: v for k, v in value.items() if k != head}
    if rest and isinstance(value.get(head), dict):
        inner = _without(value[head], rest)
        if inner:
            out[head] = inner
    return out


def _flatten(row: Any, prefix: str = "") -> dict[str, Any]:
    if not isinstance(row, dict):
        return {prefix or "value": row}
    out: dict[str, Any] = {}
    for k, v in row.items():
        key = f"{prefix}.{k}" if prefix else str(k)
        if isinstance(v, dict):
            out.update(_flatten(v, key))
        elif isinstance(v, list) and v and all(isinstance(x, dict) and set(x) >= {"name", "value"} for x in v):
            for p in v:  # [{name, value}] parameter lists -> parameters.<name>
                out[f"{key}.{p['name']}"] = p.get("value")
        elif isinstance(v, list):
            out[key] = json.dumps(v, ensure_ascii=False, default=str) if len(v) > 0 else ""
        else:
            out[key] = v
    return out


def _columns(rows: Iterable[dict[str, Any]]) -> list[str]:
    seen: dict[str, None] = {}
    for r in rows:
        for k in r:
            seen.setdefault(k, None)
    return list(seen)


def _short_row(row: dict[str, Any], cols: list[str]) -> dict[str, Any]:
    out = {}
    for c in cols:
        v = row.get(c)
        if isinstance(v, str) and len(v) > _CELL_CHARS:
            v = v[:_CELL_CHARS] + "..."
        out[c] = v
    return out


def _stats(rows: list[dict[str, Any]], cols: list[str]) -> dict[str, Any]:
    stats: dict[str, Any] = {}
    for c in cols:
        values = [r.get(c) for r in rows if r.get(c) not in (None, "")]
        if not values:
            continue
        nums = [n for n in (_number(v) for v in values) if n is not None]
        s: dict[str, Any] = {"filled": len(values)}
        if len(nums) == len(values) and not all(isinstance(v, bool) for v in values):
            s.update(min=min(nums), max=max(nums), sum=round(sum(nums), 6))
            unit = _unit(rows, c)
            if unit:
                s["unit"] = unit
        else:
            distinct: dict[str, int] = {}
            for v in values:
                t = _text(v)
                distinct[t] = distinct.get(t, 0) + 1
            s["distinct"] = len(distinct)
            if len(distinct) <= 30:
                s["top"] = dict(sorted(distinct.items(), key=lambda kv: -kv[1])[:8])
        stats[c] = s
    return stats


def _filter(rows: list[dict[str, Any]], where: Optional[dict[str, Any]]) -> list[dict[str, Any]]:
    """where: {"column": value} — case-insensitive; '*' / '?' wildcards; a list means any of; '>10' '<=3' compare numbers."""
    if not where:
        return rows
    tests = [(col, _matcher(cond)) for col, cond in where.items()]
    return [r for r in rows if all(t(r.get(col)) for col, t in tests)]


def _matcher(cond: Any):
    if isinstance(cond, list):
        ms = [_matcher(c) for c in cond]
        return lambda v: any(m(v) for m in ms)
    if isinstance(cond, str):
        m = re.match(r"^(>=|<=|>|<|!=)\s*(.+)$", cond)
        if m:
            op, ref = m.group(1), m.group(2)
            if op == "!=":
                inner = _matcher(ref)
                return lambda v: not inner(v)
            refn = _number(ref)
            ops = {">": lambda a: a > refn, "<": lambda a: a < refn, ">=": lambda a: a >= refn, "<=": lambda a: a <= refn}
            return lambda v: (_number(v) is not None and refn is not None and ops[op](_number(v)))
        pat = cond.lower()
        if any(ch in pat for ch in "*?"):
            return lambda v: fnmatch.fnmatchcase(_text(v).lower(), pat)
        return lambda v: _text(v).lower() == pat
    if cond is None:
        return lambda v: v in (None, "")
    return lambda v: v == cond or _text(v) == _text(cond)


def _number(v: Any) -> Optional[float]:
    if isinstance(v, bool) or v is None:
        return None
    if isinstance(v, (int, float)):
        return float(v)
    m = _NUMBER.match(str(v))
    if not m:
        return None
    try:
        return float(m.group(1).replace(",", "."))
    except ValueError:
        return None


def _unit(rows: list[dict[str, Any]], col: str) -> Optional[str]:
    for r in rows[:50]:
        v = r.get(col)
        if isinstance(v, str):
            m = _NUMBER.match(v)
            if m and v[m.end():].strip():
                return v[m.end():].strip()
    return None


def _text(v: Any) -> str:
    return "" if v is None else (v if isinstance(v, str) else json.dumps(v, ensure_ascii=False, default=str))


def _sort_key(v: Any):
    n = _number(v)
    return (0, n, "") if n is not None else (1, 0.0, _text(v).lower())


def _cleanup(folder: str) -> None:
    try:
        now = time.time()
        files = [os.path.join(folder, f) for f in os.listdir(folder) if f.endswith((".json", ".csv"))]
        files.sort(key=os.path.getmtime, reverse=True)
        for i, p in enumerate(files):
            if i >= KEEP_FILES or now - os.path.getmtime(p) > KEEP_DAYS * 86400:
                os.remove(p)
    except OSError:
        pass
