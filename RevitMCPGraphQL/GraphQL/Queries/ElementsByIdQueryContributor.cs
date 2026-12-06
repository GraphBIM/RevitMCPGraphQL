using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.GraphQL.Models;
using RevitMCPGraphQL.RevitUtils;
using Autodesk.Revit.DB;

namespace RevitMCPGraphQL.GraphQL.Queries;

internal sealed class ElementsByIdQueryContributor : IQueryContributor
{
    public void Register(ObjectGraphType query, Func<Autodesk.Revit.DB.Document?> getDoc)
    {
    query.Field<ListGraphType<RevitMCPGraphQL.GraphQL.Types.ElementType>>("elementsById")
            .Arguments(new QueryArguments(
                new QueryArgument<ListGraphType<IdGraphType>> { Name = "ids" },
                new QueryArgument<IdGraphType> { Name = "documentId", Description = "Optional: RevitLinkInstance element id. If omitted or invalid, uses the active document." },
                new QueryArgument<BooleanGraphType> { Name = "isUnit", Description = "If true (default), parameter values include unit symbols; otherwise numeric only.", DefaultValue = true },
                new QueryArgument<BooleanGraphType> { Name = "isIncludeTypeParams", Description = "If true, also include parameters from the element's type.", DefaultValue = false },
                new QueryArgument<ListGraphType<StringGraphType>> { Name = "parameterNames", Description = "Optional: only include parameters whose names are in this list (case-insensitive)." }
            ))
            .Resolve(ctx =>
            {
                var ids = ctx.GetArgument<List<long>>("ids") ?? new List<long>();
                var documentId = ctx.GetArgument<long?>("documentId");
                var options = ElementQueryOptions.FromContext(ctx);
                return RevitDispatcher.Invoke(() =>
                {
                    var doc = DocumentResolver.ResolveDocument(getDoc(), documentId);
                    if (doc == null) throw new ExecutionError("No active Revit document.");
                    if (ids.Count == 0) return new List<ElementDto>();

                    var result = new List<ElementDto>();
                    foreach (var id in ids.Distinct())
                    {
                        var e = doc.GetElement(new ElementId(id));
                        if (e != null) result.Add(ElementDtoBuilder.Build(e, doc, options));
                    }
                    return result;
                });
            });
    }

    

}
