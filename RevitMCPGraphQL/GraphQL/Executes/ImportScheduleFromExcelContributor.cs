using GraphQL;
using GraphQL.Types;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;
using RevitMCPGraphQL.RevitUtils;
using System.IO;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class ImportScheduleFromExcelContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<IntGraphType>("importScheduleFromExcel")
            .Description("Import values from an .xlsx produced by exportSchedulesToExcel (column A = ElementId, other headers = schedule column headings or parameter names). " +
                         "Only changed, writable values are applied, in one transaction. Returns the number of parameter values updated.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "filePath" },
                new QueryArgument<NonNullGraphType<IdGraphType>> { Name = "scheduleId" },
                new QueryArgument<StringGraphType> { Name = "sheetName", Description = "Optional: worksheet name; defaults to the first sheet." }
            ))
            .Resolve(ctx =>
            {
                var filePath = ctx.GetArgument<string>("filePath");
                var scheduleId = ctx.GetArgument<long>("scheduleId");
                var sheetName = ctx.GetArgument<string?>("sheetName");
                if (!File.Exists(filePath)) throw new ExecutionError($"File not found: {filePath}");

                IWorkbook workbook;
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    workbook = new XSSFWorkbook(fs);
                var sheet = string.IsNullOrWhiteSpace(sheetName) ? workbook.GetSheetAt(0) : workbook.GetSheet(sheetName);
                if (sheet == null) throw new ExecutionError($"Worksheet '{sheetName}' not found.");
                var formatter = new DataFormatter(System.Globalization.CultureInfo.InvariantCulture);

                return RevitTx.Run(getDoc, "Import Schedule from Excel", doc =>
                {
                    var vs = RevitTx.GetElement<ViewSchedule>(doc, scheduleId);
                    var fields = ScheduleFieldHelper.VisibleFields(vs);

                    var header = sheet.GetRow(0) ?? throw new ExecutionError("Worksheet has no header row.");
                    var columns = new List<(int Col, string Name, ScheduleField? Field)>();
                    for (int c = 1; c < header.LastCellNum; c++)
                    {
                        var name = formatter.FormatCellValue(header.GetCell(c))?.Trim();
                        if (string.IsNullOrEmpty(name)) continue;
                        var field = fields.FirstOrDefault(f => string.Equals(ScheduleFieldHelper.Heading(f), name, StringComparison.OrdinalIgnoreCase))
                                    ?? fields.FirstOrDefault(f => string.Equals(f.GetName(), name, StringComparison.OrdinalIgnoreCase));
                        columns.Add((c, name!, field));
                    }

                    var updates = 0;
                    var errors = new List<string>();
                    for (int r = 1; r <= sheet.LastRowNum; r++)
                    {
                        var row = sheet.GetRow(r);
                        var idText = row == null ? null : formatter.FormatCellValue(row.GetCell(0));
                        if (!long.TryParse(idText?.Trim(), out var idValue)) continue;
                        var el = doc.GetElement(new ElementId(idValue));
                        if (el == null) { errors.Add($"row {r + 1}: element {idValue} not found"); continue; }

                        foreach (var (col, name, field) in columns)
                        {
                            var p = field != null ? ScheduleFieldHelper.GetParameter(doc, el, field) : el.LookupParameter(name);
                            if (p == null || p.IsReadOnly) continue;
                            var newVal = formatter.FormatCellValue(row!.GetCell(col)) ?? string.Empty;
                            var current = ParameterValueFormatter.GetValue(p, doc, true);
                            if (string.Equals(current, newVal, StringComparison.Ordinal)) continue;
                            if (string.IsNullOrEmpty(newVal) && p.StorageType != StorageType.String) continue;
                            try
                            {
                                var owner = p.Element ?? el;
                                ParameterSetter.Set(owner, p.Definition.Name, newVal);
                                updates++;
                            }
                            catch (Exception ex) { errors.Add($"row {r + 1} '{name}': {ex.Message}"); }
                        }
                    }

                    if (errors.Count > 0 && updates == 0)
                        throw new ExecutionError("Nothing imported. " + string.Join(" | ", errors.Take(20)));
                    return updates;
                });
            });
    }
}
