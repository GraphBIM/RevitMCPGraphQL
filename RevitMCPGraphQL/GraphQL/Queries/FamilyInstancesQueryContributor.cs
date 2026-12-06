using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.GraphQL.Models;
using RevitMCPGraphQL.GraphQL.Types;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Queries;

internal sealed class FamilyInstancesQueryContributor : IQueryContributor
{
    public void Register(ObjectGraphType query, Func<Autodesk.Revit.DB.Document?> getDoc)
    {
        query.Field<ListGraphType<FamilyInstanceType>>("familyInstances")
            .Arguments(new QueryArguments(
                new QueryArgument<StringGraphType> { Name = "categoryName" },
                new QueryArgument<StringGraphType> { Name = "familyName" },
                new QueryArgument<StringGraphType> { Name = "typeName" },
                new QueryArgument<IntGraphType> { Name = "limit" },
                ElementDtoBuilder.OffsetArgument(),
                new QueryArgument<IdGraphType> { Name = "documentId", Description = "Optional: RevitLinkInstance element id. If omitted or invalid, uses the active document." }
            ))
            .Resolve(ctx =>
            {
                var categoryName = ctx.GetArgument<string>("categoryName");
                var familyName = ctx.GetArgument<string>("familyName");
                var typeName = ctx.GetArgument<string>("typeName");
                var limit = ctx.GetArgument<int?>("limit");
                var offset = ctx.GetArgument<int?>("offset");
                var documentId = ctx.GetArgument<long?>("documentId");
                // parameters are the expensive part: only for the page, and only when asked for
                var wantParams = ctx.SubFields == null || ctx.SubFields.ContainsKey("parameters");

                return RevitDispatcher.Invoke(() =>
                {
                    var doc = DocumentResolver.ResolveDocument(getDoc(), documentId);
                    if (doc == null) return new List<FamilyInstanceDto>();

                    IEnumerable<FamilyInstance> inst = new FilteredElementCollector(doc)
                        .OfClass(typeof(FamilyInstance))
                        .Cast<FamilyInstance>();

                    if (!string.IsNullOrEmpty(categoryName))
                        inst = inst.Where(i => i.Category != null && i.Category.Name == categoryName);
                    if (!string.IsNullOrEmpty(familyName))
                        inst = inst.Where(i => i.Symbol?.Family?.Name == familyName);
                    if (!string.IsNullOrEmpty(typeName))
                        inst = inst.Where(i => i.Symbol?.Name == typeName);

                    // Sort on cheap keys, page, then build DTOs for the page only.
                    var page = ElementDtoBuilder.ApplyPage(inst
                            .Select(i => (i, family: i.Symbol?.Family?.Name, type: i.Symbol?.Name, name: i.Name))
                            .OrderBy(x => x.family)
                            .ThenBy(x => x.type)
                            .ThenBy(x => x.name)
                            .ThenBy(x => x.i.Id.Value),
                        limit, offset);

                    return page.Select(x => new FamilyInstanceDto
                        {
                            Id = x.i.Id.Value,
                            Name = x.name,
                            FamilyName = x.family,
                            TypeName = x.type,
                            CategoryName = x.i.Category?.Name,
                            LevelId = x.i.LevelId?.Value,
                            Parameters = !wantParams ? new List<ParameterDto>() : x.i.Parameters
                                .Cast<Parameter>()
                                .Where(p => p?.Definition != null)
                                .Select(p => new ParameterDto { Name = p.Definition!.Name, Value = p.AsValueString() })
                                .ToList()
                        })
                        .ToList();
                });
            });
    }
}
