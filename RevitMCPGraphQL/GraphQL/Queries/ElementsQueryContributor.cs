using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.GraphQL.Models;
using ElementType = RevitMCPGraphQL.GraphQL.Types.ElementType;
using RevitMCPGraphQL.RevitUtils;
using Autodesk.Revit.DB;

namespace RevitMCPGraphQL.GraphQL.Queries;

internal sealed class ElementsQueryContributor : IQueryContributor
{
    public void Register(ObjectGraphType query, Func<Autodesk.Revit.DB.Document?> getDoc)
    {
        query.Field<ListGraphType<ElementType>>("elements")
            .Description("Model elements (instances, not types). Filter by category / family / type name. Only selected fields are computed, so request 'parameters' or 'bbox' only when needed.")
            .Arguments(new QueryArguments(
                new QueryArgument<StringGraphType> { Name = "categoryName", Description = "Optional: category display name ('Walls') or BuiltInCategory name ('OST_Walls')." },
                new QueryArgument<StringGraphType> { Name = "familyName", Description = "Optional: filter elements by family name (case-insensitive)." },
                new QueryArgument<StringGraphType> { Name = "typeName", Description = "Optional: filter elements by type name (case-insensitive)." },
                new QueryArgument<IdGraphType> { Name = "levelId", Description = "Optional: only elements on this level." },
                new QueryArgument<BooleanGraphType> { Name = "inActiveView", Description = "Optional: only elements visible in the active view.", DefaultValue = false },
                new QueryArgument<IntGraphType> { Name = "limit" },
                ElementDtoBuilder.OffsetArgument(),
                new QueryArgument<IdGraphType> { Name = "documentId", Description = "Optional: RevitLinkInstance element id. If omitted or invalid, uses the active document." },
                new QueryArgument<BooleanGraphType> { Name = "isUnit", Description = "If true (default), parameter values include unit symbols; otherwise numeric only.", DefaultValue = true },
                new QueryArgument<BooleanGraphType> { Name = "isIncludeTypeParams", Description = "If true, also include parameters from the element's type.", DefaultValue = false },
                new QueryArgument<ListGraphType<StringGraphType>> { Name = "parameterNames", Description = "Optional: only include parameters whose names are in this list (case-insensitive)." }
            ))
            .Resolve(context =>
            {
                var categoryName = context.GetArgument<string>("categoryName");
                var familyNameArg = context.GetArgument<string>("familyName")?.Trim();
                var typeNameArg = context.GetArgument<string>("typeName")?.Trim();
                var levelId = context.GetArgument<long?>("levelId");
                var inActiveView = context.GetArgument("inActiveView", false);
                var limit = context.GetArgument<int?>("limit");
                var offset = context.GetArgument<int?>("offset");
                var documentId = context.GetArgument<long?>("documentId");
                var options = ElementQueryOptions.FromContext(context);

                return RevitDispatcher.Invoke(uiApp =>
                {
                    var doc = DocumentResolver.ResolveDocument(getDoc(), documentId);
                    if (doc == null) throw new ExecutionError("No active Revit document.");

                    FilteredElementCollector collector;
                    if (inActiveView && documentId is null or <= 0)
                    {
                        var view = uiApp.ActiveUIDocument?.ActiveView
                                   ?? throw new ExecutionError("No active view.");
                        collector = new FilteredElementCollector(doc, view.Id);
                    }
                    else
                    {
                        collector = new FilteredElementCollector(doc);
                    }
                    collector = collector.WhereElementIsNotElementType();

                    if (!string.IsNullOrWhiteSpace(categoryName))
                    {
                        var category = CategoryResolver.Resolve(doc, categoryName!);
                        collector = collector.OfCategoryId(category.Id);
                    }

                    if (levelId is > 0)
                        collector = collector.WherePasses(new ElementLevelFilter(new ElementId(levelId.Value)));

                    IEnumerable<Element> elems = collector;

                    if (!string.IsNullOrWhiteSpace(familyNameArg) || !string.IsNullOrWhiteSpace(typeNameArg))
                    {
                        elems = elems.Where(e =>
                        {
                            var tId = e.GetTypeId();
                            var et = (tId != null && tId != ElementId.InvalidElementId)
                                ? doc.GetElement(tId) as Autodesk.Revit.DB.ElementType
                                : null;

                            if (!string.IsNullOrWhiteSpace(typeNameArg) &&
                                !string.Equals(et?.Name, typeNameArg, StringComparison.OrdinalIgnoreCase))
                                return false;

                            if (!string.IsNullOrWhiteSpace(familyNameArg))
                            {
                                var fn = et?.FamilyName;
                                if (string.IsNullOrEmpty(fn))
                                    fn = e.get_Parameter(BuiltInParameter.ELEM_FAMILY_PARAM)?.AsValueString();
                                if (!string.Equals(fn, familyNameArg, StringComparison.OrdinalIgnoreCase))
                                    return false;
                            }

                            return true;
                        });
                    }

                    // Skip internal/non-model elements that have no category (sketch planes, etc.)
                    elems = elems.Where(e => e.Category != null);

                    return ElementDtoBuilder.ApplyPage(elems, limit, offset)
                        .Select(e => ElementDtoBuilder.Build(e, doc, options))
                        .ToList();
                });
            });
    }
}
