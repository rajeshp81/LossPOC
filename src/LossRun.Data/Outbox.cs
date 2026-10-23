using System.Text.Json;
using LossRun.Api.Contracts;
using LossRun.Contracts;

namespace LossRun.Data;

/// <summary>Outbox channels: commands go to the quote system through Service Bus; events go to subscribers through Event Grid.</summary>
public static class OutboxChannels
{
    public const string Command = "command";
    public const string Event = "event";
}

/// <summary>What the outbox carries (brief 12b). Command kinds map to quote-system endpoints; event kinds become CloudEvent types <c>lossrun.{kind}</c>.</summary>
public static class OutboxKinds
{
    public const string Flags = "quote.flags";
    public const string Annotation = "quote.annotation";
    public const string FollowUp = "quote.followup";
    public const string MemoLink = "quote.memo-link";
    public const string QuotePayload = "quote.payload";

    public const string UploadCompleted = "upload.completed";
    public const string ReviewDecided = "review.decided";
    public const string FormatLearned = "format.learned";
}

/// <summary>
/// One outbox row. <see cref="Id"/> is the Service Bus MessageId, the CloudEvent id and the Idempotency-Key the quote
/// system sees, so a re-publish after a crash is dropped twice over (duplicate detection, then the receiver).
/// </summary>
public sealed record OutboxMessage(string Id, string Channel, string Kind, string? QuoteId, string? Subject, string PayloadJson, DateTimeOffset CreatedAt,
    string CreatedBy)
{
    public DateTimeOffset? PublishedAt { get; init; }
    public int PublishAttempts { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
    public string? DeliveryStatus { get; init; }
    public string? DeliveryJson { get; init; }

    public static OutboxMessage Command(string kind, string quoteId, object payload, string createdBy, DateTimeOffset at, string? subject = null) =>
        new(NewId(), OutboxChannels.Command, kind, quoteId, subject, JsonSerializer.Serialize(payload, CanonicalJson.Options), at, createdBy);

    public static OutboxMessage Event(string kind, string? quoteId, string subject, object payload, string createdBy, DateTimeOffset at) =>
        new(NewId(), OutboxChannels.Event, kind, quoteId, subject, JsonSerializer.Serialize(payload, CanonicalJson.Options), at, createdBy);

    public static string NewId() => $"ob-{Guid.NewGuid():N}";

    public OutboxEntry ToEntry() => new(Id, Channel, Kind, QuoteId, Subject, JsonDocument.Parse(PayloadJson).RootElement.Clone(), CreatedAt, CreatedBy, PublishedAt,
        PublishAttempts, LastError, DeliveredAt, DeliveryStatus, DeliveryJson is null ? null : JsonDocument.Parse(DeliveryJson).RootElement.Clone());
}

/// <summary>Publishes outbox rows right after the command commits (fast path) and on a timer (the sweep that makes it at-least-once).</summary>
public interface IOutboxRelay
{
    /// <summary>Publishes the given rows if still unpublished. Never throws: a failure stays pending for the sweep.</summary>
    Task RelayAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default);

    /// <summary>Publishes every row still pending after <paramref name="minAge"/>; returns how many were published.</summary>
    Task<int> SweepAsync(TimeSpan minAge, CancellationToken cancellationToken = default);
}
