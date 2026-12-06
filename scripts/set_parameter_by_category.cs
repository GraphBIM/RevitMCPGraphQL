// @description Set one parameter to the same value on every element of a category (optionally only where it is empty). One undo step.
// @transaction commit
// @param category: string - category name, e.g. "Doors" or "OST_Doors"
// @param parameter: string - parameter name, e.g. "Comments"
// @param value: string - value to write; numbers may include units, e.g. "2100 mm"
// @param onlyEmpty: bool, optional (default false) - skip elements that already have a value
var categoryName = ctx.Arg<string>("category");
var paramName = ctx.Arg<string>("parameter");
var value = ctx.Arg("value", "");
var onlyEmpty = ctx.Arg("onlyEmpty", false);
if (string.IsNullOrWhiteSpace(categoryName) || string.IsNullOrWhiteSpace(paramName))
    throw new ArgumentException("args.category and args.parameter are required");

var cat = doc.Settings.Categories.Cast<Category>().FirstOrDefault(c =>
    string.Equals(c.Name, categoryName, StringComparison.OrdinalIgnoreCase) ||
    string.Equals(c.BuiltInCategory.ToString(), categoryName, StringComparison.OrdinalIgnoreCase))
    ?? throw new ArgumentException($"Category '{categoryName}' not found");

int updated = 0, skipped = 0;
var failed = new List<long>();
foreach (var e in new FilteredElementCollector(doc).OfCategoryId(cat.Id).WhereElementIsNotElementType())
{
    var p = e.LookupParameter(paramName);
    if (p == null || p.IsReadOnly) { skipped++; continue; }
    if (onlyEmpty && p.HasValue && !string.IsNullOrEmpty(p.AsValueString() ?? p.AsString())) { skipped++; continue; }

    var ok = p.StorageType == StorageType.String ? p.Set(value) : p.SetValueString(value);
    if (ok) updated++; else failed.Add(e.Id.Value);
}

Log($"{cat.Name}.{paramName} = '{value}': {updated} updated, {skipped} skipped, {failed.Count} failed");
return new { updated, skipped, failed };
