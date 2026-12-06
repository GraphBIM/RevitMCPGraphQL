using System.Collections.Concurrent;
using Autodesk.Revit.UI;

namespace RevitMCPGraphQL;

/// <summary>
/// Marshals work from background (HTTP) threads onto the Revit API thread via an ExternalEvent.
/// </summary>
internal static class RevitDispatcher
{
    private static ExternalEvent? _extEvent;
    private static RevitExternalEventHandler? _handler;
    private static readonly object InitLock = new();

    /// <summary>Default time to wait for Revit to pick up and finish a request.</summary>
    public static TimeSpan Timeout { get; set; } = ReadTimeout();

    public static bool IsInitialized => _extEvent != null;

    /// <summary>True while the current thread is executing inside the Revit API context of this dispatcher.</summary>
    public static bool IsOnRevitThread => RevitExternalEventHandler.InContext;

    /// <summary>Must be called from a valid Revit API context (OnStartup or an external command).</summary>
    public static void Init()
    {
        lock (InitLock)
        {
            if (_extEvent != null) return;
            _handler = new RevitExternalEventHandler();
            _extEvent = ExternalEvent.Create(_handler);
        }
    }

    public static T Invoke<T>(Func<T> func) => Invoke(_ => func());

    public static T Invoke<T>(Func<UIApplication, T> func)
    {
        if (_extEvent == null || _handler == null)
            throw new InvalidOperationException("RevitDispatcher not initialized.");

        // Re-entrant call (e.g. a resolver invoked from inside another Revit-thread job): run inline.
        if (RevitExternalEventHandler.InContext && _handler.CurrentApp != null)
            return func(_handler.CurrentApp);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new RevitJob(app =>
        {
            try { tcs.TrySetResult(func(app)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        _handler.Enqueue(job);
        _extEvent.Raise();

        if (!tcs.Task.Wait(Timeout))
        {
            // Make sure the job does not run later against a caller that has given up.
            job.Cancel();
            throw new TimeoutException(
                $"Revit did not process the request within {Timeout.TotalSeconds:0}s. " +
                "Revit may be busy (a modal dialog is open, a command is running, or the user is editing). " +
                "Close any open dialogs / press Esc in Revit and retry.");
        }

        return tcs.Task.GetAwaiter().GetResult();
    }

    private static TimeSpan ReadTimeout()
    {
        var env = Environment.GetEnvironmentVariable("REVIT_MCP_TIMEOUT_SECONDS");
        return double.TryParse(env, out var s) && s > 0 ? TimeSpan.FromSeconds(s) : TimeSpan.FromSeconds(120);
    }
}

internal sealed class RevitJob
{
    private readonly Action<UIApplication> _action;
    private int _state; // 0 = pending, 1 = running/done, 2 = cancelled

    public RevitJob(Action<UIApplication> action) => _action = action;

    public void Cancel() => Interlocked.CompareExchange(ref _state, 2, 0);

    public void Run(UIApplication app)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
        _action(app);
    }
}

internal sealed class RevitExternalEventHandler : IExternalEventHandler
{
    private readonly ConcurrentQueue<RevitJob> _queue = new();

    [ThreadStatic] private static bool _inContext;
    public static bool InContext => _inContext;

    public UIApplication? CurrentApp { get; private set; }

    public void Enqueue(RevitJob job) => _queue.Enqueue(job);

    public void Execute(UIApplication app)
    {
        // Drain everything: ExternalEvent.Raise() coalesces while an event is pending,
        // so one Execute call may have to serve several queued requests.
        _inContext = true;
        CurrentApp = app;
        try
        {
            while (_queue.TryDequeue(out var job))
            {
                try { job.Run(app); }
                catch { /* job reports its own exceptions via its TaskCompletionSource */ }
            }
        }
        finally
        {
            _inContext = false;
            CurrentApp = null;
        }
    }

    public string GetName() => "Revit MCP GraphQL dispatcher";
}
