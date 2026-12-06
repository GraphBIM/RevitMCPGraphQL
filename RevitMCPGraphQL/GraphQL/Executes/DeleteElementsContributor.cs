using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class DeleteElementsContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<ListGraphType<IdGraphType>>("deleteElements")
            .Description("Delete elements. Returns ALL element ids actually deleted (including dependents such as hosted doors or tags). Undo with Ctrl+Z in Revit.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<ListGraphType<NonNullGraphType<IdGraphType>>>> { Name = "elementIds" }
            ))
            .Resolve(ctx =>
            {
                var ids = ctx.GetArgument<List<long>>("elementIds");
                return RevitTx.Run(getDoc, "Delete Elements", doc =>
                {
                    var eids = ids.Select(id => RevitTx.GetElement(doc, id).Id).ToList();
                    return doc.Delete(eids).Select(id => id.Value).ToList();
                });
            });
    }
}
