using NUnit.Framework;
using TestRevitMCPGraphQL.TestUtils;

namespace TestRevitMCPGraphQL.Executes;

[TestFixture]
public class SetElementParameterTests : BaseGraphQLTest
{
    [Test]
    public async Task SetElementParameter_InvalidId_ReturnsError()
    {
        const string m = "mutation($elementId:ID!,$parameterName:String!,$value:String!){ setElementParameter(elementId:$elementId, parameterName:$parameterName, value:$value) }";
        var error = await PostGraphQlExpectErrorAsync(m, new { elementId = -1, parameterName = "Comments", value = "Test" });
        Assert.That(error, Is.Not.Empty, "Invalid input must produce a descriptive GraphQL error");
    }
}
