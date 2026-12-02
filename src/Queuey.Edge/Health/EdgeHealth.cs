using System;
using System.Collections.Generic;

namespace Queuey.Edge;

/// <summary>
/// Node state, DERIVED from spool contents plus the last transfer outcome —
/// never stored, so it cannot drift from reality across a restart. Only the
/// two storage states change what <c>PublishAsync</c> does; everything else
/// is invisible to the application.
/// </summary>
public enum EdgeState
{
    /// <summary>Last transfer succeeded; backlog under threshold.</summary>
    Healthy = 0,

    /// <summary>Pending work / transient failures / a drain in progress. Accepts; drains FIFO.</summary>
    Backlogged = 1,

    /// <summary>Non-transient rejection (auth/route/billing/paused/TLS). Accepts; slow-probes; never discards.</summary>
    RequiresAction = 2,

    /// <summary>Storage limit or disk full. PublishAsync THROWS; draining continues.</summary>
    StorageFull = 3,

    /// <summary>Spool corrupt/unreadable. Halted; PublishAsync throws until explicit operator recovery.</summary>
    StorageFaulted = 4
}

/// <summary>
/// The health snapshot — everything a customer's existing monitoring needs.
/// Queuey EXPOSES health; the customer operates monitoring (the boundary
/// from plan rev 4 D6). The one signal worth alerting on, if only one is
/// wired: <see cref="OldestPendingAge"/>.
/// <para><see cref="StorageLimitBytes"/> is the live bytes new events may
/// fill (<c>MaxSpoolBytes</c> minus the bookkeeping headroom), which
/// <see cref="StorageUsageBytes"/> is measured against. <see cref="Intakes"/>
/// are the sources feeding the spool from outside the application (an MQTT
/// broker, for one), each with its own side of the story.</para>
/// </summary>
public sealed record EdgeHealth(
    EdgeState State,
    long PendingCount,
    TimeSpan? OldestPendingAge,
    long StorageUsageBytes,
    DateTimeOffset? LastSuccessfulCloudContact,
    TransferFailure? LastTransferFailure,
    long QuarantinedCount,
    bool StorageDurabilityWarning,
    DateTimeOffset? NextTransferAttemptUtc = null,
    HealthReportRejection? HealthReportRejection = null,
    AcceptedTransfer? LastAcceptedTransfer = null,
    long? StorageLimitBytes = null,
    IReadOnlyList<EdgeIntakeHealth>? Intakes = null)
{
    /// <summary>
    /// Whether the spool would accept a payload of this size right now, by the
    /// same rule the spool applies when it accepts. An intake that had to
    /// refuse a message asks this before it takes messages again. A snapshot
    /// without a known limit answers by state alone.
    /// </summary>
    public bool HasRoomFor(long payloadBytes)
        => State != EdgeState.StorageFaulted
           && (StorageLimitBytes is not { } limit || StorageUsageBytes + payloadBytes <= limit);
}

/// <summary>
/// The last transfer Queuey Cloud accepted: the event id it gave the event, which <c>queuey events get &lt;id&gt; --queue
/// &lt;queue&gt;</c> looks up, and the transfer id the event was sent under as its <c>Idempotency-Key</c> (the caller's
/// <c>PublishOptions.IdempotencyKey</c> when it set one). <see cref="EventId"/> is null for a queue that answers 204.
/// </summary>
public sealed record AcceptedTransfer(string Queue, string TransferId, string? EventId, bool Replayed, DateTimeOffset AtUtc);

/// <summary>
/// Cloud refused the node's health report. <see cref="Advice"/> says what to
/// do about the status it answered with.
/// </summary>
public sealed record HealthReportRejection(int StatusCode, DateTimeOffset AtUtc)
{
    public string Advice => StatusCode switch
    {
        401 => "Cloud does not accept the key: check ApiKey.",
        403 => "The key cannot check in: Edge needs a workspace-scoped publish key, not a queue-scoped one.",
        404 => "Cloud does not know this workspace: check TenantPublicId and the ingress address.",
        429 => "Cloud is rate-limiting reports; the next one waits as told.",
        _ => $"Cloud answered {StatusCode} to the health report.",
    };
}

/// <summary>The most recent transfer failure, kept for diagnosis (what happened, not just what Edge did).</summary>
public sealed record TransferFailure(
    TransferClass Class,
    TransferReason Reason,
    int? StatusCode,
    DateTimeOffset AtUtc,
    string? Message);

/// <summary>In-process health access. Also exposed via the OpenTelemetry meter <c>Queuey.Edge</c>.</summary>
/// <remarks>Queuey implements this interface, and it is for calling, not for implementing: a minor version may add members to it.</remarks>
public interface IQueueyEdgeHealth
{
    /// <summary>The node's health now, derived from the spool's contents and the last transfer outcome.</summary>
    EdgeHealth Snapshot();
}
