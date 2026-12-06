using System.Globalization;
using GraphQL;

namespace RevitMCPGraphQL.RevitUtils;

/// <summary>
/// Sets a parameter from a string value, respecting its storage type:
///  - String:    set as-is
///  - Integer:   "12", "true/false/yes/no" (Yes/No params)
///  - Double:    "3000 mm", "10'", "2.5 m²" via SetValueString (project units if no unit symbol);
///               fallback to a plain number interpreted in project display units
///  - ElementId: numeric id, or the name of an element (level, type, material, ...) is not guessed: id only
/// Throws <see cref="ExecutionError"/> with a useful message when it cannot.
/// </summary>
internal static class ParameterSetter
{
    public static Parameter Find(Element el, string name)
    {
        var p = el.LookupParameter(name);
        if (p != null) return p;

        // Case-insensitive fallback
        foreach (Parameter cand in el.Parameters)
        {
            if (string.Equals(cand.Definition?.Name, name, StringComparison.OrdinalIgnoreCase))
                return cand;
        }

        // BuiltInParameter name, e.g. "ALL_MODEL_MARK"
        if (Enum.TryParse(name, true, out BuiltInParameter bip))
        {
            p = el.get_Parameter(bip);
            if (p != null) return p;
        }

        throw new ExecutionError($"Element {el.Id.Value} has no parameter '{name}'. " +
                                 "Query the element with parameters to see valid names (type parameters must be set on the type id).");
    }

    public static void Set(Element el, string name, string? value)
    {
        var p = Find(el, name);
        if (p.IsReadOnly)
            throw new ExecutionError($"Parameter '{p.Definition?.Name}' on element {el.Id.Value} is read-only.");

        value ??= string.Empty;
        bool ok;
        switch (p.StorageType)
        {
            case StorageType.String:
                ok = p.Set(value);
                break;

            case StorageType.Integer:
                ok = TrySetInteger(p, value);
                break;

            case StorageType.Double:
                ok = TrySetDouble(p, el.Document, value);
                break;

            case StorageType.ElementId:
                if (!long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    throw new ExecutionError($"Parameter '{p.Definition?.Name}' expects an element id, got '{value}'.");
                ok = p.Set(new ElementId(id));
                break;

            default:
                ok = p.Set(value);
                break;
        }

        if (!ok)
            throw new ExecutionError($"Revit rejected value '{value}' for parameter '{p.Definition?.Name}' " +
                                     $"(storage type {p.StorageType}) on element {el.Id.Value}.");
    }

    private static bool TrySetInteger(Parameter p, string value)
    {
        var v = value.Trim();
        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return p.Set(i);
        switch (v.ToLowerInvariant())
        {
            case "true": case "yes": case "on": case "có": return p.Set(1);
            case "false": case "no": case "off": case "không": return p.Set(0);
        }
        // enumerated integer params (e.g. "Wall Key Ref") accept display strings
        try
        {
            if (p.SetValueString(v)) return true;
        }
        catch
        {
            // fall through
        }
        throw new ExecutionError($"Parameter '{p.Definition?.Name}' expects an integer or yes/no, got '{value}'.");
    }

    private static bool TrySetDouble(Parameter p, Document doc, string value)
    {
        var v = value.Trim();

        // 1) Let Revit parse it, honouring unit symbols and project units ("3000", "3000 mm", "10' 6\"")
        try
        {
            if (p.SetValueString(v)) return true;
        }
        catch
        {
            // fall through
        }

        // 2) Plain number (invariant culture) interpreted in the project's display unit for this spec
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            try
            {
                var spec = p.Definition?.GetDataType();
                if (spec != null && UnitUtils.IsMeasurableSpec(spec))
                {
                    var unit = doc.GetUnits().GetFormatOptions(spec).GetUnitTypeId();
                    return p.Set(UnitUtils.ConvertToInternalUnits(number, unit));
                }
            }
            catch
            {
                // fall through
            }
            return p.Set(number);
        }

        throw new ExecutionError($"Could not parse '{value}' for numeric parameter '{p.Definition?.Name}'. " +
                                 "Use a number in project units (e.g. '3000') or include a unit (e.g. '3000 mm').");
    }
}
