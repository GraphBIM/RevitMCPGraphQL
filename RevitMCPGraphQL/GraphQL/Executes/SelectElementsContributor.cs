using GraphQL;
using GraphQL.Types;

namespace RevitMCPGraphQL.GraphQL.Executes;

/// <summary>Select (and optionally zoom to) elements in the Revit UI. Does not modify the model.</summary>
internal sealed class SelectElementsContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<IntGraphType>("selectElements")
            .Description("Select elements in the Revit UI so the user can see them (empty list clears the selection). zoomTo=true zooms the active view to them. Returns the number of elements selected. Does not modify the model.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<ListGraphType<NonNullGraphType<IdGraphType>>>> { Name = "elementIds" },
                new QueryArgument<BooleanGraphType> { Name = "zoomTo", DefaultValue = true }
            ))
            .Resolve(ctx =>
            {
                var ids = ctx.GetArgument<List<long>>("elementIds") ?? new List<long>();
                var zoom = ctx.GetArgument("zoomTo", true);
                return RevitDispatcher.Invoke(uiApp =>
                {
                    var uidoc = uiApp.ActiveUIDocument ?? throw new ExecutionError("No active Revit document.");
                    var doc = uidoc.Document;
                    var valid = ids.Select(i => new ElementId(i)).Where(id => doc.GetElement(id) != null).ToList();
                    uidoc.Selection.SetElementIds(valid);
                    if (zoom && valid.Count > 0)
                    {
                        try { uidoc.ShowElements(valid); }
                        catch { /* elements may not be visible in the active view */ }
                    }
                    return valid.Count;
                });
            });
    }
}
