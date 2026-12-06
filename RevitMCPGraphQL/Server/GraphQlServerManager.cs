using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Autodesk.Revit.UI;
using Newtonsoft.Json;

namespace RevitMCPGraphQL.Server;

/// <summary>
/// Owns the lifetime of the HTTP GraphQL server inside Revit and publishes a discovery file
/// (%LOCALAPPDATA%\RevitMCPGraphQL\servers\&lt;pid&gt;.json) so MCP clients can find the port automatically.
/// </summary>
public static class GraphQlServerManager
{
    private static readonly object Sync = new();
    private static HttpGraphQlServer? _server;
    private static string? _revitVersion;

    /// <summary>
    /// Per-session secret required on /graphql and /schema (header X-Revit-MCP-Token or Authorization: Bearer).
    /// Published only in the discovery file, which lives in the user's profile, so other users / web pages can't call
    /// the API (it can run arbitrary code). Override with REVIT_MCP_TOKEN; set REVIT_MCP_TOKEN=none to disable (not recommended).
    /// </summary>
    public static string? Token { get; } = CreateToken();

    public const int DefaultPortStart = 5000;
    public const int DefaultPortEnd = 6000;

    public static bool IsRunning => _server?.IsRunning == true;
    public static int? Port => _server?.Port;
    public static string? Url => _server == null ? null : $"http://localhost:{_server.Port}/graphql";

    public static string DiscoveryDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitMCPGraphQL", "servers");

    private static string DiscoveryFile => Path.Combine(DiscoveryDirectory, $"{Process.GetCurrentProcess().Id}.json");

    /// <summary>
    /// Active document of the running Revit session. Safe to call from any thread: when called off the
    /// Revit API thread the lookup is marshalled through the dispatcher.
    /// </summary>
    public static Document? GetActiveDocument()
    {
        if (!RevitDispatcher.IsInitialized) return null;
        return RevitDispatcher.Invoke(app => app.ActiveUIDocument?.Document);
    }

    public static void SetRevitVersion(string? version) => _revitVersion = version;

    /// <summary>Start the server (idempotent). Returns the GraphQL URL.</summary>
    public static string StartServer()
    {
        lock (Sync)
        {
            RevitDispatcher.Init();
            if (_server is { IsRunning: true }) return Url!;

            var preferred = ReadPreferredPort();
            Exception? last = null;
            foreach (var port in CandidatePorts(preferred))
            {
                var server = new HttpGraphQlServer(GetActiveDocument, Token);
                try
                {
                    server.Start(port);
                    _server = server;
                    WriteDiscoveryFile();
                    return Url!;
                }
                catch (Exception ex)
                {
                    last = ex;
                    server.Stop();
                }
            }

            throw new InvalidOperationException($"Could not start GraphQL server on any port {DefaultPortStart}-{DefaultPortEnd}: {last?.Message}", last);
        }
    }

    public static void StopServer()
    {
        lock (Sync)
        {
            _server?.Stop();
            _server = null;
            DeleteDiscoveryFile();
        }
    }

    /// <summary>Called from OnShutdown.</summary>
    public static void Shutdown()
    {
        try { StopServer(); } catch { /* ignore on shutdown */ }
    }

    // ---- Ribbon command entry points ----

    public static bool Start(ExternalCommandData commandData, ref string message)
    {
        try
        {
            var wasRunning = IsRunning;
            var url = StartServer();
            TaskDialog.Show("Revit MCP GraphQL",
                (wasRunning ? "Server is already running.\n\n" : "Server started.\n\n") +
                $"GraphQL: {url}\nHealth:  http://localhost:{Port}/health\n\n" +
                "MCP clients (Claude Desktop, VS Code, ...) discover this port automatically.");
            return true;
        }
        catch (Exception e)
        {
            message = $"Error starting GraphQL server: {e.Message}";
            TaskDialog.Show("Error", message);
            return false;
        }
    }

    public static void Stop()
    {
        if (IsRunning)
        {
            StopServer();
            TaskDialog.Show("Revit MCP GraphQL", "Server stopped.");
        }
        else
        {
            TaskDialog.Show("Revit MCP GraphQL", "Server is not running.");
        }
    }

    // ---- helpers ----

    private static string? CreateToken()
    {
        var env = Environment.GetEnvironmentVariable("REVIT_MCP_TOKEN");
        if (string.Equals(env, "none", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrWhiteSpace(env)) return env!.Trim();
        var bytes = new byte[24];
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    private static int? ReadPreferredPort()
    {
        var env = Environment.GetEnvironmentVariable("REVIT_MCP_PORT");
        return int.TryParse(env, out var p) && p > 0 && p < 65536 ? p : null;
    }

    private static IEnumerable<int> CandidatePorts(int? preferred)
    {
        if (preferred.HasValue) yield return preferred.Value;
        for (var p = DefaultPortStart; p <= DefaultPortEnd; p++)
        {
            if (p == preferred) continue;
            if (IsPortFree(p)) yield return p;
        }
    }

    private static bool IsPortFree(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { listener.Stop(); } catch { /* ignore */ }
        }
    }

    private static void WriteDiscoveryFile()
    {
        try
        {
            Directory.CreateDirectory(DiscoveryDirectory);
            var info = new
            {
                pid = Process.GetCurrentProcess().Id,
                port = Port,
                url = Url,
                token = Token,
                revitVersion = _revitVersion,
                codeExecution = Scripting.ScriptRunner.IsEnabled,
                startedAt = DateTime.UtcNow.ToString("o")
            };
            File.WriteAllText(DiscoveryFile, JsonConvert.SerializeObject(info, Formatting.Indented));
        }
        catch
        {
            // discovery is best-effort
        }
    }

    private static void DeleteDiscoveryFile()
    {
        try
        {
            if (File.Exists(DiscoveryFile)) File.Delete(DiscoveryFile);
        }
        catch
        {
            // ignore
        }
    }
}
