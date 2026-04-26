# SharePoint Secure-RAG Function App

An Azure Functions (.NET 8 isolated worker) implementation of a **per-user-ACL-enforced retrieval pipeline** for SharePoint content. Provides:

1. **Ingestion** — pulls files from one or more SharePoint document libraries, extracts each file's permissions as Entra Object IDs, and uploads to blob storage with the ACL embedded in metadata.
2. **MCP server** — JSON-RPC 2.0 endpoint that exposes a `search_documents` tool to Azure AI Foundry agents. Validates the calling user's bearer token, resolves their Entra group memberships via OBO, and applies a strict ACL filter on Azure AI Search before any content reaches the LLM.

The LLM never sees a document the asking user is not authorized to read. Enforcement happens at the data retrieval layer, not in the prompt — prompt injection cannot bypass it.

---

## Architecture

```
                ┌─────────────┐
                │ End user    │ Entra ID
                └──────┬──────┘
                       │ bearer token (api://<api-app>/user_impersonation)
                       ▼
         ┌──────────────────────────────┐
         │ Foundry agent                │ tool: MCP w/ OAuth identity passthrough
         │   no retrieval tools of own  │
         └──────────────┬───────────────┘
                        │ user's token forwarded
                        ▼
         ┌──────────────────────────────┐
         │ MCP server (this repo)       │  POST /api/mcp/{sourceId}
         │  1. validate JWT             │
         │  2. OBO → Graph token        │
         │  3. /me/transitiveMemberOf   │
         │  4. AI Search with filter:   │
         │     allowedEntraGroups/any(  │
         │       g: search.in(g, oids)) │
         └──────────────┬───────────────┘
                        │ only authorized chunks
                        ▼
                 LLM synthesizes answer

    ┌──────────────────────────────────────────────────┐
    │ Periodic ingest (timer trigger, every 5 min):    │
    │   for each source in App Configuration:          │
    │     SharePoint → Blob (with ACL metadata)        │
    │     → AI Search indexer populates                │
    │       allowedEntraGroups: Collection(Edm.String) │
    └──────────────────────────────────────────────────┘
```

---

## What's in this repo

| File | Purpose |
|---|---|
| `Program.cs` | Functions host bootstrap + Azure App Configuration provider |
| `UserContextService.cs` | JWT validation + OBO + Graph group resolution |
| `McpSearchFunction.cs` | MCP-over-HTTP server (JSON-RPC 2.0) at `POST /api/mcp/{sourceId}` |
| `SharePointSyncFunction.cs` | Timer-triggered ingester. Iterates every `source:*` config entry |
| `ops/sp-hr-docs-index.json` | AI Search index schema template (rename `name` per source) |
| `ops/sp-hr-docs-seed.json` | Sample document shape, demonstrates `allowedEntraGroups` format |
| `docs/tenant-migration-guide.md` | Role-tagged step-by-step guide for setting this up in any tenant |
| `local.settings.sample.json` | Template — copy to `local.settings.json` and fill in your values |

---

## Required Azure resources

- **Azure AI Foundry** project (the agent's home)
- **Azure AI Search** service (Standard tier or above for filterable collections)
- **Azure Storage** account with a blob container per source
- **Azure App Configuration** (Standard SKU if you need private endpoints)
- **Azure Function App** running .NET 8 isolated, with system-assigned managed identity
- **Entra app registration** exposing `api://<client-id>/user_impersonation` and granted `GroupMember.Read.All` (delegated, admin consent)

---

## Configuration

### Function App settings

| Name | Description |
|---|---|
| `TENANT_ID` | Entra tenant GUID |
| `SP_GROUP_CLIENT_ID` | Client ID of the API app registration |
| `SP_GROUP_CLIENT_SECRET` | Secret of the API app registration (or reference Key Vault: `@Microsoft.KeyVault(SecretUri=…)`) |
| `AZURE_APPCONFIG_ENDPOINT` | `https://<appconfig>.azconfig.io` (omit to bypass App Configuration) |
| `StorageAccountUri` | `https://<storage>.blob.core.windows.net` (used by the sync function) |
| `SEARCH_ENDPOINT` | `https://<search>.search.windows.net` |
| `SEARCH_KEY` | Admin or query key |
| `FOUNDRY_PROJECT_ENDPOINT` | Optional — only if you call Foundry agents from this function |
| `FOUNDRY_AGENT_NAME`, `FOUNDRY_MODEL` | Optional — synthesis-side configuration |

### Per-source keys in Azure App Configuration

For every SharePoint library you want to expose:

```
source:<source-id>:sharepoint_drive_id   = "b!<drive-guid>"
source:<source-id>:blob_container        = "ais-<source-id>"
source:<source-id>:search_index          = "sp-<source-id>-index"
source:<source-id>:display_name          = "Human-friendly name"
source:<source-id>:sharepoint_site_id    = "<host>,<site-guid>,<web-guid>"   # informational
_sentinel                                = "<bump-on-change>"
```

The `_sentinel` key is watched by the Azure App Configuration provider — bumping it forces a refresh within 30 seconds without a function restart.

### Required RBAC for the Function App's managed identity

| Scope | Role |
|---|---|
| App Configuration resource | App Configuration Data Reader |
| AI Search service | Search Index Data Contributor |
| Storage account / container | Storage Blob Data Contributor |
| Foundry project (AI Services account) | Azure AI User (only if synthesis runs in this function) |

---

## Quick start

```bash
# Restore + build
dotnet restore
dotnet build -c Release

# Local run (requires local.settings.json — see local.settings.sample.json)
func start

# Deploy
dotnet publish -c Release -o bin/publish
# … then upload contents of bin/publish to your Function App via Kudu zip-deploy,
# az CLI, or your CI pipeline.
```

Onboarding a new SharePoint library after the system is running: see [docs/tenant-migration-guide.md](docs/tenant-migration-guide.md).

---

## Security properties

- **LLM is untrusted.** It never evaluates permissions and never sees content the user isn't authorized to see.
- **ACL enforced at the data layer**, not in the prompt. The OData filter `allowedEntraGroups/any(g: search.in(g, '<oids>'))` runs inside Azure AI Search — there is no path that returns unauthorized chunks to the LLM.
- **Foundry agent has no retrieval primitive of its own.** It must be configured with the MCP tool as the *only* data path.
- **User identity flows end-to-end via OAuth identity passthrough** (Foundry Custom OAuth). The MCP server validates the bearer token's audience, issuer, signature, and lifetime before any access.
- **ACL field is `Collection(Edm.String)` with `filterable=true`** — `search.in()` does exact, atomic matches per OID; no analyzer-driven false positives.

---

## License

This repository is intentionally unlicensed; consult the project owner before reuse.
