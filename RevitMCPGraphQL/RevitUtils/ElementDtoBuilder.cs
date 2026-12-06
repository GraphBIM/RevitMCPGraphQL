using GraphQL;
using RevitMCPGraphQL.GraphQL.Models;

namespace RevitMCPGraphQL.RevitUtils;

/// <summary>Options shared by all element-returning queries, read from the GraphQL context.</summary>
internal sealed class ElementQueryOptions
{
    public bool IsUnit { get; init; } = true;
    public bool IncludeTypeParams { get; init; }
    public ISet<string>? ParameterNames { get; init; }
    public bool WantParameters { get; init; } = true;
    public bool WantBBox { get; init; } = true;

    public static ElementQueryOptions FromContext(IResolveFieldContext ctx)
    {
        var names = ctx.HasArgument("parameterNames") ? ctx.GetArgument<List<string>>("parameterNames") : null;
        var sub = ctx.SubFields;
        return new ElementQueryOptions
        {
            IsUnit = !ctx.HasArgument("isUnit") || ctx.GetArgument("isUnit", true),
            IncludeTypeParams = ctx.HasArgument("isIncludeTypeParams") && ctx.GetArgument("isIncludeTypeParams", false),
            ParameterNames = names is { Count: > 0 } ? new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) : null,
            // Only compute expensive fields when the client asked for them.
            WantParameters = sub == null || sub.ContainsKey("parameters"),
            WantBBox = sub == null || sub.ContainsKey("bbox"),
        };
    }
}

internal static class ElementDtoBuilder
{
    public static ElementDto Build(Element e, Document doc, ElementQueryOptions o)
    {
        return new ElementDto
        {
            Id = e.Id?.Value ?? 0,
            UniqueId = e.UniqueId,
            TypeId = e.GetTypeId()?.Value,
            Name = SafeName(e),
            CategoryName = e.Category?.Name,
            Parameters = o.WantParameters
                ? CombinedParametersBuilder.BuildCombinedParameters(e, doc, o.IsUnit, o.IncludeTypeParams, o.ParameterNames)
                : new List<ParameterDto>(),
            BBox = o.WantBBox ? BoundingBoxBuilder.BuildBBoxDto(e, doc) : null
        };
    }

    public static string? SafeName(Element e)
    {
        try { return e.Name; }
        catch { return null; }
    }

    /// <summary>
    /// Apply an optional limit to a lazy sequence before materializing it.
    /// </summary>
    public static IEnumerable<T> ApplyLimit<T>(IEnumerable<T> source, int? limit) =>
        limit is > 0 ? source.Take(limit.Value) : source;

    /// <summary>
    /// Skip/take on the raw elements, before any DTO is built: a deep page (offset 50000) then costs
    /// a cheap enumeration, not 50000 DTOs with their parameters.
    /// </summary>
    public static IEnumerable<T> ApplyPage<T>(IEnumerable<T> source, int? limit, int? offset)
    {
        if (offset is > 0) source = source.Skip(offset.Value);
        return ApplyLimit(source, limit);
    }

    /// <summary>
    /// 'offset' argument for list fields that page natively with <see cref="ApplyPage{T}"/>.
    /// Pagination.AddOffsetToListFields leaves fields that already have it alone.
    /// </summary>
    public static global::GraphQL.Types.QueryArgument OffsetArgument() =>
        new global::GraphQL.Types.QueryArgument<global::GraphQL.Types.IntGraphType>
        {
            Name = "offset",
            Description = "Number of items to skip (for paging). Use with 'limit'."
        };
}

internal static class CategoryResolver
{
    /// <summary>
    /// Resolve a category by display name ("Walls"), BuiltInCategory name ("OST_Walls") or
    /// short enum name ("Walls"). Throws a descriptive error when not found.
    /// </summary>
    public static Category Resolve(Document doc, string name)
    {
        var trimmed = name.Trim();
        var cats = doc.Settings.Categories.Cast<Category>().ToList();

        var byName = cats.FirstOrDefault(c => string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (byName != null) return byName;

        var enumName = trimmed.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) ? trimmed : "OST_" + trimmed;
        if (Enum.TryParse(enumName, true, out BuiltInCategory bic))
        {
            try
            {
                var c = Category.GetCategory(doc, bic);
                if (c != null) return c;
            }
            catch
            {
                // fall through
            }
        }

        // Sub-categories (e.g. "Door Panels") are not in the top-level list
        foreach (var c in cats)
        {
            foreach (Category sc in c.SubCategories)
            {
                if (string.Equals(sc.Name, trimmed, StringComparison.OrdinalIgnoreCase)) return sc;
            }
        }

        throw new ExecutionError(
            $"Category '{name}' not found. Use the 'categories' query to list valid names (display names like 'Walls' or BuiltInCategory names like 'OST_Walls').");
    }
}
