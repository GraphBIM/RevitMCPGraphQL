using GraphQL;
using GraphQL.Types;
using RevitMCPGraphQL.GraphQL.Executes.Inputs;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.GraphQL.Executes;

internal sealed class SetElementParametersBatchContributor : IMutationContributor
{
    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<BooleanGraphType>("setElementParametersBatch")
            .Description("Set many parameters on many elements in ONE transaction (one undo step). Atomic: if any value fails, nothing is changed and the error lists every failure.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<ListGraphType<NonNullGraphType<ElementParametersInputType>>>> { Name = "inputs" }
            ))
            .Resolve(context =>
            {
                var inputs = context.GetArgument<List<Dictionary<string, object>>>("inputs") ?? new();
                if (inputs.Count == 0)
                    throw new ExecutionError("inputs is empty: pass at least one { elementId, parameters: [{ parameterName, value }] }.");
                return RevitTx.Run(getDoc, "Set Multiple Parameters", doc =>
                {
                    var errors = new List<string>();
                    foreach (var input in inputs)
                    {
                        var elementId = Convert.ToInt64(input["elementId"]);
                        var element = doc.GetElement(new ElementId(elementId));
                        if (element == null) { errors.Add($"Element {elementId} not found"); continue; }
                        if (input["parameters"] is not IEnumerable<object> paramList) continue;
                        foreach (var paramObj in paramList)
                        {
                            if (paramObj is not IDictionary<string, object> pd) continue;
                            var paramName = Convert.ToString(pd["parameterName"]) ?? string.Empty;
                            var value = pd.TryGetValue("value", out var v) ? Convert.ToString(v) : null;
                            try { ParameterSetter.Set(element, paramName, value); }
                            catch (Exception ex) { errors.Add($"{elementId}.{paramName}: {ex.Message}"); }
                        }
                    }
                    if (errors.Count > 0)
                        throw new ExecutionError("No changes applied. " + string.Join(" | ", errors.Take(50)));
                    return true;
                });
            });
    }
}
