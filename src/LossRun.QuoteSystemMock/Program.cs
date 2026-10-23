using System.Text.Json.Nodes;
using Azure.Identity;
using Azure.Storage.Blobs;
using LossRun.Integration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Mock quote management system (brief 12b): Guidewire-Cloud-API-shaped REST over a Blob-backed record (the deployed app
// scales out, so state cannot live in memory). Function-key auth; identity-only storage.
var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();
builder.Services.AddApplicationInsightsTelemetryWorkerService().ConfigureFunctionsApplicationInsights();
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var blobs = new BlobServiceClient(new Uri(config["Storage:BlobEndpoint"]!), new DefaultAzureCredential());
    return new QuoteSystemService(new BlobQuoteSystemStorage(blobs.GetBlobContainerClient(config["QuoteSystem:Container"] ?? "quote-system-mock")), TimeProvider.System);
});
builder.Build().Run();

namespace LossRun.QuoteSystemMock
{
    public sealed class QuoteSystemFunctions(QuoteSystemService service)
    {
        [Function("ListQuotes")]
        public async Task<IActionResult> ListQuotes([HttpTrigger(AuthorizationLevel.Function, "get", Route = "quotes")] HttpRequest req) =>
            new JsonResult(new JsonObject { ["data"] = new JsonArray([.. (await service.QuoteIdsAsync(req.HttpContext.RequestAborted)).Select(id => (JsonNode)new JsonObject { ["id"] = id })]) });

        [Function("Quote")]
        public async Task<IActionResult> Quote([HttpTrigger(AuthorizationLevel.Function, "get", "put", Route = "quotes/{quoteId}")] HttpRequest req, string quoteId)
        {
            if (HttpMethods.IsGet(req.Method))
            {
                return await service.GetQuoteAsync(quoteId, req.HttpContext.RequestAborted) is { } q ? new JsonResult(q) : new NotFoundResult();
            }

            return await WriteAsync(req, quoteId, "payload");
        }

        [Function("QuoteCollection")]
        public Task<IActionResult> QuoteCollection([HttpTrigger(AuthorizationLevel.Function, "post", Route = "quotes/{quoteId}/{collection:regex(^(annotations|flags|followups)$)}")] HttpRequest req,
            string quoteId, string collection) => WriteAsync(req, quoteId, collection);

        /// <summary>Event Grid CloudEvents 1.0 webhook: the OPTIONS validation handshake, then one event per POST (or a batch).</summary>
        [Function("Events")]
        public async Task<IActionResult> Events([HttpTrigger(AuthorizationLevel.Function, "options", "post", Route = "events")] HttpRequest req)
        {
            if (HttpMethods.IsOptions(req.Method))
            {
                req.HttpContext.Response.Headers["WebHook-Allowed-Origin"] = req.Headers["WebHook-Request-Origin"].FirstOrDefault() ?? "*";
                req.HttpContext.Response.Headers["WebHook-Allowed-Rate"] = "120";
                return new OkResult();
            }

            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted);
            var events = body is JsonArray batch ? batch.OfType<JsonObject>().ToList() : body is JsonObject one ? [one] : [];
            foreach (var e in events)
            {
                await service.ReceiveEventAsync(e, req.HttpContext.RequestAborted);
            }

            return new OkResult();
        }

        private async Task<IActionResult> WriteAsync(HttpRequest req, string quoteId, string collection)
        {
            JsonNode? body;
            try
            {
                body = await JsonNode.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted);
            }
            catch (System.Text.Json.JsonException)
            {
                body = null;
            }

            var result = await service.WriteAsync(quoteId, collection, req.Headers["Idempotency-Key"].FirstOrDefault(), req.Headers["X-LossRun-Outbox-Id"].FirstOrDefault(), body,
                req.HttpContext.RequestAborted);
            if (result.Replayed)
            {
                req.HttpContext.Response.Headers["Idempotent-Replayed"] = "true";
            }

            return new JsonResult(result.Body) { StatusCode = result.Status };
        }
    }
}
