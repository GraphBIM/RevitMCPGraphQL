namespace RevitMCPGraphQL.GraphQL.Models;

public sealed class ElementDto
{
    public long Id { get; set; }
    public string? UniqueId { get; set; }
    public string? Name { get; set; }
    public long? TypeId { get; set; }
    public string? CategoryName { get; set; }

    public List<ParameterDto> Parameters { get; set; } = new();
    public BoundingBoxDto? BBox { get; set; }
}
