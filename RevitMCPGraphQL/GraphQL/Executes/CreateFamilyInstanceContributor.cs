using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.GraphQL.Executes.Inputs;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class CreateFamilyInstanceContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<IdGraphType>("createFamilyInstance")
            .Description("Place a family instance at a point (internal units, feet). symbolId = family type id (see familyTypes). " +
                         "levelId recommended for level-based families; hostId to host on a wall/floor/ceiling (e.g. doors, windows). " +
                         "structuralType: NonStructural (default), Beam, Brace, Column, Footing. Returns the new element id.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<IdGraphType>> { Name = "symbolId" },
                new QueryArgument<NonNullGraphType<PointInputType>> { Name = "location" },
                new QueryArgument<IdGraphType> { Name = "levelId" },
                new QueryArgument<IdGraphType> { Name = "hostId" },
                new QueryArgument<StringGraphType> { Name = "structuralType" }
            ))
            .Resolve(ctx =>
            {
                var symbolId = ctx.GetArgument<long>("symbolId");
                var loc = ctx.GetArgument<Dictionary<string, object>>("location");
                var levelId = ctx.GetArgument<long?>("levelId");
                var hostId = ctx.GetArgument<long?>("hostId");
                var structuralTypeStr = ctx.GetArgument<string?>("structuralType");
                var p = new XYZ(Convert.ToDouble(loc["x"]), Convert.ToDouble(loc["y"]), Convert.ToDouble(loc["z"]));
                var st = Autodesk.Revit.DB.Structure.StructuralType.NonStructural;
                if (!string.IsNullOrWhiteSpace(structuralTypeStr) && !Enum.TryParse(structuralTypeStr, true, out st))
                    throw new ExecutionError($"Unknown structuralType '{structuralTypeStr}'. Use NonStructural, Beam, Brace, Column or Footing.");

                return RevitTx.Run<object?>(getDoc, "Create Family Instance", doc =>
                {
                    var sym = RevitTx.GetElement<FamilySymbol>(doc, symbolId);
                    if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                    var level = levelId is > 0 ? RevitTx.GetElement<Level>(doc, levelId.Value) : null;

                    FamilyInstance fi;
                    if (hostId is > 0)
                    {
                        var host = RevitTx.GetElement(doc, hostId.Value);
                        fi = level != null
                            ? doc.Create.NewFamilyInstance(p, sym, host, level, st)
                            : doc.Create.NewFamilyInstance(p, sym, host, st);
                    }
                    else if (level != null)
                    {
                        fi = doc.Create.NewFamilyInstance(p, sym, level, st);
                    }
                    else
                    {
                        fi = doc.Create.NewFamilyInstance(p, sym, st);
                    }

                    return (fi ?? throw new ExecutionError("Revit could not create the family instance.")).Id.Value;
                });
            });
    }
}
