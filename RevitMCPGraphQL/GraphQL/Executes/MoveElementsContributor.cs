using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.GraphQL.Executes.Inputs;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class MoveElementsContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<BooleanGraphType>("moveElements")
            .Description("Move elements by a translation vector in Revit internal units (feet).")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<ListGraphType<NonNullGraphType<IdGraphType>>>> { Name = "elementIds" },
                new QueryArgument<NonNullGraphType<VectorInputType>> { Name = "translation" }
            ))
            .Resolve(ctx =>
            {
                var ids = ctx.GetArgument<List<long>>("elementIds");
                var v = ctx.GetArgument<Dictionary<string, object>>("translation");
                var vec = new XYZ(Convert.ToDouble(v["x"]), Convert.ToDouble(v["y"]), Convert.ToDouble(v["z"]));
                return RevitTx.Run(getDoc, "Move Elements", doc =>
                {
                    var eids = ids.Select(id => RevitTx.GetElement(doc, id).Id).ToList();
                    ElementTransformUtils.MoveElements(doc, eids, vec);
                    return true;
                });
            });
    }
}
