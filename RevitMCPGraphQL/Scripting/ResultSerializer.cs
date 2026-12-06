using System.Collections;
using System.Globalization;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCPGraphQL.Scripting;

/// <summary>
/// Converts arbitrary script return values to JSON without blowing up on Revit API object graphs:
/// Revit objects get compact shapes, collections and depth are capped, throwing getters are skipped.
/// </summary>
internal static class ResultSerializer
{
    public const int MaxItems = 2000;
    public const int MaxDepth = 4;
    public const int MaxChars = 400_000;

    public static string ToJson(object? value)
    {
        var token = ToToken(value, 0);
        var json = token.ToString(Formatting.None);
        if (json.Length > MaxChars)
        {
            json = JsonConvert.SerializeObject(new
            {
                truncated = true,
                message = $"Result is {json.Length:N0} chars; showing the first {MaxChars:N0}. Return less data (filter, select fields, aggregate).",
                partial = json.Substring(0, MaxChars)
            });
        }
        return json;
    }

    private static JToken ToToken(object? v, int depth)
    {
        switch (v)
        {
            case null: return JValue.CreateNull();
            case JToken jt: return jt;
            case string s: return new JValue(s);
            case bool or char or DateTime or DateTimeOffset or Guid or decimal: return new JValue(v);
            case double d: return double.IsNaN(d) || double.IsInfinity(d) ? new JValue(d.ToString(CultureInfo.InvariantCulture)) : new JValue(d);
            case float f: return new JValue(f);
            case Enum e: return new JValue(e.ToString());
            case IConvertible c when v.GetType().IsPrimitive: return new JValue(Convert.ToInt64(c, CultureInfo.InvariantCulture));

            // ---- Revit API shapes ----
            case ElementId id: return new JValue(id.Value);
            case XYZ p: return new JObject { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z };
            case UV uv: return new JObject { ["u"] = uv.U, ["v"] = uv.V };
            case BoundingBoxXYZ bb:
                return new JObject { ["min"] = ToToken(bb.Min, depth + 1), ["max"] = ToToken(bb.Max, depth + 1) };
            case Parameter prm: return ParameterToken(prm);
            case Category cat: return new JObject { ["id"] = cat.Id.Value, ["name"] = cat.Name };
            case Element el: return ElementToken(el);
            case Curve curve:
                try
                {
                    return new JObject
                    {
                        ["type"] = curve.GetType().Name,
                        ["start"] = ToToken(curve.GetEndPoint(0), depth + 1),
                        ["end"] = ToToken(curve.GetEndPoint(1), depth + 1),
                        ["length"] = curve.Length
                    };
                }
                catch { return new JValue(curve.GetType().Name); }
        }

        if (depth >= MaxDepth) return new JValue(SafeToString(v));

        if (v is IDictionary dict)
        {
            var o = new JObject();
            var n = 0;
            foreach (DictionaryEntry kv in dict)
            {
                if (n++ >= MaxItems) { o["..."] = $"truncated ({dict.Count} entries)"; break; }
                o[Convert.ToString(kv.Key, CultureInfo.InvariantCulture) ?? "null"] = ToToken(kv.Value, depth + 1);
            }
            return o;
        }

        if (v is IEnumerable seq)
        {
            var arr = new JArray();
            var n = 0;
            foreach (var item in seq)
            {
                if (n++ >= MaxItems) { arr.Add($"... truncated after {MaxItems} items"); break; }
                arr.Add(ToToken(item, depth + 1));
            }
            return arr;
        }

        return ObjectToken(v, depth);
    }

    private static JToken ElementToken(Element el)
    {
        var o = new JObject { ["id"] = el.Id.Value };
        try { o["name"] = el.Name; } catch { /* some elements throw */ }
        try { o["category"] = el.Category?.Name; } catch { /* ignore */ }
        o["class"] = el.GetType().Name;
        try
        {
            var typeId = el.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId) o["typeId"] = typeId.Value;
        }
        catch { /* ignore */ }
        return o;
    }

    private static JToken ParameterToken(Parameter p)
    {
        var o = new JObject { ["name"] = p.Definition?.Name };
        try
        {
            o["value"] = p.StorageType switch
            {
                StorageType.String => p.AsString(),
                StorageType.ElementId => p.AsValueString() ?? p.AsElementId()?.Value.ToString(),
                _ => p.AsValueString()
            };
        }
        catch { /* ignore */ }
        o["storageType"] = p.StorageType.ToString();
        o["readOnly"] = p.IsReadOnly;
        return o;
    }

    private static JToken ObjectToken(object v, int depth)
    {
        var type = v.GetType();
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Take(60)
            .ToList();
        if (props.Count == 0) return new JValue(SafeToString(v));

        var o = new JObject();
        // Revit API objects other than the ones handled above: keep them shallow.
        var isRevitApi = type.Namespace?.StartsWith("Autodesk.", StringComparison.Ordinal) == true;
        if (isRevitApi) o["$type"] = type.Name;
        foreach (var p in props)
        {
            try
            {
                var val = p.GetValue(v);
                o[p.Name] = isRevitApi && val != null && !IsSimple(val) ? new JValue(SafeToString(val)) : ToToken(val, depth + 1);
            }
            catch
            {
                // throwing getter (common in Revit API) - skip
            }
        }
        return o;
    }

    private static bool IsSimple(object v) =>
        v is string or bool or Enum or ElementId or XYZ || v.GetType().IsPrimitive || v is decimal or DateTime or Guid;

    private static string SafeToString(object v)
    {
        try { return v.ToString() ?? v.GetType().Name; }
        catch { return v.GetType().Name; }
    }
}
