using System.Text.Json.Nodes;
using NUnit.Framework;
using TestRevitMCPGraphQL.TestUtils;

namespace TestRevitMCPGraphQL.Executes;

[TestFixture]
public class ExecuteCodeTests : BaseGraphQLTest
{
    private const string Fields = "success result output error compileErrors transaction";

    private static async Task<JsonNode> Run(string code, string mode = "none", string? argsJson = null)
    {
        var m = $"mutation($c:String!,$m:String,$a:String){{ executeCode(code:$c, transactionMode:$m, argsJson:$a){{ {Fields} }} }}";
        var data = await PostGraphQlAsync(m, new { c = code, m = mode, a = argsJson });
        return data!["executeCode"]!;
    }

    [Test]
    public async Task Snippet_ReturnsValueAndLog()
    {
        var r = await Run("Log(\"hi\");\nreturn new { title = doc.Title, n = args.Value<int>(\"n\") * 2 };", argsJson: "{\"n\":21}");
        Assert.That(r["success"]!.GetValue<bool>(), Is.True, r.ToJsonString());
        var result = JsonNode.Parse(r["result"]!.GetValue<string>())!;
        Assert.That(result["n"]!.GetValue<int>(), Is.EqualTo(42));
        Assert.That(r["output"]!.GetValue<string>(), Does.Contain("hi"));
    }

    [Test]
    public async Task CompileError_ReportsLineNumber()
    {
        var r = await Run("var x = 1;\nvar y = doc.NoSuchMember;\nreturn x;");
        Assert.That(r["success"]!.GetValue<bool>(), Is.False);
        Assert.That(r["compileErrors"]!.ToJsonString(), Does.Contain("line 2"));
    }

    [Test]
    public async Task Rollback_DiscardsChanges()
    {
        // Create a level inside a dry-run transaction: it must not exist afterwards.
        var r = await Run("var l = Level.Create(doc, 1234.5); l.Name = \"MCP_DRYRUN_LEVEL\"; return l.Id;", "rollback");
        Assert.That(r["success"]!.GetValue<bool>(), Is.True, r.ToJsonString());
        Assert.That(r["transaction"]!.GetValue<string>(), Does.StartWith("rolledBack"));

        var check = await Run("return new FilteredElementCollector(doc).OfClass(typeof(Level)).Any(e => e.Name == \"MCP_DRYRUN_LEVEL\");");
        Assert.That(check["result"]!.GetValue<string>(), Is.EqualTo("false"));
    }

    [Test]
    public async Task AsyncScript_DoesNotDeadlockRevit()
    {
        // await must resume on the Revit thread (Revit API used after the await) and not hang Revit.
        var r = await Run("public static class A { public static async System.Threading.Tasks.Task<object> Execute(Document doc) " +
                          "{ await System.Threading.Tasks.Task.Delay(10); return doc.Title; } }");
        Assert.That(r["success"]!.GetValue<bool>(), Is.True, r.ToJsonString());
    }

    [Test]
    public async Task RuntimeException_IsReported()
    {
        var r = await Run("throw new InvalidOperationException(\"boom\");");
        Assert.That(r["success"]!.GetValue<bool>(), Is.False);
        Assert.That(r["error"]!.GetValue<string>(), Does.Contain("boom"));
    }
}
