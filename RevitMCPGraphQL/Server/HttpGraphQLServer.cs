using System.IO;
using System.Net;
using System.Text;
using GraphQL;
using GraphQL.NewtonsoftJson;
using GraphQL.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPGraphQL.GraphQL;

namespace RevitMCPGraphQL.Server;

/// <summary>
/// Minimal HTTP host for the GraphQL schema, based on HttpListener (no ASP.NET dependency inside Revit).
/// Requests are handled concurrently; all Revit API access is serialized by <see cref="RevitDispatcher"/>.
/// </summary>
public sealed class HttpGraphQlServer
{
    private readonly Func<Document?> _getDoc;
    private readonly string? _token;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private ISchema? _schema;
    private readonly IDocumentExecuter _executer = new DocumentExecuter();
    private static readonly GraphQLSerializer Serializer = new(indent: false);

    public HttpGraphQlServer(Func<Document?> getDoc, string? token = null)
    {
        _getDoc = getDoc;
        _token = token;
    }

    public int Port { get; private set; }
    public bool IsRunning => _listener?.IsListening == true;

    /// <summary>Starts listening synchronously (throws if the port cannot be bound) and serves requests in the background.</summary>
    public void Start(int port)
    {
        _schema ??= BuildSchema();

        var listener = new HttpListener();
        // Only "localhost" can be bound without admin rights / urlacl (127.0.0.1 or + would need elevation).
        listener.Prefixes.Add($"http://localhost:{port}/");
        try
        {
            listener.Start();
        }
        catch
        {
            listener.Close();
            throw;
        }

        _listener = listener;
        Port = port;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        Task.Run(() => AcceptLoop(listener, token));
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            if (_listener != null)
            {
                if (_listener.IsListening) _listener.Stop();
                _listener.Close();
            }
        }
        catch
        {
            // ignore
        }
        finally
        {
            _listener = null;
            _cts = null;
        }
    }

    private ISchema BuildSchema()
    {
        var schema = new Schema
        {
            Query = new RevitQueryProvider(_getDoc).GetQuery(),
            Mutation = new RevitMutationProvider(_getDoc).GetMutation()
        };
        schema.Initialize();
        return schema;
    }

    private async Task AcceptLoop(HttpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                if (token.IsCancellationRequested || !listener.IsListening) break;
                continue;
            }
            catch (InvalidOperationException)
            {
                break;
            }

            _ = Task.Run(() => SafeHandle(ctx));
        }
    }

    private void SafeHandle(HttpListenerContext ctx)
    {
        try
        {
            HandleRequest(ctx);
        }
        catch (Exception ex)
        {
            try
            {
                WriteJson(ctx.Response, 500, JsonConvert.SerializeObject(new
                {
                    errors = new[] { new { message = "Internal Server Error: " + ex.Message } }
                }));
            }
            catch
            {
                // client gone
            }
        }
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var path = req.Url?.AbsolutePath?.TrimEnd('/') ?? string.Empty;

        // Browsers always send Origin on cross-site requests: refuse them, so a web page cannot drive Revit
        // (this API can modify the model and run code). No CORS headers are ever sent.
        if (!string.IsNullOrEmpty(req.Headers["Origin"]) || req.HttpMethod == "OPTIONS")
        {
            WriteJson(res, 403, "{\"errors\":[{\"message\":\"Browser requests are not allowed.\"}]}");
            return;
        }

        if (req.HttpMethod == "GET" && (path == string.Empty || path == "/health"))
        {
            WriteJson(res, 200, JsonConvert.SerializeObject(new
            {
                status = "ok",
                server = "RevitMCPGraphQL",
                graphql = $"http://localhost:{Port}/graphql",
                pid = System.Diagnostics.Process.GetCurrentProcess().Id
            }));
            return;
        }

        if (!IsAuthorized(req))
        {
            WriteJson(res, 401, JsonConvert.SerializeObject(new
            {
                errors = new[] { new { message = @"Missing or invalid token. Send header X-Revit-MCP-Token with the token from %LOCALAPPDATA%\RevitMCPGraphQL\servers\<pid>.json" } }
            }));
            return;
        }

        if (path == "/schema" && req.HttpMethod == "GET")
        {
            var sdl = new global::GraphQL.Utilities.SchemaPrinter(_schema!).Print();
            WriteText(res, 200, sdl, "text/plain");
            return;
        }

        if (path != "/graphql")
        {
            WriteJson(res, 404, "{\"errors\":[{\"message\":\"Not found. POST GraphQL to /graphql\"}]}");
            return;
        }

        GraphQlHttpRequest request;
        if (req.HttpMethod == "GET")
        {
            var q = req.QueryString["query"];
            if (string.IsNullOrEmpty(q))
            {
                WriteText(res, 200, "GraphQL endpoint. Send HTTP POST with JSON body: { \"query\": \"...\", \"variables\": {...} }", "text/plain");
                return;
            }

            request = new GraphQlHttpRequest
            {
                Query = q,
                OperationName = req.QueryString["operationName"],
                Variables = string.IsNullOrEmpty(req.QueryString["variables"]) ? null : JObject.Parse(req.QueryString["variables"]!)
            };
        }
        else if (req.HttpMethod == "POST")
        {
            if (req.ContentType == null || !req.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(res, 415, "{\"errors\":[{\"message\":\"Content-Type must be application/json\"}]}");
                return;
            }
            string body;
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
                body = reader.ReadToEnd();
            try
            {
                request = JsonConvert.DeserializeObject<GraphQlHttpRequest>(body) ?? new GraphQlHttpRequest();
            }
            catch (JsonException jex)
            {
                WriteJson(res, 400, JsonConvert.SerializeObject(new { errors = new[] { new { message = "Invalid JSON body: " + jex.Message } } }));
                return;
            }
        }
        else
        {
            WriteJson(res, 405, "{\"errors\":[{\"message\":\"Method not allowed\"}]}");
            return;
        }

        if (string.IsNullOrWhiteSpace(request.Query))
        {
            WriteJson(res, 400, "{\"errors\":[{\"message\":\"Missing 'query' in request body\"}]}");
            return;
        }

        var result = _executer.ExecuteAsync(options =>
        {
            options.Schema = _schema;
            options.Query = request.Query;
            options.OperationName = request.OperationName;
            if (request.Variables != null)
            {
                var native = (Dictionary<string, object?>)ToNative(request.Variables)!;
                options.Variables = new Inputs(native);
            }
            // Surface the real exception message to the client: an LLM needs it to self-correct.
            options.UnhandledExceptionDelegate = context =>
            {
                var ex = context.OriginalException;
                while (ex is AggregateException { InnerException: not null } ae) ex = ae.InnerException!;
                if (ex is System.Reflection.TargetInvocationException { InnerException: not null } tie) ex = tie.InnerException!;
                context.ErrorMessage = ex.Message;
                return Task.CompletedTask;
            };
        }).GetAwaiter().GetResult();

        WriteJson(res, 200, Serializer.Serialize(result));
    }

    private bool IsAuthorized(HttpListenerRequest req)
    {
        if (_token == null) return true;
        var provided = req.Headers["X-Revit-MCP-Token"];
        if (string.IsNullOrEmpty(provided))
        {
            var auth = req.Headers["Authorization"];
            if (auth != null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) provided = auth.Substring(7).Trim();
        }
        if (provided == null || provided.Length != _token.Length) return false;
        var diff = 0;
        for (var i = 0; i < provided.Length; i++) diff |= provided[i] ^ _token[i];
        return diff == 0;
    }

    private static void WriteJson(HttpListenerResponse res, int status, string json) =>
        WriteText(res, status, json, "application/json; charset=utf-8");

    private static void WriteText(HttpListenerResponse res, int status, string text, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        res.StatusCode = status;
        res.ContentType = contentType;
        res.ContentLength64 = bytes.Length;
        res.OutputStream.Write(bytes, 0, bytes.Length);
        res.OutputStream.Close();
    }

    private static object? ToNative(JToken token)
    {
        return token.Type switch
        {
            JTokenType.Object => token.Children<JProperty>()
                .ToDictionary(p => p.Name, p => ToNative(p.Value), StringComparer.Ordinal),
            JTokenType.Array => token.Children().Select(ToNative).ToList(),
            JTokenType.Integer => (long)token,
            JTokenType.Float => (double)token,
            JTokenType.Boolean => (bool)token,
            JTokenType.Null => null,
            JTokenType.String => (string)token!,
            _ => ((JValue)token).Value
        };
    }
}
