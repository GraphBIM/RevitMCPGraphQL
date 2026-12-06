using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class SetElementTypeContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<BooleanGraphType>("setElementType")
            .Description("Change the type of an element (e.g. swap a wall type or door type). typeId must be a compatible type of the same category.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<IdGraphType>> { Name = "elementId" },
                new QueryArgument<NonNullGraphType<IdGraphType>> { Name = "typeId" }
            ))
            .Resolve(ctx =>
            {
                var elementId = ctx.GetArgument<long>("elementId");
                var typeId = ctx.GetArgument<long>("typeId");
                return RevitTx.Run(getDoc, "Set Element Type", doc =>
                {
                    var el = RevitTx.GetElement(doc, elementId);
                    RevitTx.GetElement<Autodesk.Revit.DB.ElementType>(doc, typeId);
                    if (!el.IsValidType(new ElementId(typeId)))
                        throw new ExecutionError($"Type {typeId} is not a valid type for element {elementId}.");
                    el.ChangeTypeId(new ElementId(typeId));
                    return true;
                });
            });
    }
}
