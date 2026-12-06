using System.Reflection;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;

namespace RevitMCPGraphQL.Scripting;

/// <summary>
/// Finds the entry point of a compiled script / external DLL and binds its parameters by type or by name.
/// Supported parameter kinds:
///  ScriptContext, UIApplication, UIDocument, Document, Application (Revit), JObject / IDictionary (all args),
///  any other type: taken from args by parameter name (JSON converted), else the parameter default value.
/// Revit API types are matched by full name so DLLs built against another copy of the Revit API still bind.
/// </summary>
internal static class MethodBinder
{
    private static readonly string[] DefaultMethodNames = { "Execute", "Run", "Main" };

    public static MethodInfo FindEntryPoint(Assembly asm, string? typeName, string? methodName)
    {
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

        if (!string.IsNullOrWhiteSpace(typeName))
        {
            types = types.Where(t => t.FullName == typeName || t.Name == typeName).ToArray();
            if (types.Length == 0)
                throw new InvalidOperationException($"Type '{typeName}' not found in {asm.GetName().Name}.");
        }

        var names = string.IsNullOrWhiteSpace(methodName) ? DefaultMethodNames : new[] { methodName! };
        foreach (var name in names)
        {
            foreach (var t in types)
            {
                var m = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(mi => mi.Name == name && !mi.IsGenericMethodDefinition && !mi.IsSpecialName &&
                                          (mi.IsStatic || HasParameterlessCtor(t)));
                if (m != null) return m;
            }
        }

        var where = string.IsNullOrWhiteSpace(typeName) ? asm.GetName().Name : typeName;
        throw new InvalidOperationException(
            $"No entry method found in {where}. Expected a method named {string.Join("/", names)} " +
            "(static, or on a class with a parameterless constructor).");
    }

    public static object? Invoke(MethodInfo method, ScriptContext ctx)
    {
        var parameters = method.GetParameters();
        var values = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            values[i] = Bind(parameters[i], ctx);

        object? target = null;
        if (!method.IsStatic)
            target = Activator.CreateInstance(method.DeclaringType!, nonPublic: true);

        // Async scripts: blocking on the task while the Revit UI SynchronizationContext is installed deadlocks Revit
        // (continuations get posted to the thread we are blocking). Run the script under a private context that
        // pumps its continuations on this thread, so code after 'await' still runs on the Revit API thread.
        var previous = SynchronizationContext.Current;
        var pump = new PumpingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            var result = method.Invoke(target, values);
            if (result is Task task)
            {
                pump.RunUntilComplete(task, ScriptTimeout);
                task.GetAwaiter().GetResult(); // rethrow script exceptions
                var resultProp = task.GetType().GetProperty("Result");
                return resultProp != null && resultProp.PropertyType.Name != "VoidTaskResult" ? resultProp.GetValue(task) : null;
            }
            return result;
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw; // unreachable
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>Max time an async script may keep the Revit thread busy waiting (REVIT_MCP_TIMEOUT_SECONDS, default 120).</summary>
    private static TimeSpan ScriptTimeout =>
        TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("REVIT_MCP_TIMEOUT_SECONDS"), out var s) && s > 0 ? s : 120);

    /// <summary>Single-thread context: Post queues work, RunUntilComplete executes it on the calling thread.</summary>
    private sealed class PumpingSynchronizationContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        public override SynchronizationContext CreateCopy() => this;

        public void RunUntilComplete(Task task, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!task.IsCompleted)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException($"Async script did not complete within {timeout.TotalSeconds:0}s.");
                if (_queue.TryTake(out var item, remaining < TimeSpan.FromMilliseconds(50) ? remaining : TimeSpan.FromMilliseconds(50)))
                    item.Callback(item.State);
            }
            // run continuations queued right before completion (e.g. 'finally' blocks)
            while (_queue.TryTake(out var item)) item.Callback(item.State);
        }
    }

    private static object? Bind(ParameterInfo p, ScriptContext ctx)
    {
        var t = p.ParameterType;
        var full = t.FullName;

        if (t == typeof(ScriptContext)) return ctx;
        if (full == typeof(UIApplication).FullName) return ctx.UIApp;
        if (full == typeof(UIDocument).FullName) return ctx.UIDoc;
        if (full == typeof(Document).FullName) return ctx.Doc;
        if (full == typeof(Autodesk.Revit.ApplicationServices.Application).FullName) return ctx.App;
        if (t == typeof(JObject)) return ctx.Args;
        if (t.IsAssignableFrom(typeof(Dictionary<string, object?>)))
            return ctx.Args.ToObject<Dictionary<string, object?>>();

        if (p.Name != null && ctx.Args.TryGetValue(p.Name, StringComparison.OrdinalIgnoreCase, out var token))
        {
            try { return token.ToObject(t); }
            catch (Exception ex)
            {
                throw new ArgumentException($"Argument '{p.Name}' cannot be converted to {t.Name}: {ex.Message}");
            }
        }

        if (p.HasDefaultValue) return p.DefaultValue;
        if (t.IsValueType && Nullable.GetUnderlyingType(t) == null)
            throw new ArgumentException($"Missing required argument '{p.Name}' ({t.Name}).");
        return null;
    }

    private static bool HasParameterlessCtor(Type t) =>
        !t.IsAbstract && t.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null) != null;
}
