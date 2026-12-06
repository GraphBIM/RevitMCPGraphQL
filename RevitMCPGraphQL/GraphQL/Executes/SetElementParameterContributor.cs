using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class SetElementParameterContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<BooleanGraphType>("setElementParameter")
            .Description("Set one parameter on an element. The value is a string parsed by storage type: text as-is; numbers in project units or with a unit ('3000 mm'); Yes/No as true/false; element-id parameters as an id. Returns true or an error explaining why it failed.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<IdGraphType>> { Name = "elementId" },
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "parameterName", Description = "Parameter display name (case-insensitive) or BuiltInParameter name." },
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "value" }
            ))
            .Resolve(ctx =>
            {
                var elementId = ctx.GetArgument<long>("elementId");
                var name = ctx.GetArgument<string>("parameterName");
                var value = ctx.GetArgument<string>("value");
                return RevitTx.Run(getDoc, "Set Parameter", doc =>
                {
                    ParameterSetter.Set(RevitTx.GetElement(doc, elementId), name, value);
                    return true;
                });
            });
    }
}
