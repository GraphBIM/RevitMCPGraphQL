using GraphQL;
using GraphQL.Types;
using Newtonsoft.Json.Linq;
using RevitMCPGraphQL.Scripting;

namespace RevitMCPGraphQL.GraphQL.Executes;

public sealed class CodeExecutionResultType : ObjectGraphType<CodeExecutionResult>
{
    public CodeExecutionResultType()
    {
        Name = "CodeExecutionResult";
        Field(x => x.Success).Description("True when the code compiled, ran and (if requested) committed.");
        Field(x => x.Result, nullable: true).Description("JSON of the value returned by the code.");
        Field(x => x.Output, nullable: true).Description("Text written with Log(...) or Console.WriteLine.");
        Field(x => x.Error, nullable: true);
        Field(x => x.ErrorType, nullable: true);
        Field(x => x.StackTrace, nullable: true);
        Field<ListGraphType<StringGraphType>>("compileErrors").Resolve(c => c.Source.CompileErrors);
        Field<ListGraphType<StringGraphType>>("warnings").Resolve(c => c.Source.Warnings);
        Field(x => x.Transaction, nullable: true).Description("committed | rolledBack | none | failed");
        Field(x => x.DurationMs);
    }
}

/// <summary>
/// executeCode: compile + run C# inside Revit (Roslyn).
/// executeAssembly: run a method from a .NET DLL built by the user (loaded from bytes, hot-reloadable).
/// </summary>
internal sealed class ExecuteCodeContributor : IMutationContributor
{
    private const string ModeDescription =
        "Transaction mode: 'commit' (default, one undo step), 'rollback' (dry run: changes are discarded), " +
        "'none' (read-only code, or code that opens its own Transaction/TransactionGroup).";

    public void Register(ObjectGraphType mutation, Func<Document?> getDoc)
    {
        mutation.Field<NonNullGraphType<CodeExecutionResultType>>("executeCode")
            .Description(
                "Compile and run C# inside Revit. Either a method body (variables: uiapp, app, uidoc, doc, args (JObject), ctx; " +
                "helper Log(obj); 'return' a value to get it back as JSON) or full classes with a static Execute/Run method " +
                "whose parameters are bound by type (ScriptContext, UIApplication, UIDocument, Document, Application) or by name from args. " +
                "Common usings (System.Linq, Autodesk.Revit.DB, ...) are included. Compile errors come back with line numbers.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "code" },
                new QueryArgument<StringGraphType> { Name = "transactionMode", DefaultValue = "commit", Description = ModeDescription },
                new QueryArgument<StringGraphType> { Name = "transactionName", Description = "Name shown in Revit's Undo list." },
                new QueryArgument<StringGraphType> { Name = "argsJson", Description = "JSON object passed to the code as 'args'." }
            ))
            .Resolve(ctx =>
            {
                var code = ctx.GetArgument<string>("code");
                var mode = ParseMode(ctx.GetArgument<string?>("transactionMode"));
                var args = ParseArgs(ctx.GetArgument<string?>("argsJson"));
                var name = ctx.GetArgument<string?>("transactionName");
                return Guard(() => ScriptRunner.RunCode(code, args, mode, name));
            });

        mutation.Field<NonNullGraphType<CodeExecutionResultType>>("executeAssembly")
            .Description(
                "Load a .NET DLL you built (absolute path; read into memory so it can be rebuilt and re-run without restarting Revit) " +
                "and invoke a method. typeName/methodName optional: defaults to the first static or instance method named Execute/Run/Main. " +
                "Parameters are bound by type (ScriptContext, UIApplication, UIDocument, Document, Application) or by name from argsJson. " +
                "Dependencies are resolved from the DLL's folder.")
            .Arguments(new QueryArguments(
                new QueryArgument<NonNullGraphType<StringGraphType>> { Name = "assemblyPath" },
                new QueryArgument<StringGraphType> { Name = "typeName" },
                new QueryArgument<StringGraphType> { Name = "methodName" },
                new QueryArgument<StringGraphType> { Name = "argsJson" },
                new QueryArgument<StringGraphType> { Name = "transactionMode", DefaultValue = "commit", Description = ModeDescription },
                new QueryArgument<StringGraphType> { Name = "transactionName" }
            ))
            .Resolve(ctx =>
            {
                var path = ctx.GetArgument<string>("assemblyPath");
                var typeName = ctx.GetArgument<string?>("typeName");
                var methodName = ctx.GetArgument<string?>("methodName");
                var mode = ParseMode(ctx.GetArgument<string?>("transactionMode"));
                var args = ParseArgs(ctx.GetArgument<string?>("argsJson"));
                var name = ctx.GetArgument<string?>("transactionName");
                return Guard(() => ScriptRunner.RunAssembly(path, typeName, methodName, args, mode, name));
            });
    }

    private static CodeExecutionResult Guard(Func<CodeExecutionResult> run)
    {
        try
        {
            return run();
        }
        catch (TimeoutException) { throw; }
        catch (Exception ex)
        {
            throw new ExecutionError(ex.Message, ex);
        }
    }

    private static TransactionMode ParseMode(string? mode)
    {
        try { return ScriptRunner.ParseMode(mode); }
        catch (ArgumentException ex) { throw new ExecutionError(ex.Message); }
    }

    private static JObject? ParseArgs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JObject.Parse(json); }
        catch (Exception ex) { throw new ExecutionError("argsJson must be a JSON object: " + ex.Message); }
    }
}
