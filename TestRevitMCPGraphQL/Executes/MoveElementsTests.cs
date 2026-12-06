using NUnit.Framework;
using TestRevitMCPGraphQL.TestUtils;

namespace TestRevitMCPGraphQL.Executes;

[TestFixture]
public class MoveElementsTests : BaseGraphQLTest
{
    [Test]
    public async Task MoveElements_EmptyList_ReturnsError()
    {
        const string m = "mutation($ids:[ID!]!,$t:VectorInput!){ moveElements(elementIds:$ids, translation:$t) }";
        var error = await PostGraphQlExpectErrorAsync(m, new { ids = Array.Empty<long>(), t = new { x = 0.0, y = 0.0, z = 0.0 } });
        Assert.That(error, Is.Not.Empty, "Invalid input must produce a descriptive GraphQL error");
    }
}
