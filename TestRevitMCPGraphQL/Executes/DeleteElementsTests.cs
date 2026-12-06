using NUnit.Framework;
using TestRevitMCPGraphQL.TestUtils;

namespace TestRevitMCPGraphQL.Executes;

[TestFixture]
public class DeleteElementsTests : BaseGraphQLTest
{
    [Test]
    public async Task DeleteElements_InvalidIds_ReturnsError()
    {
        const string m = "mutation($ids:[ID!]!){ deleteElements(elementIds:$ids) }";
        var error = await PostGraphQlExpectErrorAsync(m, new { ids = new long[] { -1, -2, -3 } });
        Assert.That(error, Is.Not.Empty, "Invalid input must produce a descriptive GraphQL error");
    }
}
