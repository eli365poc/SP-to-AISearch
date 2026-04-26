using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace func_project;

/// Resolves user identity + Entra group membership from a delegated bearer token.
/// Shared by SecureSearchFunction and McpSearchFunction.
public class UserContextService
{
    private static JsonWebKeySet? _jwks;
    private static DateTime _jwksExpiry = DateTime.MinValue;
    private static readonly SemaphoreSlim _jwksLock = new(1, 1);

    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UserContextService> _logger;

    public UserContextService(IConfiguration config, IHttpClientFactory httpClientFactory, ILogger<UserContextService> logger)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public record UserContext(string Oid, IReadOnlyList<string> GroupIds);

    public async Task<UserContext> ResolveAsync(string bearerToken, CancellationToken ct)
    {
        var oid = await ValidateAndExtractOidAsync(bearerToken, ct);
        var graphToken = await AcquireGraphTokenOboAsync(bearerToken, ct);
        var groups = await GetTransitiveGroupIdsAsync(graphToken, ct);
        return new UserContext(oid, groups);
    }

    private async Task<string> ValidateAndExtractOidAsync(string token, CancellationToken ct)
    {
        var tenantId = _config["TENANT_ID"]!;
        var clientId = _config["SP_GROUP_CLIENT_ID"]!;

        var keys = await GetJwksKeysAsync(tenantId, ct);

        var handler = new JsonWebTokenHandler();
        var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = new[]
            {
                $"https://login.microsoftonline.com/{tenantId}/v2.0",
                $"https://sts.windows.net/{tenantId}/"
            },
            ValidateAudience = true,
            ValidAudiences = new[] { $"api://{clientId}", clientId },
            ValidateLifetime = true,
            IssuerSigningKeys = keys.Keys,
            ClockSkew = TimeSpan.FromMinutes(5)
        });

        if (!result.IsValid)
            throw new SecurityTokenException(result.Exception?.Message ?? "Token invalid");

        result.Claims.TryGetValue("oid", out var oidObj);
        var oid = oidObj as string;
        if (string.IsNullOrEmpty(oid))
            throw new SecurityTokenException("'oid' claim missing from token");

        return oid;
    }

    private async Task<JsonWebKeySet> GetJwksKeysAsync(string tenantId, CancellationToken ct)
    {
        if (_jwks is not null && DateTime.UtcNow < _jwksExpiry)
            return _jwks;

        await _jwksLock.WaitAsync(ct);
        try
        {
            if (_jwks is not null && DateTime.UtcNow < _jwksExpiry)
                return _jwks;

            var http = _httpClientFactory.CreateClient();
            var json = await http.GetStringAsync(
                $"https://login.microsoftonline.com/{tenantId}/discovery/v2.0/keys", ct);
            _jwks = new JsonWebKeySet(json);
            _jwksExpiry = DateTime.UtcNow.AddHours(24);
            return _jwks;
        }
        finally
        {
            _jwksLock.Release();
        }
    }

    private async Task<string> AcquireGraphTokenOboAsync(string userToken, CancellationToken ct)
    {
        var tenantId = _config["TENANT_ID"]!;
        var clientId = _config["SP_GROUP_CLIENT_ID"]!;
        var clientSecret = _config["SP_GROUP_CLIENT_SECRET"]!;

        var app = ConfidentialClientApplicationBuilder.Create(clientId)
            .WithClientSecret(clientSecret)
            .WithAuthority($"https://login.microsoftonline.com/{tenantId}/v2.0")
            .Build();

        var result = await app
            .AcquireTokenOnBehalfOf(
                new[] { "https://graph.microsoft.com/.default" },
                new UserAssertion(userToken))
            .ExecuteAsync(ct);

        return result.AccessToken;
    }

    private async Task<List<string>> GetTransitiveGroupIdsAsync(string graphToken, CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", graphToken);

        var ids = new List<string>();
        string? url = "https://graph.microsoft.com/v1.0/me/transitiveMemberOf/microsoft.graph.group?$select=id&$top=999";

        while (url is not null)
        {
            var json = await http.GetStringAsync(url, ct);
            var doc = JsonSerializer.Deserialize<JsonElement>(json);

            foreach (var group in doc.GetProperty("value").EnumerateArray())
            {
                var id = group.GetProperty("id").GetString();
                if (!string.IsNullOrEmpty(id))
                    ids.Add(id);
            }

            url = doc.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
        }

        return ids;
    }
}
