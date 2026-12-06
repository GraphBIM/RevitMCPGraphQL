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

    /// <summary>
    /// How long a request may wait for Revit to start it (Revit busy: modal dialog, running command...).
    /// A request that never started is cancelled: nothing happens in Revit.
    /// </summary>
    public static TimeSpan Timeout { get; set; } = ReadSeconds("REVIT_MCP_TIMEOUT_SECONDS", 120);

    /// <summary>
    /// How long a request that Revit has started may run in total (big model, heavy query or script).
    /// Work on the Revit thread cannot be cancelled, so past this the caller is told it is still running.
    /// </summary>
    public static TimeSpan MaxRunTime { get; set; } = ReadSeconds("REVIT_MCP_MAX_RUN_SECONDS", 600);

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
            // Still queued: cancel it so it never runs against a caller that has given up.
            if (job.Cancel())
                throw new TimeoutException(
                    $"Revit did not start the request within {Timeout.TotalSeconds:0}s, so it was cancelled and nothing was changed. " +
                    "Revit is busy (a modal dialog is open, a command is running, or the user is editing). " +
                    "Close any open dialogs / press Esc in Revit and retry.");

            // Already running on the Revit thread: it cannot be stopped, so wait for it to finish
            // instead of reporting a failure for work that will complete (and commit) anyway.
            var left = MaxRunTime - (DateTime.UtcNow - job.StartedAtUtc);
            if (left < TimeSpan.Zero || !tcs.Task.Wait(left))
                throw new TimeoutException(
                    $"The request is still running in Revit (started {(DateTime.UtcNow - job.StartedAtUtc).TotalSeconds:0}s ago, " +
                    $"limit {MaxRunTime.TotalSeconds:0}s). It was NOT cancelled: model changes it makes are applied when it finishes. " +
                    "Do not run it again. Wait, then check the model; next time use filters / a smaller 'limit'.");
        }

        return tcs.Task.GetAwaiter().GetResult();
    }

    private static TimeSpan ReadSeconds(string variable, double fallback)
    {
        var env = Environment.GetEnvironmentVariable(variable);
        return double.TryParse(env, out var s) && s > 0 ? TimeSpan.FromSeconds(s) : TimeSpan.FromSeconds(fallback);
    }
}

internal sealed class RevitJob
{
    private readonly Action<UIApplication> _action;
    private int _state; // 0 = pending, 1 = running/done, 2 = cancelled

    public RevitJob(Action<UIApplication> action) => _action = action;

    /// <summary>When Revit started running the job (valid once it has started).</summary>
    public DateTime StartedAtUtc { get; private set; }

    /// <summary>Cancels the job if Revit has not started it. False when it is already running or done.</summary>
    public bool Cancel() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;

    public void Run(UIApplication app)
    {
        StartedAtUtc = DateTime.UtcNow;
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
