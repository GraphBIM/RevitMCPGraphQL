using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class DuplicateViewContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<IdGraphType>("duplicateView")
            .Description("Duplicate a view. Returns the new view id. Optionally rename it.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<IdGraphType>> { Name = "viewId" },
                new QueryArgument<BooleanGraphType> { Name = "withDetailing", DefaultValue = false },
                new QueryArgument<BooleanGraphType> { Name = "asDependent", DefaultValue = false },
                new QueryArgument<StringGraphType> { Name = "newName" }
            ))
            .Resolve(ctx =>
            {
                var viewId = ctx.GetArgument<long>("viewId");
                var withDetailing = ctx.GetArgument("withDetailing", false);
                var asDependent = ctx.GetArgument("asDependent", false);
                var newName = ctx.GetArgument<string?>("newName");
                return RevitTx.Run<object?>(getDoc, "Duplicate View", doc =>
                {
                    var v = RevitTx.GetElement<View>(doc, viewId);
                    var option = asDependent ? ViewDuplicateOption.AsDependent
                        : withDetailing ? ViewDuplicateOption.WithDetailing : ViewDuplicateOption.Duplicate;
                    if (!v.CanViewBeDuplicated(option))
                        throw new ExecutionError($"View '{v.Name}' cannot be duplicated with option {option}.");
                    var newId = v.Duplicate(option);
                    if (!string.IsNullOrWhiteSpace(newName))
                        doc.GetElement(newId).Name = newName;
                    return newId.Value;
                });
            });
    }
}
