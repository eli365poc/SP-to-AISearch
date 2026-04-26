using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace func_project;

/// MCP-over-HTTP endpoint. Foundry agents call this with the end user's
/// bearer token (via OAuth identity passthrough). Route: /api/mcp/{sourceId}.
///
/// Implements the subset of MCP needed for tool discovery + calling:
///   - initialize            → advertise protocol version + capabilities
///   - tools/list            → return the single search_documents tool
///   - tools/call            → resolve user identity, apply ACL filter, return chunks
public class McpSearchFunction
{
    private readonly ILogger _logger;
    private readonly IConfiguration _config;
    private readonly UserContextService _userContext;

    private const string ProtocolVersion = "2025-06-18";

    public McpSearchFunction(
        ILoggerFactory loggerFactory,
        IConfiguration config,
        UserContextService userContext)
    {
        _logger = loggerFactory.CreateLogger<McpSearchFunction>();
        _config = config;
        _userContext = userContext;
    }

    [Function("McpSearchOptions")]
    public HttpResponseData Options(
        [HttpTrigger(AuthorizationLevel.Anonymous, "options", Route = "mcp/{sourceId}")] HttpRequestData req,
        string sourceId)
    {
        var resp = req.CreateResponse(HttpStatusCode.NoContent);
        AddCors(resp);
        return resp;
    }

    [Function("McpSearch")]
    public async Task<HttpResponseData> RunAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "mcp/{sourceId}")] HttpRequestData req,
        string sourceId,
        CancellationToken ct)
    {
        // ── Parse JSON-RPC envelope ────────────────────────────────────────
        JsonNode? request;
        try
        {
            using var sr = new StreamReader(req.Body);
            var raw = await sr.ReadToEndAsync(ct);
            request = JsonNode.Parse(raw);
        }
        catch (Exception ex)
        {
            return await JsonRpcErrorAsync(req, null, -32700, $"Parse error: {ex.Message}");
        }
        if (request is null)
            return await JsonRpcErrorAsync(req, null, -32600, "Empty body");

        var id = request["id"];
        var method = request["method"]?.GetValue<string>();
        var prms = request["params"];

        if (string.IsNullOrEmpty(method))
            return await JsonRpcErrorAsync(req, id, -32600, "Missing method");

        _logger.LogInformation("MCP {method} for source {source}", method, sourceId);

        // ── Dispatch ───────────────────────────────────────────────────────
        try
        {
            return method switch
            {
                "initialize"    => await InitializeAsync(req, id, prms, ct),
                "tools/list"    => await ListToolsAsync(req, id, sourceId, ct),
                "tools/call"    => await CallToolAsync(req, id, prms, sourceId, ct),
                "notifications/initialized" => await NoOpAsync(req),
                "ping"          => await JsonRpcResultAsync(req, id, new JsonObject()),
                _               => await JsonRpcErrorAsync(req, id, -32601, $"Method not found: {method}")
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MCP dispatch failed on {method}", method);
            return await JsonRpcErrorAsync(req, id, -32603, $"Internal error: {ex.Message}");
        }
    }

    // ─────────────────────── Method handlers ────────────────────────────

    private Task<HttpResponseData> InitializeAsync(HttpRequestData req, JsonNode? id, JsonNode? prms, CancellationToken ct)
    {
        var result = new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "sp-secure-mcp",
                ["version"] = "1.0.0"
            }
        };
        return JsonRpcResultAsync(req, id, result);
    }

    private Task<HttpResponseData> ListToolsAsync(HttpRequestData req, JsonNode? id, string sourceId, CancellationToken ct)
    {
        var displayName = _config[$"source:{sourceId}:display_name"] ?? sourceId;
        var result = new JsonObject
        {
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "search_documents",
                    ["description"] = $"Search {displayName}. Returns document snippets the CURRENT user is authorized to read, filtered by their Entra group memberships.",
                    ["inputSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["query"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "The natural-language query."
                            },
                            ["top"] = new JsonObject
                            {
                                ["type"] = "integer",
                                ["description"] = "Max number of chunks to return (default 5).",
                                ["default"] = 5
                            }
                        },
                        ["required"] = new JsonArray { "query" }
                    }
                }
            }
        };
        return JsonRpcResultAsync(req, id, result);
    }

    private async Task<HttpResponseData> CallToolAsync(HttpRequestData req, JsonNode? id, JsonNode? prms, string sourceId, CancellationToken ct)
    {
        var toolName = prms?["name"]?.GetValue<string>();
        if (toolName != "search_documents")
            return await JsonRpcErrorAsync(req, id, -32602, $"Unknown tool: {toolName}");

        var args = prms?["arguments"];
        var query = args?["query"]?.GetValue<string>();
        var top = args?["top"]?.GetValue<int?>() ?? 5;

        if (string.IsNullOrWhiteSpace(query))
            return await JsonRpcErrorAsync(req, id, -32602, "Missing required argument 'query'");

        // ── Extract user's bearer token (OAuth identity passthrough) ───────
        if (!req.Headers.TryGetValues("Authorization", out var authValues))
            return await JsonRpcErrorAsync(req, id, -32002, "Missing Authorization header (OAuth passthrough required)");

        var authHeader = authValues.FirstOrDefault() ?? "";
        if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return await JsonRpcErrorAsync(req, id, -32002, "Authorization must use Bearer scheme");

        var userToken = authHeader[7..].Trim();

        // ── Resolve user identity + groups ─────────────────────────────────
        UserContextService.UserContext uc;
        try
        {
            uc = await _userContext.ResolveAsync(userToken, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("User context resolution failed: {msg}", ex.Message);
            return await JsonRpcErrorAsync(req, id, -32001, $"User validation failed: {ex.Message}");
        }

        _logger.LogInformation("MCP call source={source} user={oid} groups={n}", sourceId, uc.Oid, uc.GroupIds.Count);

        // ── Look up source config ──────────────────────────────────────────
        var indexName = _config[$"source:{sourceId}:search_index"];
        if (string.IsNullOrEmpty(indexName))
            return await JsonRpcErrorAsync(req, id, -32602, $"Unknown source '{sourceId}' — no config entry");

        // ── Run ACL-filtered AI Search ─────────────────────────────────────
        List<McpDocument> docs;
        try
        {
            docs = await SearchAsync(indexName, query, uc, top, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Search failed for source {source}", sourceId);
            return await JsonRpcErrorAsync(req, id, -32603, $"Search failed: {ex.Message}");
        }

        // ── Pack as MCP content (text + structured) ────────────────────────
        var sb = new StringBuilder();
        var structured = new JsonArray();
        for (int i = 0; i < docs.Count; i++)
        {
            var d = docs[i];
            sb.AppendLine($"[Source {i + 1}] {d.Path}");
            sb.AppendLine(d.Snippet);
            sb.AppendLine();

            structured.Add(new JsonObject
            {
                ["uid"]     = d.Uid,
                ["snippet"] = d.Snippet,
                ["path"]    = d.Path
            });
        }

        if (docs.Count == 0)
            sb.Append("(No documents accessible to you match this query.)");

        var result = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = sb.ToString()
                }
            },
            ["structuredContent"] = new JsonObject
            {
                ["source_id"] = sourceId,
                ["index"]     = indexName,
                ["user_oid"]  = uc.Oid,
                ["user_groups_count"] = uc.GroupIds.Count,
                ["documents"] = structured
            },
            ["isError"] = false
        };

        return await JsonRpcResultAsync(req, id, result);
    }

    private Task<HttpResponseData> NoOpAsync(HttpRequestData req)
    {
        // Notifications (no id) get a 202. MCP 'notifications/initialized' is one-way.
        var r = req.CreateResponse(HttpStatusCode.Accepted);
        AddCors(r);
        return Task.FromResult(r);
    }

    // ─────────────────────── Search backend ──────────────────────────────

    private async Task<List<McpDocument>> SearchAsync(
        string indexName, string query, UserContextService.UserContext uc, int top, CancellationToken ct)
    {
        var client = new SearchClient(
            new Uri(_config["SEARCH_ENDPOINT"]!),
            indexName,
            new AzureKeyCredential(_config["SEARCH_KEY"]!));

        // ACL filter per architecture brief: Collection(Edm.String) + search.in()
        // Field: allowedEntraGroups (contains both user OIDs and group OIDs — unified)
        var principals = new List<string>(uc.GroupIds) { uc.Oid };
        var escaped = string.Join(",", principals.Select(p => p.Replace("'", "''")));
        var filter = $"allowedEntraGroups/any(g: search.in(g, '{escaped}'))";

        var options = new SearchOptions
        {
            Filter = filter,
            Size = Math.Clamp(top, 1, 20),
            QueryType = SearchQueryType.Simple,
            Select = { "uid", "snippet", "blob_url", "sharepoint_file_path", "allowedEntraGroups", "original_id" }
        };

        var response = await client.SearchAsync<McpSpDocument>(query, options, ct);
        var docs = new List<McpDocument>();
        await foreach (var r in response.Value.GetResultsAsync())
        {
            docs.Add(new McpDocument(
                Uid: r.Document.Uid ?? "",
                Snippet: r.Document.Snippet ?? "",
                Path: r.Document.SharepointFilePath ?? r.Document.BlobUrl ?? ""));
        }
        return docs;
    }

    private record McpDocument(string Uid, string Snippet, string Path);

    private class McpSpDocument
    {
        [System.Text.Json.Serialization.JsonPropertyName("uid")]
        public string? Uid { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("snippet")]
        public string? Snippet { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("blob_url")]
        public string? BlobUrl { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("sharepoint_file_path")]
        public string? SharepointFilePath { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("allowedEntraGroups")]
        public string[]? AllowedEntraGroups { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("original_id")]
        public string? OriginalId { get; set; }
    }

    // ─────────────────────── JSON-RPC helpers ────────────────────────────

    private static async Task<HttpResponseData> JsonRpcResultAsync(HttpRequestData req, JsonNode? id, JsonNode result)
    {
        var resp = req.CreateResponse(HttpStatusCode.OK);
        AddCors(resp);
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"]      = id?.DeepClone(),
            ["result"]  = result
        };
        resp.Headers.Add("Content-Type", "application/json");
        await resp.WriteStringAsync(body.ToJsonString());
        return resp;
    }

    private static async Task<HttpResponseData> JsonRpcErrorAsync(HttpRequestData req, JsonNode? id, int code, string message)
    {
        var resp = req.CreateResponse(HttpStatusCode.OK);
        AddCors(resp);
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"]      = id?.DeepClone(),
            ["error"]   = new JsonObject { ["code"] = code, ["message"] = message }
        };
        resp.Headers.Add("Content-Type", "application/json");
        await resp.WriteStringAsync(body.ToJsonString());
        return resp;
    }

    private static void AddCors(HttpResponseData r)
    {
        r.Headers.Add("Access-Control-Allow-Origin", "*");
        r.Headers.Add("Access-Control-Allow-Methods", "POST, OPTIONS");
        r.Headers.Add("Access-Control-Allow-Headers", "Authorization, Content-Type, Mcp-Session-Id, Mcp-Protocol-Version");
    }
}
