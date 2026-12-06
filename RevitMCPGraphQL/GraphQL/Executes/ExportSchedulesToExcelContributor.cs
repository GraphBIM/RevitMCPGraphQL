using GraphQL;
using GraphQL.Types;
using NPOI.XSSF.UserModel;
using RevitMCPGraphQL.RevitUtils;
using System.IO;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class ExportSchedulesToExcelContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<StringGraphType>("exportSchedulesToExcel")
            .Description("Export schedules to an .xlsx file (one sheet per schedule). Itemized schedules get an 'ElementId' first column " +
                         "plus one column per visible field, so the file can be edited and re-imported with importScheduleFromExcel. " +
                         "Non-itemized schedules are exported as displayed. Returns the output file path.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "filePath", Description = "Absolute path of the .xlsx to write." },
                new QueryArgument<ListGraphType<IdGraphType>> { Name = "scheduleIds", Description = "Optional: schedules to export; all if omitted." }
            ))
            .Resolve(ctx =>
            {
                var filePath = ctx.GetArgument<string>("filePath");
                if (!Path.IsPathRooted(filePath)) throw new ExecutionError("filePath must be an absolute path, e.g. C:\\Temp\\schedules.xlsx");
                if (!filePath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)) filePath += ".xlsx";
                var scheduleIds = ctx.GetArgument<List<long>?>("scheduleIds");

                return RevitDispatcher.Invoke(() =>
                {
                    var doc = getDoc() ?? throw new ExecutionError("No active Revit document.");
                    var schedules = new FilteredElementCollector(doc)
                        .OfClass(typeof(ViewSchedule))
                        .Cast<ViewSchedule>()
                        .Where(vs => !vs.IsTitleblockRevisionSchedule && !vs.IsTemplate && !vs.IsInternalKeynoteSchedule);
                    if (scheduleIds is { Count: > 0 })
                    {
                        var idSet = new HashSet<long>(scheduleIds);
                        schedules = schedules.Where(vs => idSet.Contains(vs.Id.Value));
                    }

                    var list = schedules.ToList();
                    if (list.Count == 0) throw new ExecutionError("No matching schedules found.");

                    var workbook = new XSSFWorkbook();
                    var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var vs in list)
                    {
                        var sheet = workbook.CreateSheet(UniqueSheetName(vs, usedNames));
                        var fields = ScheduleFieldHelper.VisibleFields(vs);

                        if (vs.Definition.IsItemized)
                        {
                            var header = sheet.CreateRow(0);
                            header.CreateCell(0).SetCellValue("ElementId");
                            for (var c = 0; c < fields.Count; c++)
                                header.CreateCell(c + 1).SetCellValue(ScheduleFieldHelper.Heading(fields[c]));

                            var r = 1;
                            foreach (var el in ScheduleFieldHelper.Elements(doc, vs))
                            {
                                var row = sheet.CreateRow(r++);
                                row.CreateCell(0).SetCellValue(el.Id.Value.ToString());
                                for (var c = 0; c < fields.Count; c++)
                                {
                                    var p = ScheduleFieldHelper.GetParameter(doc, el, fields[c]);
                                    row.CreateCell(c + 1).SetCellValue(p == null ? string.Empty : ParameterValueFormatter.GetValue(p, doc, true));
                                }
                            }
                        }
                        else
                        {
                            var body = vs.GetTableData()?.GetSectionData(SectionType.Body);
                            if (body == null) continue;
                            for (var r = 0; r < body.NumberOfRows; r++)
                            {
                                var row = sheet.CreateRow(r);
                                for (var c = 0; c < body.NumberOfColumns; c++)
                                    row.CreateCell(c).SetCellValue(vs.GetCellText(SectionType.Body, r, c) ?? string.Empty);
                            }
                        }
                    }

                    var dir = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write))
                        workbook.Write(fs, leaveOpen: false);
                    workbook.Close();
                    return filePath;
                });
            });
    }

    private static string UniqueSheetName(ViewSchedule vs, HashSet<string> used)
    {
        var name = string.IsNullOrWhiteSpace(vs.Name) ? $"Schedule_{vs.Id.Value}" : vs.Name;
        foreach (var ch in new[] { ':', '\\', '/', '?', '*', '[', ']' }) name = name.Replace(ch, '_');
        if (name.Length > 31) name = name.Substring(0, 31);
        var candidate = name;
        var i = 1;
        while (!used.Add(candidate))
        {
            var suffix = $"_{i++}";
            candidate = (name.Length + suffix.Length > 31 ? name.Substring(0, 31 - suffix.Length) : name) + suffix;
        }
        return candidate;
    }
}
