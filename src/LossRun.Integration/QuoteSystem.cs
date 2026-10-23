using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace LossRun.Integration;

/// <summary>
/// The mock quote management system (brief 12b), shaped like Guidewire Cloud API: a quote resource with annotations,
/// flags and follow-ups as sub-collections, responses wrapped as <c>{ data: { attributes } }</c>, and every write keyed
/// by <c>Idempotency-Key</c>: a repeated key returns the first response (200, <c>replayed: true</c>) and changes nothing.
/// It also receives the Event Grid CloudEvents. The same logic runs in the deployed mock (Blob storage) and in tests (in memory).
/// </summary>
public sealed class QuoteSystemService(IQuoteSystemStorage storage, TimeProvider clock)
{
    public static readonly string[] Collections = ["annotations", "flags", "followups"];

    public sealed record WriteResult(int Status, JsonObject Body, bool Replayed);

    /// <summary><c>POST /quotes/{id}/{collection}</c> and <c>PUT /quotes/{id}</c> (collection "payload").</summary>
    public async Task<WriteResult> WriteAsync(string quoteId, string collection, string? idempotencyKey, string? correlation, JsonNode? body,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return new WriteResult(400, Error("idempotency-key-required", "Send an Idempotency-Key header."), false);
        }

        if (body is not JsonObject attributes)
        {
            return new WriteResult(400, Error("bad-body", "Send a JSON object."), false);
        }

        if (await storage.GetReplayAsync(idempotencyKey, cancellationToken).ConfigureAwait(false) is { } replay)
        {
            replay["data"]!["attributes"]!["replayed"] = true;
            return new WriteResult(200, replay, true);
        }

        var now = clock.GetUtcNow();
        var id = $"{collection[..Math.Min(3, collection.Length)]}-{Guid.NewGuid():N}"[..16];
        var record = new JsonObject
        {
            ["id"] = id, ["idempotencyKey"] = idempotencyKey, ["lossrunOutboxId"] = correlation, ["receivedAt"] = now.ToString("O"),
            ["attributes"] = attributes.DeepClone(),
        };
        await storage.UpdateQuoteAsync(quoteId, quote =>
        {
            quote["id"] ??= quoteId;
            quote["updatedAt"] = now.ToString("O");
            if (collection == "payload")
            {
                quote["lossRunAnalysis"] = record.DeepClone();
            }
            else
            {
                (quote[collection] as JsonArray ?? (JsonArray)(quote[collection] = new JsonArray())).Add(record.DeepClone());
            }
        }, cancellationToken).ConfigureAwait(false);

        var response = new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["attributes"] = new JsonObject { ["id"] = id, ["quoteId"] = quoteId, ["collection"] = collection, ["idempotencyKey"] = idempotencyKey, ["receivedAt"] = now.ToString("O"), ["replayed"] = false },
                ["links"] = new JsonObject { ["self"] = new JsonObject { ["href"] = $"/quotes/{quoteId}" } },
            },
        };
        // First writer of a key wins; a concurrent duplicate (same key, two instances) is reported as the replay it is.
        if (!await storage.TrySaveReplayAsync(idempotencyKey, response, cancellationToken).ConfigureAwait(false))
        {
            await storage.UpdateQuoteAsync(quoteId, quote => RemoveById(quote, collection, id), cancellationToken).ConfigureAwait(false);
            var first = (await storage.GetReplayAsync(idempotencyKey, cancellationToken).ConfigureAwait(false))!;
            first["data"]!["attributes"]!["replayed"] = true;
            return new WriteResult(200, first, true);
        }

        return new WriteResult(collection == "payload" ? 200 : 201, response, false);
    }

    /// <summary>An Event Grid CloudEvent (structured mode); deduplicated by event id (Event Grid is at-least-once).</summary>
    public async Task<bool> ReceiveEventAsync(JsonObject cloudEvent, CancellationToken cancellationToken = default)
    {
        var id = cloudEvent["id"]?.GetValue<string>() ?? throw new ArgumentException("CloudEvent without id.");
        var replayKey = $"event:{id}";
        if (await storage.GetReplayAsync(replayKey, cancellationToken).ConfigureAwait(false) is not null)
        {
            return false;
        }

        if (cloudEvent["data"] is null && cloudEvent["data_base64"]?.GetValue<string>() is { } b64)
        {
            cloudEvent["data"] = JsonNode.Parse(Convert.FromBase64String(b64)); // binary-mode publishers
        }

        var quoteId = cloudEvent["data"]?["quoteId"]?.GetValue<string>() ?? "_events";
        var entry = new JsonObject
        {
            ["id"] = id, ["source"] = cloudEvent["source"]?.DeepClone(), ["type"] = cloudEvent["type"]?.DeepClone(), ["subject"] = cloudEvent["subject"]?.DeepClone(), ["time"] = cloudEvent["time"]?.DeepClone(),
            ["receivedAt"] = clock.GetUtcNow().ToString("O"), ["data"] = cloudEvent["data"]?.DeepClone(),
        };
        if (!await storage.TrySaveReplayAsync(replayKey, new JsonObject { ["data"] = new JsonObject { ["attributes"] = new JsonObject { ["eventId"] = id } } }, cancellationToken)
            .ConfigureAwait(false))
        {
            return false;
        }

        await storage.UpdateQuoteAsync(quoteId, quote =>
        {
            quote["id"] ??= quoteId;
            (quote["events"] as JsonArray ?? (JsonArray)(quote["events"] = new JsonArray())).Add(entry);
        }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<JsonObject?> GetQuoteAsync(string quoteId, CancellationToken cancellationToken = default) =>
        await storage.GetQuoteAsync(quoteId, cancellationToken).ConfigureAwait(false) is { } q ? new JsonObject { ["data"] = new JsonObject { ["attributes"] = q } } : null;

    public Task<IReadOnlyList<string>> QuoteIdsAsync(CancellationToken cancellationToken = default) => storage.QuoteIdsAsync(cancellationToken);

    private static void RemoveById(JsonObject quote, string collection, string id)
    {
        if (quote[collection] is JsonArray items && items.FirstOrDefault(i => i?["id"]?.GetValue<string>() == id) is { } mine)
        {
            items.Remove(mine);
        }
    }

    private static JsonObject Error(string code, string message) => new() { ["errors"] = new JsonArray(new JsonObject { ["code"] = code, ["message"] = message }) };
}

public interface IQuoteSystemStorage
{
    Task<JsonObject?> GetQuoteAsync(string quoteId, CancellationToken cancellationToken = default);

    /// <summary>Read-modify-write; <paramref name="change"/> may run more than once (optimistic concurrency).</summary>
    Task UpdateQuoteAsync(string quoteId, Action<JsonObject> change, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> QuoteIdsAsync(CancellationToken cancellationToken = default);

    Task<JsonObject?> GetReplayAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Stores the first response for a key; false when the key already has one.</summary>
    Task<bool> TrySaveReplayAsync(string key, JsonObject response, CancellationToken cancellationToken = default);
}

public sealed class InMemoryQuoteSystemStorage : IQuoteSystemStorage
{
    private readonly ConcurrentDictionary<string, JsonObject> _quotes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _replays = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public Task<JsonObject?> GetQuoteAsync(string quoteId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_quotes.TryGetValue(quoteId, out var q) ? (JsonObject?)q.DeepClone() : null);
        }
    }

    public Task UpdateQuoteAsync(string quoteId, Action<JsonObject> change, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            change(_quotes.GetOrAdd(quoteId, _ => []));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> QuoteIdsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([.. _quotes.Keys.Order(StringComparer.Ordinal)]);

    public Task<JsonObject?> GetReplayAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(_replays.TryGetValue(key, out var r) ? JsonNode.Parse(r)!.AsObject() : null);

    public Task<bool> TrySaveReplayAsync(string key, JsonObject response, CancellationToken cancellationToken = default) =>
        Task.FromResult(_replays.TryAdd(key, response.ToJsonString()));
}

/// <summary>Blob layout: <c>quotes/{quoteId}.json</c> (ETag-guarded), <c>idempotency/{sha}.json</c> (create-if-absent).</summary>
public sealed class BlobQuoteSystemStorage(BlobContainerClient container) : IQuoteSystemStorage
{
    private static string QuotePath(string quoteId) => $"quotes/{Uri.EscapeDataString(quoteId)}.json";

    private static string ReplayPath(string key) =>
        $"idempotency/{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))}.json";

    public async Task<JsonObject?> GetQuoteAsync(string quoteId, CancellationToken cancellationToken = default) =>
        (await GetAsync(QuotePath(quoteId), cancellationToken).ConfigureAwait(false))?.Node;

    public async Task UpdateQuoteAsync(string quoteId, Action<JsonObject> change, CancellationToken cancellationToken = default)
    {
        var blob = container.GetBlobClient(QuotePath(quoteId));
        for (var attempt = 0; ; attempt++)
        {
            var current = await GetAsync(QuotePath(quoteId), cancellationToken).ConfigureAwait(false);
            var node = current?.Node ?? [];
            change(node);
            var conditions = current is null ? new BlobRequestConditions { IfNoneMatch = ETag.All } : new BlobRequestConditions { IfMatch = current.Value.ETag };
            try
            {
                await blob.UploadAsync(BinaryData.FromString(node.ToJsonString()), new BlobUploadOptions { Conditions = conditions }, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (RequestFailedException e) when (e.Status is 409 or 412 && attempt < 30)
            {
                await Task.Delay(Random.Shared.Next(10, 80), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<IReadOnlyList<string>> QuoteIdsAsync(CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, "quotes/", cancellationToken).ConfigureAwait(false))
        {
            ids.Add(Uri.UnescapeDataString(item.Name["quotes/".Length..^".json".Length]));
        }

        return ids;
    }

    public async Task<JsonObject?> GetReplayAsync(string key, CancellationToken cancellationToken = default) =>
        (await GetAsync(ReplayPath(key), cancellationToken).ConfigureAwait(false))?.Node;

    public async Task<bool> TrySaveReplayAsync(string key, JsonObject response, CancellationToken cancellationToken = default)
    {
        try
        {
            await container.GetBlobClient(ReplayPath(key)).UploadAsync(BinaryData.FromString(response.ToJsonString()),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412)
        {
            return false;
        }
    }

    private async Task<(JsonObject Node, ETag ETag)?> GetAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var download = await container.GetBlobClient(path).DownloadContentAsync(cancellationToken).ConfigureAwait(false);
            return (JsonNode.Parse(download.Value.Content.ToString())!.AsObject(), download.Value.Details.ETag);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }
}

