using System.Diagnostics;
using System.IO;
using System.Reflection;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPGraphQL.RevitUtils;

namespace RevitMCPGraphQL.Scripting;

public sealed class CodeExecutionResult
{
    public bool Success { get; set; }
    /// <summary>JSON of the returned value.</summary>
    public string? Result { get; set; }
    /// <summary>Text from Log(...) / Console.WriteLine.</summary>
    public string? Output { get; set; }
    public string? Error { get; set; }
    public string? ErrorType { get; set; }
    public string? StackTrace { get; set; }
    public List<string> CompileErrors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    /// <summary>committed | rolledBack | none | failed</summary>
    public string? Transaction { get; set; }
    public long DurationMs { get; set; }
}

public enum TransactionMode
{
    /// <summary>Run inside one transaction and commit (one undo step in Revit).</summary>
    Commit,
    /// <summary>Run inside a transaction and roll it back: a dry run, nothing is changed.</summary>
    Rollback,
    /// <summary>No transaction: read-only code, or code that manages its own Transaction / TransactionGroup.</summary>
    None
}

/// <summary>Runs compiled snippets and external assemblies on the Revit API thread.</summary>
internal static class ScriptRunner
{
    private static readonly object ConsoleLock = new();

    public static bool IsEnabled
    {
        get
        {
            var v = Environment.GetEnvironmentVariable("REVIT_MCP_ALLOW_CODE");
            return !(string.Equals(v, "0", StringComparison.Ordinal) || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
        }
    }

    public static TransactionMode ParseMode(string? mode) => (mode ?? "commit").Trim().ToLowerInvariant() switch
    {
        "commit" or "auto" or "" => TransactionMode.Commit,
        "rollback" or "dryrun" or "dry_run" or "dry-run" => TransactionMode.Rollback,
        "none" or "readonly" or "read_only" or "manual" => TransactionMode.None,
        _ => throw new ArgumentException($"Unknown transaction mode '{mode}'. Use commit, rollback or none.")
    };

    /// <summary>Compile and run C# code. Called from a background thread.</summary>
    public static CodeExecutionResult RunCode(string code, JObject? args, TransactionMode mode, string? transactionName)
    {
        EnsureEnabled();
        var sw = Stopwatch.StartNew();

        // Compile off the Revit thread: Revit stays responsive while Roslyn works.
        var compiled = ScriptCompiler.Compile(code);
        if (!compiled.Success)
        {
            return new CodeExecutionResult
            {
                Success = false,
                Error = "Compilation failed. Fix the errors (line numbers refer to your code) and retry.",
                ErrorType = "CompilationError",
                CompileErrors = compiled.Errors,
                Warnings = compiled.Warnings,
                Transaction = "none",
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        var result = RevitDispatcher.Invoke(uiApp => ExecuteCompiled(uiApp, code, compiled, args, mode, transactionName ?? "Run C# code"));
        result.Warnings = compiled.Warnings;
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    /// <summary>
    /// Compile and run when already on the Revit API thread (ribbon buttons / external commands):
    /// going through the dispatcher there would wait for ourselves.
    /// </summary>
    public static CodeExecutionResult RunCodeInContext(UIApplication uiApp, string code, JObject? args, TransactionMode mode, string transactionName)
    {
        var sw = Stopwatch.StartNew();
        var compiled = ScriptCompiler.Compile(code);
        var result = compiled.Success
            ? ExecuteCompiled(uiApp, code, compiled, args, mode, transactionName)
            : new CodeExecutionResult
            {
                Success = false,
                Error = "Compilation failed:\n" + string.Join("\n", compiled.Errors),
                ErrorType = "CompilationError",
                CompileErrors = compiled.Errors,
                Transaction = "none"
            };
        result.Warnings = compiled.Warnings;
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static CodeExecutionResult ExecuteCompiled(UIApplication uiApp, string code, CompileResult compiled, JObject? args,
        TransactionMode mode, string transactionName)
    {
        using var loader = new ScriptAssemblyLoader(null);
        var asm = loader.LoadFromBytes(compiled.Image!, compiled.Pdb);
        var entry = ScriptCompiler.IsSnippet(code)
            ? asm.GetType(ScriptCompiler.ScriptTypeName)!.GetMethod(ScriptCompiler.ScriptMethodName)!
            : MethodBinder.FindEntryPoint(asm, null, null);
        return Execute(uiApp, entry, args, mode, transactionName);
    }

    /// <summary>Load a DLL (from bytes, no file lock) and run one of its methods.</summary>
    public static CodeExecutionResult RunAssembly(string path, string? typeName, string? methodName, JObject? args,
        TransactionMode mode, string? transactionName)
    {
        EnsureEnabled();
        if (!Path.IsPathRooted(path)) throw new ArgumentException("assemblyPath must be an absolute path to a .dll");
        if (!File.Exists(path)) throw new FileNotFoundException($"Assembly not found: {path}");

        var sw = Stopwatch.StartNew();
        var result = RevitDispatcher.Invoke(uiApp =>
        {
            using var loader = new ScriptAssemblyLoader(Path.GetDirectoryName(path));
            Assembly asm;
            try
            {
                asm = loader.LoadFromFile(path);
            }
            catch (BadImageFormatException ex)
            {
                return Fail(ex, "none");
            }
            MethodInfo entry;
            try
            {
                entry = MethodBinder.FindEntryPoint(asm, typeName, methodName);
            }
            catch (Exception ex)
            {
                return Fail(ex, "none");
            }
            return Execute(uiApp, entry, args, mode, transactionName ?? $"Run {Path.GetFileNameWithoutExtension(path)}");
        });
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static CodeExecutionResult Execute(UIApplication uiApp, MethodInfo entry, JObject? args, TransactionMode mode, string name)
    {
        var ctx = new ScriptContext(uiApp, args);
        var doc = ctx.Doc;

        // No document, or document already in a transaction: just run.
        if (mode == TransactionMode.None || doc == null || doc.IsModifiable || doc.IsReadOnly)
            return RunCaptured(ctx, entry, "none");

        using var t = new Transaction(doc, "MCP: " + Truncate(name, 60));
        var preprocessor = new RevitTx.CollectingFailuresPreprocessor();
        var opts = t.GetFailureHandlingOptions();
        opts.SetFailuresPreprocessor(preprocessor);
        opts.SetClearAfterRollback(true);
        opts.SetForcedModalHandling(false);
        t.SetFailureHandlingOptions(opts);
        t.Start();

        var result = RunCaptured(ctx, entry, null);
        if (!t.HasStarted() || t.HasEnded())
        {
            // user code committed / rolled back the transaction itself
            result.Transaction ??= "handled by script";
            return result;
        }

        if (!result.Success || mode == TransactionMode.Rollback)
        {
            t.RollBack();
            result.Transaction = result.Success ? "rolledBack (dry run: no changes kept)" : "rolledBack (error)";
            return result;
        }

        var status = t.Commit();
        if (status == TransactionStatus.Committed)
        {
            result.Transaction = "committed";
        }
        else
        {
            result.Success = false;
            result.Transaction = "failed";
            result.Error = "Revit rolled the transaction back: " +
                           (preprocessor.Errors.Count > 0 ? string.Join("; ", preprocessor.Errors) : status.ToString());
            result.ErrorType = "TransactionFailed";
        }
        return result;
    }

    private static CodeExecutionResult RunCaptured(ScriptContext ctx, MethodInfo entry, string? transaction)
    {
        lock (ConsoleLock)
        {
            var originalOut = Console.Out;
            var originalErr = Console.Error;
            using var writer = new StringWriter();
            Console.SetOut(writer);
            Console.SetError(writer);
            try
            {
                var value = MethodBinder.Invoke(entry, ctx);
                ctx.AppendRaw(writer.ToString());
                return new CodeExecutionResult
                {
                    Success = true,
                    Result = ResultSerializer.ToJson(value),
                    Output = NullIfEmpty(ctx.Output),
                    Transaction = transaction
                };
            }
            catch (Exception ex)
            {
                ctx.AppendRaw(writer.ToString());
                var r = Fail(ex, transaction);
                r.Output = NullIfEmpty(ctx.Output);
                return r;
            }
            finally
            {
                Console.SetOut(originalOut);
                Console.SetError(originalErr);
            }
        }
    }

    private static CodeExecutionResult Fail(Exception ex, string? transaction)
    {
        while (ex is TargetInvocationException { InnerException: not null } || ex is AggregateException { InnerException: not null })
            ex = ex.InnerException!;
        return new CodeExecutionResult
        {
            Success = false,
            Error = ex.Message,
            ErrorType = ex.GetType().FullName,
            StackTrace = ShortStack(ex),
            Transaction = transaction
        };
    }

    /// <summary>Keep only frames from the script itself (line numbers refer to the user's code).</summary>
    private static string? ShortStack(Exception ex)
    {
        var lines = (ex.StackTrace ?? string.Empty).Split('\n')
            .Where(l => !l.Contains("RevitMCPGraphQL.Scripting.") && !l.Contains("System.Reflection.") && !l.Contains("System.RuntimeMethodHandle"))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(8)
            .ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private static void EnsureEnabled()
    {
        if (!IsEnabled)
            throw new InvalidOperationException("Code execution is disabled on this Revit (REVIT_MCP_ALLOW_CODE=0).");
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.TrimEnd();
    private static string Truncate(string s, int n) => s.Length <= n ? s : s.Substring(0, n);
}
