using NUnit.Framework;
using TestRevitMCPGraphQL.TestUtils;

namespace TestRevitMCPGraphQL.Executes;

[TestFixture]
public class CreateSheetTests : BaseGraphQLTest
{
    [Test]
    public async Task CreateSheet_InvalidTitleBlock_ReturnsError()
    {
        const string m = "mutation($tb:ID){ createSheet(titleBlockTypeId:$tb) }";
        var error = await PostGraphQlExpectErrorAsync(m, new { tb = -1L });
        Assert.That(error, Is.Not.Empty, "Invalid input must produce a descriptive GraphQL error");
    }
}
