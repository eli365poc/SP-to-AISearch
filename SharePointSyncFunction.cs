using System.Text.Json;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;

namespace func_project;

/// Iterates every "source:&lt;id&gt;:*" entry from Azure App Configuration, then for each
/// source pulls SharePoint files via Microsoft Graph (with managed identity), unions
/// the per-file ACL into a single "sharepoint_allowed_groups" metadata array of Entra
/// Object IDs, and writes the file to its configured blob container. The downstream
/// AI Search indexer maps that metadata into a Collection(Edm.String) ACL field, which
/// the MCP server queries with search.in() to enforce per-user authorization.
public class SharePointSyncFunction
{
    private readonly ILogger _logger;
    private readonly IConfiguration _config;

    public SharePointSyncFunction(ILoggerFactory loggerFactory, IConfiguration config)
    {
        _logger = loggerFactory.CreateLogger<SharePointSyncFunction>();
        _config = config;
    }

    [Function("SharePointSyncFunction")]
    public async Task Run([TimerTrigger("0 */5 * * * *")] TimerInfo myTimer, CancellationToken ct)
    {
        var storageUri = _config["StorageAccountUri"];
        if (string.IsNullOrEmpty(storageUri))
        {
            _logger.LogWarning("StorageAccountUri not configured; skipping sync.");
            return;
        }

        var sourceIds = _config.AsEnumerable()
            .Where(kv => kv.Key?.StartsWith("source:", StringComparison.Ordinal) == true
                         && kv.Key.EndsWith(":search_index", StringComparison.Ordinal))
            .Select(kv => kv.Key.Split(':')[1])
            .Distinct()
            .ToList();

        if (sourceIds.Count == 0)
        {
            _logger.LogInformation("No sources configured (no 'source:*:search_index' keys present in App Configuration).");
            return;
        }

        var credential = new DefaultAzureCredential();
        var graph = new GraphServiceClient(credential);
        var blobService = new BlobServiceClient(new Uri(storageUri), credential);

        foreach (var sourceId in sourceIds)
        {
            try
            {
                await SyncSourceAsync(sourceId, graph, blobService, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sync failed for source {sourceId}", sourceId);
            }
        }
    }

    private async Task SyncSourceAsync(
        string sourceId,
        GraphServiceClient graph,
        BlobServiceClient blob,
        CancellationToken ct)
    {
        var driveId = _config[$"source:{sourceId}:sharepoint_drive_id"];
        var containerName = _config[$"source:{sourceId}:blob_container"];

        if (string.IsNullOrEmpty(driveId) || string.IsNullOrEmpty(containerName))
        {
            _logger.LogWarning(
                "Source {sourceId} is missing required keys (sharepoint_drive_id and/or blob_container); skipping.",
                sourceId);
            return;
        }

        _logger.LogInformation("Sync starting for source {sourceId} → container {container}", sourceId, containerName);

        var container = blob.GetBlobContainerClient(containerName);
        await container.CreateIfNotExistsAsync(cancellationToken: ct);

        var driveItems = await graph.Drives[driveId].Items["root"].Children.GetAsync(cancellationToken: ct);
        if (driveItems?.Value == null)
        {
            _logger.LogInformation("Source {sourceId}: drive returned no items.", sourceId);
            return;
        }

        var processed = 0;
        foreach (var item in driveItems.Value.Where(i => i.File != null))
        {
            try
            {
                await SyncItemAsync(graph, container, driveId, item, ct);
                processed++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Source {sourceId}: failed to sync file {fileName}", sourceId, item.Name);
            }
        }

        _logger.LogInformation("Sync complete for source {sourceId}: {count} file(s) processed.", sourceId, processed);
    }

    private static async Task SyncItemAsync(
        GraphServiceClient graph,
        BlobContainerClient container,
        string driveId,
        DriveItem item,
        CancellationToken ct)
    {
        var contentStream = await graph.Drives[driveId].Items[item.Id].Content.GetAsync(cancellationToken: ct);
        if (contentStream == null) return;

        var permissions = await graph.Drives[driveId].Items[item.Id].Permissions.GetAsync(cancellationToken: ct);
        var perms = permissions?.Value ?? new List<Permission>();

        // Union user OIDs and group OIDs into one list (Entra Object IDs).
        // The MCP server's filter checks user.oid + transitive group OIDs against this single set.
        var allowedOids = perms
            .SelectMany(p => new[]
            {
                p.GrantedToV2?.User?.Id,
                p.GrantedToV2?.Group?.Id
            })
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToArray();

        var blobClient = container.GetBlobClient(item.Name!);
        var uploadOptions = new BlobUploadOptions
        {
            Metadata = new Dictionary<string, string>
            {
                { "OriginalId", item.Id ?? "" },
                { "sharepoint_allowed_groups", JsonSerializer.Serialize(allowedOids) },
                { "sharepoint_file_path", item.WebUrl ?? "" }
            }
        };

        await blobClient.UploadAsync(contentStream, uploadOptions, ct);
    }
}
