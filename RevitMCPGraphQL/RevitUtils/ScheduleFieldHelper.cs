namespace RevitMCPGraphQL.RevitUtils;

internal static class ScheduleFieldHelper
{
    /// <summary>Visible fields of a schedule in display order.</summary>
    public static List<ScheduleField> VisibleFields(ViewSchedule vs)
    {
        var def = vs.Definition;
        var list = new List<ScheduleField>();
        for (var i = 0; i < def.GetFieldCount(); i++)
        {
            var f = def.GetField(i);
            if (f != null && !f.IsHidden) list.Add(f);
        }
        return list;
    }

    public static string Heading(ScheduleField f)
    {
        var h = f.ColumnHeading;
        return string.IsNullOrWhiteSpace(h) ? f.GetName() : h;
    }

    /// <summary>The parameter a schedule field shows for an element (instance or type), or null.</summary>
    public static Parameter? GetParameter(Document doc, Element el, ScheduleField f)
    {
        Element? target = el;
        if (f.FieldType == ScheduleFieldType.ElementType)
        {
            var tid = el.GetTypeId();
            target = tid == null || tid == ElementId.InvalidElementId ? null : doc.GetElement(tid);
        }
        else if (f.FieldType != ScheduleFieldType.Instance)
        {
            return null; // formulas, counts, room/space related fields, ...
        }
        if (target == null) return null;

        var pid = f.ParameterId;
        Parameter? p = null;
        if (pid != null && pid != ElementId.InvalidElementId)
        {
            if (pid.Value < 0)
            {
                try { p = target.get_Parameter((BuiltInParameter)pid.Value); } catch { /* ignore */ }
            }
            else if (doc.GetElement(pid) is ParameterElement pe)
            {
                p = target.get_Parameter(pe.GetDefinition());
            }
        }
        return p ?? target.LookupParameter(f.GetName());
    }

    /// <summary>Elements shown in a schedule (itemized rows).</summary>
    public static List<Element> Elements(Document doc, ViewSchedule vs) =>
        new FilteredElementCollector(doc, vs.Id).WhereElementIsNotElementType().ToElements().ToList();
}
