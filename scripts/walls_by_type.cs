// @description Wall quantities grouped by wall type: count and total length in meters. Optional level filter.
// @transaction none
// @param levelName: string, optional - only walls whose base level has this name
var levelName = ctx.Arg<string>("levelName", null);

var walls = new FilteredElementCollector(doc)
    .OfClass(typeof(Wall))
    .Cast<Wall>()
    .Where(w => levelName == null || (doc.GetElement(w.LevelId) as Level)?.Name == levelName);

return walls
    .GroupBy(w => w.WallType.Name)
    .Select(g => new
    {
        type = g.Key,
        count = g.Count(),
        lengthM = Math.Round(UnitUtils.ConvertFromInternalUnits(
            g.Sum(w => w.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH)?.AsDouble() ?? 0), UnitTypeId.Meters), 2)
    })
    .OrderByDescending(x => x.lengthM)
    .ToList();
