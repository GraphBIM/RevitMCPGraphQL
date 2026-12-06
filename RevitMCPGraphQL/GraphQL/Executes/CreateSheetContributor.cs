using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class CreateSheetContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<IdGraphType>("createSheet")
            .Description("Create a sheet. titleBlockTypeId: a title block FamilySymbol id (see familyTypes with categoryName 'Title Blocks'); omitted = no title block. Returns the new sheet id.")
            .Arguments(new QueryArguments(
                new QueryArgument<IdGraphType> { Name = "titleBlockTypeId" },
                new QueryArgument<StringGraphType> { Name = "sheetNumber" },
                new QueryArgument<StringGraphType> { Name = "sheetName" }
            ))
            .Resolve(ctx =>
            {
                var tbId = ctx.GetArgument<long?>("titleBlockTypeId");
                var number = ctx.GetArgument<string?>("sheetNumber");
                var name = ctx.GetArgument<string?>("sheetName");
                if (tbId is <= 0)
                    throw new ExecutionError($"Invalid titleBlockTypeId {tbId}. Omit it for a sheet without title block, or use a 'Title Blocks' family type id from familyTypes.");
                return RevitTx.Run<object?>(getDoc, "Create Sheet", doc =>
                {
                    var tbTypeId = ElementId.InvalidElementId;
                    if (tbId is > 0)
                    {
                        var titleBlock = RevitTx.GetElement<FamilySymbol>(doc, tbId.Value);
                        if (!titleBlock.IsActive) titleBlock.Activate();
                        tbTypeId = titleBlock.Id;
                    }
                    var sheet = ViewSheet.Create(doc, tbTypeId)
                                ?? throw new ExecutionError("Revit could not create the sheet.");
                    if (!string.IsNullOrWhiteSpace(number)) sheet.SheetNumber = number;
                    if (!string.IsNullOrWhiteSpace(name)) sheet.Name = name;
                    return sheet.Id.Value;
                });
            });
    }
}
