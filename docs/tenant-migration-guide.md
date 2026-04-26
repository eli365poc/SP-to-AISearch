# Migration Guide: SharePoint Secure-RAG to a New Tenant

**Goal:** Reproduce in a new Entra tenant the same per-user ACL-enforced SharePoint RAG flow we have today — Foundry agent ⇄ MCP server ⇄ AI Search with user identity passthrough — adapted to the new tenant's constraints (existing backend is an ASP.NET Core .NET 8 App Service, not an Azure Function).

**What will be true at the end:**
- Non-developers can onboard new SharePoint libraries the same way we do here: add config keys + create an agent in Foundry, no backend code change per library.
- End users authenticate with their Entra account; the backend enforces ACL against SharePoint permissions via Entra group membership at the Azure AI Search layer.
- The LLM never sees a document the asking user is not authorized to read.

---

## Roles and responsibilities (fill in names before handing off)

| Role | Name | What they do in this guide |
|---|---|---|
| **Entra worker** | _________ | App registrations, API scopes, Graph consent, redirect URIs |
| **Foundry worker** | _________ | Creates Foundry agents and MCP connections in the Foundry portal |
| **Azure Subscription Owner / Contributor** | _________ | Creates/verifies App Configuration, AI Search index, RBAC assignments |
| **Developer (you)** | _________ | Extends the backend App Service with the MCP endpoint + SharePoint sync |

Each major step below is tagged with the role that owns it: **🛡️ Entra**, **🤖 Foundry**, **☁️ Azure Sub**, **💻 Developer**.

---

## Architecture in this tenant

```
[End user] ──Entra ID token──▶ [Frontend App Service]
                                    │
                                    ▼
                          [Backend App Service (.NET 8)]
                           ┌─────────────────────────┐
                           │ Existing endpoints      │
                           │   …                     │
                           │ NEW: /api/mcp/{source}  │  ← MCP server (JSON-RPC 2.0)
                           │ NEW: SharePointSync     │  ← BackgroundService, timer every 5 min
                           └──────┬──────────────────┘
                                  │
                                  ├── reads source config from Azure App Configuration
                                  ├── validates user JWT + OBO → Graph /me/transitiveMemberOf
                                  ├── queries AI Search with search.in() ACL filter
                                  └── returns only authorized chunks to the Foundry agent
                                  ▼
                      [Foundry agent (e.g. SP-Finance-RAG)]
                      attached to MCP tool — OAuth identity passthrough
                      agent has NO retrieval tools of its own
                                  ▼
                           LLM synthesizes answer from
                           ONLY the authorized snippets
```

**Security properties (unchanged from our current implementation):**
- ACL enforced at data retrieval (Azure AI Search OData filter), not in the prompt.
- User identity flows end-to-end via OAuth identity passthrough — no agent-identity or app-only token involved in content retrieval.
- Agent has no file_search / knowledge-base / custom-RAG tool. The MCP tool is the only data path.
- ACL field is `Collection(Edm.String)` with `filterable=true`, queried with `search.in()` — exact match per OID, no analyzer-driven false positives.

---

## Step 0 — Information to gather before starting

Collect these values. Everything downstream depends on them.

| Item | Example | Source |
|---|---|---|
| Tenant ID | `<tenant-guid>` | Entra ID → Overview |
| First SharePoint site ID | `contoso.sharepoint.com,<guid>,<guid>` | Graph Explorer: `GET /sites/{hostname}:/<path>` |
| First SharePoint drive (library) ID | `b!<...>` | `GET /sites/{site-id}/drives` |
| First source id (short identifier) | `finance-docs` | You decide; kebab-case |
| Foundry project name | `<project>` | Foundry portal |
| Backend App Service name + resource group | `app-backend`, `rg-app` | Azure portal |
| App Configuration name | `<existing-appconfig>` | Azure portal |
| Storage account name | `<existing-storage>` | Azure portal |
| AI Search service name | `<existing-search>` | Azure portal |

---

## 🛡️ Entra worker — Phase 1: create the API app registration

This app is the identity users authenticate to when calling the backend MCP endpoint. It also holds the delegated Graph permission the backend uses to resolve the caller's group memberships.

### 1.1 Create the app registration

Portal → **Microsoft Entra ID** → **App registrations** → **+ New registration**.

| Field | Value |
|---|---|
| Name | `sp-rag-api` (or any name that signals "SharePoint RAG API") |
| Supported account types | **Accounts in this organizational directory only** |
| Redirect URI | *leave blank for now — will add Foundry-generated URIs later* |

Click **Register**. Record the **Application (client) ID** — this is the value downstream systems will call `SP_RAG_CLIENT_ID`.

### 1.2 Expose the API scope

Left menu → **Expose an API** → **Set** next to "Application ID URI" → accept the default `api://<client-id>` → **Save**.

Then **+ Add a scope**:

| Field | Value |
|---|---|
| Scope name | `user_impersonation` |
| Who can consent | **Admins and users** |
| Admin consent display name | `Access SharePoint RAG API as the signed-in user` |
| Admin consent description | `Allows the application to call the SharePoint RAG API on behalf of the signed-in user.` |
| User consent display name | `Access SharePoint RAG API on your behalf` |
| User consent description | `Allows the application to access SharePoint documents you are authorized to read.` |
| State | **Enabled** |

**Add scope**. Record the scope URI: `api://<client-id>/user_impersonation` — downstream call it `SP_RAG_SCOPE`.

### 1.3 Add Microsoft Graph delegated permission

Left menu → **API permissions** → **+ Add a permission** → **Microsoft Graph** → **Delegated permissions** → search `GroupMember.Read.All` → check it → **Add permissions**.

Then **Grant admin consent for <tenant>** (top of the page) → **Yes**.

You should see `GroupMember.Read.All` with status **Granted for <tenant>** and **Admin consent required: Yes, Granted**.

### 1.4 Create a client secret

Left menu → **Certificates & secrets** → **+ New client secret**.

- Description: `backend-obo`
- Expires: per your org's policy (6 mo / 12 mo / 24 mo)

Click **Add**. **Immediately copy the `Value`** — this is `SP_RAG_CLIENT_SECRET`. It won't be shown again.

### 1.5 Hand these to the Developer

Send (securely — e.g., via your org's secret manager or a tenant-internal Key Vault):
- `SP_RAG_CLIENT_ID` (the app's client ID)
- `SP_RAG_SCOPE` (`api://<client-id>/user_impersonation`)
- `SP_RAG_CLIENT_SECRET` (the secret value from 1.4)
- `Tenant ID`

**Do not post the secret in chat/email.** Use Key Vault or an equivalent.

### 1.6 Prepare to add redirect URIs later

You don't need to add any redirect URIs yet. **For every Foundry agent the Foundry worker creates**, Foundry will print a URL like:

```
https://global.consent.azure-apim.net/redirect/<project-guid>-<connection-name>
```

Each of those URLs must be added to **Authentication → Web platform → Redirect URIs** on this app registration. The Foundry worker will send you each new URL when they create each new agent.

---

## ☁️ Azure Subscription Owner / Contributor — Phase 2: Azure resource setup

### 2.1 Grant the backend App Service's managed identity the right roles

Assume the backend App Service is `app-backend` with a **system-assigned managed identity** enabled. If not, turn it on: App Service → Identity → System assigned → Status **On** → Save. Record its **Object (principal) ID** — call it `BACKEND_MI_OID`.

Assign these roles to `BACKEND_MI_OID`:

| Scope | Role | Why |
|---|---|---|
| App Configuration resource | **App Configuration Data Reader** | Backend reads source config at runtime |
| Foundry project (the AI Services account) | **Azure AI User** | Backend calls Foundry OpenAI models (if used) |
| AI Search service | **Search Index Data Contributor** | Backend reads + writes ACL-tagged documents |
| Storage account → blob container(s) | **Storage Blob Data Contributor** | Backend sync writes files pulled from SharePoint |

Shell:
```bash
MI=<BACKEND_MI_OID>
RG=<resource-group>

# AI Search
SEARCH_ID=$(az search service show --name <search> --resource-group $RG --query id -o tsv)
az role assignment create --assignee-object-id $MI --assignee-principal-type ServicePrincipal \
  --role "Search Index Data Contributor" --scope $SEARCH_ID

# App Configuration
APPCFG_ID=$(az appconfig show --name <appconfig> --resource-group $RG --query id -o tsv)
az role assignment create --assignee-object-id $MI --assignee-principal-type ServicePrincipal \
  --role "App Configuration Data Reader" --scope $APPCFG_ID

# Foundry project (AIServices account)
AI_ID=$(az cognitiveservices account show --name <foundry-account> --resource-group $RG --query id -o tsv)
az role assignment create --assignee-object-id $MI --assignee-principal-type ServicePrincipal \
  --role "Azure AI User" --scope $AI_ID

# Storage (on the account OR per-container — container is tighter)
STG_ID=$(az storage account show --name <storage> --resource-group $RG --query id -o tsv)
az role assignment create --assignee-object-id $MI --assignee-principal-type ServicePrincipal \
  --role "Storage Blob Data Contributor" --scope $STG_ID
```

### 2.2 Create the first AI Search index (corrected ACL schema)

Paste this JSON to a file `sp-finance-docs-index.json` (rename for each new source):

```json
{
  "name": "sp-finance-docs-index",
  "fields": [
    { "name": "uid", "type": "Edm.String", "key": true, "searchable": true, "retrievable": true, "sortable": true, "analyzer": "keyword" },
    { "name": "snippet", "type": "Edm.String", "searchable": true, "retrievable": true },
    { "name": "blob_url", "type": "Edm.String", "filterable": true, "retrievable": true },
    { "name": "sharepoint_file_path", "type": "Edm.String", "searchable": true, "filterable": true, "retrievable": true },
    { "name": "original_id", "type": "Edm.String", "filterable": true, "retrievable": true, "facetable": true },
    { "name": "allowedEntraGroups", "type": "Collection(Edm.String)", "filterable": true, "retrievable": true }
  ]
}
```

Create it via REST (get an admin key first — AI Search → Settings → Keys → Primary admin key):

```bash
SEARCH_KEY=<admin-key>
curl -s -X PUT "https://<search-service>.search.windows.net/indexes/sp-finance-docs-index?api-version=2024-07-01" \
  -H "api-key: $SEARCH_KEY" -H "Content-Type: application/json" \
  --data-binary @sp-finance-docs-index.json
```

### 2.3 Seed source configuration in Azure App Configuration

```bash
CONN=$(az appconfig credential list --name <appconfig> --resource-group $RG \
  --query "[?name=='Primary'].connectionString | [0]" -o tsv)

ID=finance-docs

az appconfig kv set --connection-string "$CONN" --yes --key "source:$ID:sharepoint_site_id"   --value "<site id>"
az appconfig kv set --connection-string "$CONN" --yes --key "source:$ID:sharepoint_drive_id"  --value "<drive id>"
az appconfig kv set --connection-string "$CONN" --yes --key "source:$ID:blob_container"       --value "ais-$ID"
az appconfig kv set --connection-string "$CONN" --yes --key "source:$ID:search_index"         --value "sp-$ID-index"
az appconfig kv set --connection-string "$CONN" --yes --key "source:$ID:display_name"         --value "Finance Documents"
az appconfig kv set --connection-string "$CONN" --yes --key "_sentinel"                        --value "$(date +%s)"
```

### 2.4 Ensure the blob container exists

```bash
az storage container create --account-name <storage> --auth-mode login \
  --name "ais-finance-docs" --public-access off
```

### 2.5 Give the backend these app settings

Backend App Service → Configuration → Application settings → add:

| Name | Value |
|---|---|
| `SP_RAG_TENANT_ID` | `<tenant id>` |
| `SP_RAG_CLIENT_ID` | from Entra worker 1.5 |
| `SP_RAG_CLIENT_SECRET` | from Entra worker 1.5 (prefer referencing Key Vault: `@Microsoft.KeyVault(SecretUri=…)`) |
| `AZURE_APPCONFIG_ENDPOINT` | `https://<appconfig>.azconfig.io` |
| `SEARCH_ENDPOINT` | `https://<search-service>.search.windows.net` |
| `SEARCH_KEY` | admin key (or use MI if preferred) |

Save + restart App Service after the Developer's deploy lands.

---

## 💻 Developer — Phase 3: extend the backend App Service with the MCP endpoint and SharePoint sync

### 3.1 Add NuGet packages to the backend `.csproj`

```xml
<PackageReference Include="Azure.Identity" Version="1.21.0" />
<PackageReference Include="Azure.Search.Documents" Version="11.7.0" />
<PackageReference Include="Azure.Storage.Blobs" Version="12.27.0" />
<PackageReference Include="Microsoft.Graph" Version="5.103.0" />
<PackageReference Include="Microsoft.Identity.Client" Version="4.83.1" />
<PackageReference Include="Microsoft.IdentityModel.JsonWebTokens" Version="8.15.0" />
<PackageReference Include="Microsoft.Extensions.Configuration.AzureAppConfiguration" Version="8.3.0" />
```

### 3.2 Add `UserContextService.cs`

Copy the file at [UserContextService.cs](c:\Users\azureadmin\func_project\UserContextService.cs) verbatim. Rename the three config keys at the top if you used different names:
- `TENANT_ID` → `SP_RAG_TENANT_ID`
- `SP_GROUP_CLIENT_ID` → `SP_RAG_CLIENT_ID`
- `SP_GROUP_CLIENT_SECRET` → `SP_RAG_CLIENT_SECRET`

### 3.3 Add the MCP endpoint as an ASP.NET Core Minimal API / Controller

The existing Function at [McpSearchFunction.cs](c:\Users\azureadmin\func_project\McpSearchFunction.cs) maps cleanly to a minimal-API endpoint. Skeleton:

```csharp
app.MapPost("/api/mcp/{sourceId}", async (
    string sourceId,
    HttpRequest req,
    IConfiguration cfg,
    UserContextService userContext,
    ILogger<Program> log,
    CancellationToken ct) =>
{
    // Parse JSON-RPC request (id, method, params)
    using var sr = new StreamReader(req.Body);
    var raw = await sr.ReadToEndAsync(ct);
    var request = System.Text.Json.Nodes.JsonNode.Parse(raw);
    var id = request?["id"];
    var method = request?["method"]?.GetValue<string>();

    // Dispatch: initialize | tools/list | tools/call | notifications/initialized | ping
    // (copy the switch statement from McpSearchFunction.RunAsync)

    return Results.Ok(/* JSON-RPC result envelope */);
})
.WithName("McpSearch")
.AllowAnonymous();  // auth is handled inside via JWT validation; Foundry passes the user's bearer
```

The JSON-RPC body handling, CORS headers, and search+filter logic from `McpSearchFunction.CallToolAsync` port over unchanged. Same `allowedEntraGroups/any(g: search.in(g, '<oids>'))` filter.

### 3.4 Register services in `Program.cs`

```csharp
// Azure App Configuration with refresh on _sentinel
var appCfgEndpoint = builder.Configuration["AZURE_APPCONFIG_ENDPOINT"];
if (!string.IsNullOrEmpty(appCfgEndpoint))
{
    builder.Configuration.AddAzureAppConfiguration(opts =>
    {
        opts.Connect(new Uri(appCfgEndpoint), new DefaultAzureCredential())
            .Select("*")
            .ConfigureRefresh(r => r.Register("_sentinel", refreshAll: true)
                                    .SetRefreshInterval(TimeSpan.FromSeconds(30)));
    });
}

builder.Services.AddAzureAppConfiguration();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<UserContextService>();
builder.Services.AddHostedService<SharePointSyncService>();  // see 3.5

// after builder.Build():
app.UseAzureAppConfiguration();
```

### 3.5 Add the SharePoint sync as a `BackgroundService`

Because the new tenant has no sync pipeline today, the backend takes responsibility. A `BackgroundService` ticking every 5 minutes is sufficient for a single-instance App Service Plan. **If the backend is scaled out across instances, add a distributed lock (Blob lease) before running each tick** — otherwise multiple instances will fight.

Rough shape — adapt the existing [SharePointSyncFunction.cs](c:\Users\azureadmin\func_project\SharePointSyncFunction.cs) logic, parameterized by source id:

```csharp
public class SharePointSyncService : BackgroundService
{
    readonly IConfiguration _cfg;
    readonly ILogger<SharePointSyncService> _log;
    // ctor: inject _cfg, _log

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunTickAsync(ct); }
            catch (Exception ex) { _log.LogError(ex, "Sync tick failed"); }
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
    }

    async Task RunTickAsync(CancellationToken ct)
    {
        // Discover every configured source
        var sourceIds = _cfg.AsEnumerable()
            .Where(kv => kv.Key?.StartsWith("source:") == true
                        && kv.Key.EndsWith(":search_index"))
            .Select(kv => kv.Key.Split(':')[1])
            .Distinct().ToList();

        foreach (var id in sourceIds)
        {
            var siteId   = _cfg[$"source:{id}:sharepoint_site_id"];
            var driveId  = _cfg[$"source:{id}:sharepoint_drive_id"];
            var container = _cfg[$"source:{id}:blob_container"];
            var indexName = _cfg[$"source:{id}:search_index"];
            // 1. Authenticate to Graph with MI (DefaultAzureCredential)
            // 2. Enumerate drive items
            // 3. For each file:
            //    - Download content
            //    - Resolve ACL (permissions) → Entra OIDs
            //    - Upload to blob container with metadata `sharepoint_allowed_groups` (JSON array of OIDs)
            //    - Optionally push a chunked + embedded document to the AI Search index with `allowedEntraGroups` populated
        }
    }
}
```

The retrieval path (MCP `tools/call`) expects docs to have `allowedEntraGroups: string[]`. Write whatever chunking/embedding pipeline you prefer (OpenAI embeddings, Azure AI Search built-in skillset, your choice) — as long as every document ends up with that field populated.

### 3.6 Private-networking considerations (since the tenant is fully private)

- The backend App Service must be VNet-integrated and have a private endpoint, same pattern as the rest of your infra.
- Add private DNS links so the backend can resolve `*.azconfig.io`, `*.search.windows.net`, `*.blob.core.windows.net`, `*.services.ai.azure.com` to their private IPs.
- Foundry's agent runtime (in its own agent subnet) reaches the backend via the private endpoint. Confirm that `privatelink.azurewebsites.net` is linked to the VNet the Foundry agent subnet uses.
- Foundry's **control plane** may call the MCP endpoint from outside the VNet for tool enumeration. If you find it can't reach the backend at all, compare notes with the team: we hit this once on our side and the root cause turned out to be a deployment issue, not the network — so verify the deploy + logs before suspecting the firewall.

### 3.7 Verify locally / in staging

Before handing off, exercise:

```bash
# JSON-RPC initialize — should return protocol info + serverInfo
curl -X POST https://<backend>/api/mcp/finance-docs \
  -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"0"}}}'

# tools/list — should return one tool with dynamic description using display_name
curl -X POST https://<backend>/api/mcp/finance-docs \
  -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'

# tools/call without auth — should return JSON-RPC error code -32002
curl -X POST https://<backend>/api/mcp/finance-docs \
  -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search_documents","arguments":{"query":"x"}}}'
```

Deploy to the backend App Service.

---

## 🤖 Foundry worker — Phase 4: create the Foundry agent

Portal → [Foundry portal](https://ai.azure.com) → the target project → **Agents** → **+ New agent**.

| Field | Value |
|---|---|
| Name | `SP-Finance-RAG` (convention: `SP-<sourceId>-RAG`) |
| Deployment | `gpt-4.1` (or whichever model) |
| Instructions | paste block below, **unchanged** |

```
You are a helpful assistant for SharePoint document Q&A.

When the user asks any question, you MUST first call the search_documents tool to retrieve relevant content. The tool automatically returns only documents that the current user is authorized to read (per SharePoint permissions enforced at the search layer).

Answer strictly from the snippets returned by the tool, citing the File path inline after each claim.
If the tool returns an empty list, tell the user the information is not available to them.
If the tool fails, apologize and suggest retrying.
Do not answer from prior knowledge.
```

**Tools → + Add → MCP (Custom)**:

| Field | Value |
|---|---|
| Remote MCP server endpoint | `https://<backend>/api/mcp/finance-docs` |
| Server label | `finance-docs` |
| Require approval | `never` (or `always` if you want human-in-the-loop per call) |
| Authentication | **OAuth identity passthrough → Custom OAuth** |
| Client ID | `SP_RAG_CLIENT_ID` (from the Entra worker) |
| Client secret | `SP_RAG_CLIENT_SECRET` (from the Entra worker) |
| Auth URL | `https://login.microsoftonline.com/<tenant-id>/oauth2/v2.0/authorize` |
| Token URL | `https://login.microsoftonline.com/<tenant-id>/oauth2/v2.0/token` |
| Refresh URL | `https://login.microsoftonline.com/<tenant-id>/oauth2/v2.0/token` |
| Scopes | `api://<SP_RAG_CLIENT_ID>/user_impersonation` |

Save the agent. Foundry prints a **redirect URL** of the form:
```
https://global.consent.azure-apim.net/redirect/<project-guid>-finance-docs
```
**Send this URL to the Entra worker** (secure channel or ticket).

---

## 🛡️ Entra worker — Phase 5: register the redirect URL

Entra → App registrations → `sp-rag-api` → **Authentication**. If no **Web** platform exists, click **+ Add a platform** → **Web** → paste the Foundry-issued redirect URL → **Configure**. Otherwise just **+ Add URI** under the existing Web platform → paste → **Save** at the top.

*Every new Foundry agent → one new redirect URL → add it here.* Plan on ~30 seconds of portal work per agent.

---

## Phase 6 — End-to-end verification

From a regular user's machine:

1. Foundry portal → `SP-Finance-RAG` → **Try in playground**.
2. First message triggers the OAuth consent dialog — sign in as a user who has access in SharePoint to at least one file in the library.
3. Ask a query whose answer is in a doc that user can read.

Expected:
- The agent shows it's calling `search_documents`.
- If `require_approval=never`, you get the answer directly. Otherwise approve the tool call.
- The answer is synthesized from real snippets with `File:` citations.

Now repeat as a *different* user who does **not** have SharePoint access to that library — expect "the information is not available to you".

### Per-role verification checklists

**🛡️ Entra worker**
- [ ] `sp-rag-api` app registration exists; scope `api://.../user_impersonation` is enabled
- [ ] `GroupMember.Read.All` delegated; admin consent granted for the tenant
- [ ] Client secret created and stored in Key Vault
- [ ] Every Foundry-issued redirect URL is in the app's Web platform

**☁️ Azure Subscription Owner**
- [ ] Backend App Service MI has `Azure AI User`, `App Configuration Data Reader`, `Search Index Data Contributor`, `Storage Blob Data Contributor`
- [ ] AI Search index with `allowedEntraGroups: Collection(Edm.String), filterable=true`
- [ ] App Configuration seeded with `source:<id>:*` and `_sentinel`
- [ ] Blob container `ais-<id>` exists

**💻 Developer**
- [ ] `UserContextService` present, configured with this tenant's identifiers
- [ ] `/api/mcp/{sourceId}` endpoint responds with correct JSON-RPC to `initialize`, `tools/list`
- [ ] `tools/call` without auth returns error code `-32002`
- [ ] `tools/call` with a valid user token returns ACL-filtered docs
- [ ] `SharePointSyncService` BackgroundService runs on timer and populates AI Search with `allowedEntraGroups`

**🤖 Foundry worker**
- [ ] Agent `SP-Finance-RAG` exists with exactly one MCP tool
- [ ] Instructions direct the agent to call `search_documents` first
- [ ] Every new agent's redirect URL is sent to the Entra worker the same day

---

## Adding additional SharePoint libraries later

Once the first source is live, each new library is about 10 minutes of portal work:

1. **☁️ Azure Sub**: create a new AI Search index (clone the JSON, rename), create blob container, add `source:<new-id>:*` keys to App Configuration, bump `_sentinel`.
2. **🤖 Foundry worker**: create a new agent wired to `/api/mcp/<new-id>` with the same OAuth passthrough settings. Send the new redirect URL to Entra worker.
3. **🛡️ Entra worker**: add the redirect URL to `sp-rag-api`.

**No backend code change per library** — the `BackgroundService` and the MCP endpoint both discover new sources from App Configuration on the next sentinel refresh.

---

## Troubleshooting

| Symptom | Likely cause | Fix |
|---|---|---|
| Foundry agent responds "information is not available" on every query | Agent instructions tell it not to use tools | Re-paste the instructions from Phase 4 |
| Agent calls tool, backend returns 200, but result is always empty | Doc's `allowedEntraGroups` doesn't include the user's OID or any of their Entra group IDs | Have the user query `GET /me/transitiveMemberOf/microsoft.graph.group` in Graph Explorer and confirm at least one of those IDs appears in a doc's `allowedEntraGroups` |
| Backend returns 401 "Missing Authorization" | Foundry didn't forward user token — OAuth connection misconfigured | Re-check every OAuth field in Phase 4 against Entra worker values |
| Backend returns 503 / Application Error | Worker crashed at startup — usually a missing transitive DLL or wrong app setting | Check App Service Logs → Application Logs. Full redeploy if bin/publish contents were partial |
| "ERR_BAD_REQUEST 403" on first call after long idle | Transient OAuth refresh-token hiccup (we've seen it once) | Retry. If persistent, have the user sign out + back in to force fresh consent |
| Foundry consent page redirects back to "redirect_uri mismatch" | Forgot to register the agent's redirect URL on `sp-rag-api` | Add it under Authentication → Web → Save |
| Tool enumeration fails with 403 | Backend unreachable OR Foundry's control plane blocked by network restrictions. Check private DNS zone links first, then firewall rules on the backend App Service | If backend is reachable from inside the VNet but not from Foundry's control plane, compare against the existing agent that works in the tenant — that config is the template |

---

## Timeline estimate

| Phase | Owner | Effort |
|---|---|---|
| 1 — Entra app reg | Entra worker | 15 min |
| 2 — Azure resources | Azure Sub Owner | 30 min |
| 3 — Backend code + deploy | Developer | 3–6 hours (includes SharePoint sync implementation) |
| 4 — Foundry agent creation | Foundry worker | 10 min |
| 5 — Redirect URI | Entra worker | 2 min |
| 6 — E2E verification | All | 15 min |

**First library end-to-end: half a day if all three workers are available in parallel.**
**Each subsequent library: ~15 minutes of portal work, zero code.**
