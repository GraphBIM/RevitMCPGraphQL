using NUnit.Framework;
using TestRevitMCPGraphQL.TestUtils;

namespace TestRevitMCPGraphQL.Executes;

[TestFixture]
public class SetElementParametersBatchTests : BaseGraphQLTest
{
    [Test]
    public async Task SetElementParametersBatch_Empty_ReturnsError()
    {
        const string m = "mutation($inputs:[ElementParametersInput!]!){ setElementParametersBatch(inputs:$inputs) }";
        var error = await PostGraphQlExpectErrorAsync(m, new { inputs = Array.Empty<object>() });
        Assert.That(error, Is.Not.Empty, "Invalid input must produce a descriptive GraphQL error");
    }
}
