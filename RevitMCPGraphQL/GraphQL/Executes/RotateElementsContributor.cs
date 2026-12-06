using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.GraphQL.Executes.Inputs;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class RotateElementsContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<BooleanGraphType>("rotateElements")
            .Description("Rotate elements around an axis through 'point' (internal units, feet). Angle in radians; axis usually {x:0,y:0,z:1}.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<ListGraphType<NonNullGraphType<IdGraphType>>>> { Name = "elementIds" },
                new QueryArgument<NonNullGraphType<PointInputType>> { Name = "point" },
                new QueryArgument<NonNullGraphType<VectorInputType>> { Name = "axis" },
                new QueryArgument<NonNullGraphType<FloatGraphType>> { Name = "angle" }
            ))
            .Resolve(ctx =>
            {
                var ids = ctx.GetArgument<List<long>>("elementIds");
                var p = ctx.GetArgument<Dictionary<string, object>>("point");
                var a = ctx.GetArgument<Dictionary<string, object>>("axis");
                var angle = ctx.GetArgument<double>("angle");
                var origin = new XYZ(Convert.ToDouble(p["x"]), Convert.ToDouble(p["y"]), Convert.ToDouble(p["z"]));
                var axis = new XYZ(Convert.ToDouble(a["x"]), Convert.ToDouble(a["y"]), Convert.ToDouble(a["z"]));
                if (axis.IsZeroLength()) throw new ExecutionError("Axis must not be a zero vector.");
                return RevitTx.Run(getDoc, "Rotate Elements", doc =>
                {
                    var eids = ids.Select(id => RevitTx.GetElement(doc, id).Id).ToList();
                    ElementTransformUtils.RotateElements(doc, eids, Line.CreateUnbound(origin, axis.Normalize()), angle);
                    return true;
                });
            });
    }
}
