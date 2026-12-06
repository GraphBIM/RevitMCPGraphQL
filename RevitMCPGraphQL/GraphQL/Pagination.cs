using System.Collections;
using GraphQL;
using GraphQL.Execution;
using GraphQL.Resolvers;
using GraphQL.Types;

namespace RevitMCPGraphQL.GraphQL;

/// <summary>
/// Adds an 'offset' argument to every list field that already takes 'limit'.
/// The inner resolver is asked for offset+limit items, then the first 'offset' are skipped,
/// so resolvers that apply 'limit' lazily stay efficient.
/// </summary>
internal static class Pagination
{
    public static void AddOffsetToListFields(IComplexGraphType root)
    {
        foreach (var field in root.Fields)
        {
            if (field.Type == null || !IsListType(field.Type)) continue;
            if (field.Arguments?.Find("limit") == null) continue;
            if (field.Arguments.Find("offset") != null) continue;
            var inner = field.Resolver;
            if (inner == null) continue;

            field.Arguments.Add(new QueryArgument<IntGraphType>
            {
                Name = "offset",
                Description = "Number of items to skip (for paging). Use with 'limit'."
            });

            field.Resolver = new FuncFieldResolver<object?>(async ctx =>
            {
                var offset = Math.Max(0, ctx.GetArgument("offset", 0));
                if (offset == 0) return await inner.ResolveAsync(ctx).ConfigureAwait(false);

                var limit = ctx.GetArgument<int?>("limit");
                var args = ctx.Arguments == null
                    ? new Dictionary<string, ArgumentValue>()
                    : new Dictionary<string, ArgumentValue>(ctx.Arguments);
                if (limit is > 0)
                    args["limit"] = new ArgumentValue(limit.Value + offset, ArgumentSource.Literal);

                var newCtx = new ResolveFieldContext(ctx) { Arguments = args };
                var result = await inner.ResolveAsync(newCtx).ConfigureAwait(false);
                return result is IEnumerable e and not string ? e.Cast<object?>().Skip(offset).ToList() : result;
            });
        }
    }

    private static bool IsListType(Type t)
    {
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(NonNullGraphType<>))
            t = t.GetGenericArguments()[0];
        return typeof(ListGraphType).IsAssignableFrom(t);
    }
}
