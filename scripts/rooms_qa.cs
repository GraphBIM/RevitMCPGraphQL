// @description Room QA: rooms that are not placed, not enclosed (area 0) or missing number/name. Returns element ids (use select_elements to show them).
// @transaction none
var rooms = new FilteredElementCollector(doc)
    .OfCategory(BuiltInCategory.OST_Rooms)
    .WhereElementIsNotElementType()
    .Cast<Room>()
    .ToList();

var unplaced = rooms.Where(r => r.Location == null).Select(r => r.Id.Value).ToList();
var notEnclosed = rooms.Where(r => r.Location != null && r.Area <= 0).Select(r => r.Id.Value).ToList();
var missingNumberOrName = rooms
    .Where(r => string.IsNullOrWhiteSpace(r.Number) ||
                string.IsNullOrWhiteSpace(r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()))
    .Select(r => r.Id.Value)
    .ToList();

return new { total = rooms.Count, unplaced, notEnclosed, missingNumberOrName };
