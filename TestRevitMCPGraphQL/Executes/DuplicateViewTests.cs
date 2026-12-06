using NUnit.Framework;
using TestRevitMCPGraphQL.TestUtils;

namespace TestRevitMCPGraphQL.Executes;

[TestFixture]
public class DuplicateViewTests : BaseGraphQLTest
{
    [Test]
    public async Task DuplicateView_InvalidId_ReturnsError()
    {
        const string m = "mutation($id:ID!,$d:Boolean){ duplicateView(viewId:$id, withDetailing:$d) }";
        var error = await PostGraphQlExpectErrorAsync(m, new { id = -1, d = false });
        Assert.That(error, Is.Not.Empty, "Invalid input must produce a descriptive GraphQL error");
    }
}
