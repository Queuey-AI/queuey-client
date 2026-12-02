using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Queuey.Edge;

/// <summary>
/// The durable event spool — Edge's custody store. The delivery engine
/// never knows the backing store; the SQLite implementation is the boring
/// default, and "boring" is a feature.
///
/// Event lifecycle (no <c>Delivered</c> state exists here, ever — delivery
/// to the destination is Cloud's lifecycle, and Edge's terminates at
/// Transferred):
/// <code>
///  Accepted → Claimed → (send) → Transferred (row leaves the spool; a
///                                 payload-free correlation stays, swept after SettledRetention)
///     ▲          │               RetryScheduled → Claimed
///     └── lease expiry           Quarantined → explicit retry | discard
/// </code>
/// </summary>
internal interface IEventSpool
{
    /// <summary>
    /// Null while storage is healthy; the fault description once the spool
    /// has faulted (corruption detected, file preserved, operator recovery
    /// required). Part of the health contract — the snapshot derives
    /// <see cref="EdgeState.StorageFaulted"/> from it.
    /// </summary>
    string? FaultReason { get; }

    /// <summary>
    /// Small, durable key/value metadata living beside the spool rows
    /// (<c>edge_meta</c>): the node identity, source watermarks — facts
    /// that must survive exactly as long as the spool file does and no
    /// longer. Null when the key is absent.
    /// </summary>
    Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken);

    /// <summary>Upserts one metadata value under the same durability level as events.</summary>
    Task SetMetaAsync(string key, string value, CancellationToken cancellationToken);

    /// <summary>
    /// Durably persists one envelope at the configured
    /// <see cref="SpoolDurability"/> level. Returns only after the commit —
    /// this call IS the <c>PublishAsync</c> success boundary. Throws
    /// <see cref="QueueySpoolFullException"/> /
    /// <see cref="QueueyStorageFaultedException"/> per their contracts.
    /// </summary>
    Task<SpoolAccept> EnqueueAsync(EventEnvelope envelope, CancellationToken cancellationToken);

    /// <summary>
    /// Claims the ready HEAD of up to <paramref name="maxLanes"/> lanes,
    /// each under a lease. Lane discipline is the ordering contract:
    /// oldest-first within a lane, at most one claim per lane at a time
    /// (parallel sends within a lane could reorder arrival at Cloud, which
    /// orders by receive time). Quarantined rows are never ready and never
    /// block the rows behind them (step-aside). A crashed holder's claims
    /// return on lease expiry — that is the whole of restart recovery.
    /// </summary>
    Task<IReadOnlyList<ClaimedEvent>> ClaimReadyAsync(int maxLanes, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>
    /// Records Cloud custody (fresh or replayed — both are success) and
    /// releases Edge's ownership. The event leaves the spool at once, payload
    /// and all (Cloud holds it now; the freed space is what lets a full spool
    /// accept again, whatever the payload's size). Only its correlation —
    /// queue, transfer id, the ack's cloud event id, accept and transfer
    /// times — stays until <c>SettledRetention</c>, so a repeat accept is
    /// still recognised and support can still correlate.
    /// </summary>
    Task SettleAsync(long spoolId, CloudAck ack, CancellationToken cancellationToken);

    /// <summary>
    /// Returns a claimed row to the retry schedule after a non-permanent
    /// outcome. The outcome (class + reason + evidence) is persisted on the
    /// row; <paramref name="nextAttemptUtc"/>/<paramref name="attemptDelay"/>
    /// come from the loop's single backoff policy — the spool stores
    /// schedule, it never invents one.
    /// </summary>
    Task RescheduleAsync(long spoolId, TransferOutcome outcome, DateTimeOffset nextAttemptUtc, TimeSpan attemptDelay, CancellationToken cancellationToken);

    /// <summary>
    /// Parks a claimed row outside the automatic retry path
    /// (<see cref="TransferClass.EventRejected"/>: retrying the same
    /// unchanged bytes cannot succeed). Quarantined rows are durable, never
    /// expire, never auto-transfer, and exit only via explicit operator
    /// action (retry/discard).
    /// </summary>
    Task QuarantineAsync(long spoolId, TransferOutcome outcome, CancellationToken cancellationToken);

    /// <summary>Point-in-time counters for health derivation. Cheap; called often.</summary>
    Task<SpoolStats> GetStatsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Housekeeping: expire stale leases back to ready, delete settled
    /// correlations past <c>SettledRetention</c>, hand freed pages back to the OS.
    /// Returns rows touched. The ONLY deletion here is settled cleanup —
    /// accepted-but-untransferred events are never deleted by any sweep
    /// (rev 4 F4).
    /// </summary>
    Task<int> SweepAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The operator's "I fixed the cause — try NOW": makes every pending
    /// (Accepted) row due immediately and resets its backoff ladder.
    /// Ordering is untouched (rows keep their ids, lanes keep FIFO) — this
    /// only collapses WAITING, so it can never cause a duplicate or an
    /// overtake. Returns rows kicked. Quarantined rows are deliberately NOT
    /// included — they exit only via explicit retry/discard.
    /// </summary>
    Task<int> KickAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The transfer loop's "the uplink is back": makes every pending (Accepted) row whose last attempt failed
    /// <see cref="TransferClass.Transient"/> or <see cref="TransferClass.Unknown"/> due immediately, and keeps its
    /// backoff ladder, so a link that drops again continues from the wait the row had earned. Rows Cloud asked to
    /// wait (<see cref="TransferClass.Throttled"/>), rows that need an operator
    /// (<see cref="TransferClass.RequiresAction"/>), and claimed and quarantined rows keep their schedule. Like
    /// <see cref="KickAsync"/>, this only collapses waiting, so order and dedup hold. Returns rows resumed.
    /// </summary>
    Task<int> ResumeTransientAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns a quarantined row to the retry schedule (operator action),
    /// or removes it (explicit discard — logged and counted by the caller).
    /// </summary>
    Task<bool> RetryQuarantinedAsync(long spoolId, CancellationToken cancellationToken);

    /// <inheritdoc cref="RetryQuarantinedAsync"/>
    Task<bool> DiscardQuarantinedAsync(long spoolId, CancellationToken cancellationToken);
}

/// <summary>The durable-accept receipt the publisher builds its <see cref="PublishReceipt"/> from.</summary>
/// <param name="SpoolId">The spool row that holds the event.</param>
/// <param name="TransferId">The event's transfer identity.</param>
/// <param name="AcceptedAtUtc">When the spool first accepted the event.</param>
/// <param name="AlreadyAccepted">
/// The spool already held an event under this queue and transfer identity, so nothing new was written; the other fields
/// describe that original accept.
/// </param>
internal sealed record SpoolAccept(long SpoolId, string TransferId, DateTimeOffset AcceptedAtUtc, bool AlreadyAccepted = false);

/// <summary>A leased row handed to the transfer loop.</summary>
internal sealed record ClaimedEvent(long SpoolId, EventEnvelope Envelope, int Attempts, TimeSpan LastDelay);

/// <summary>
/// Counters the health surface derives state from. NextAttemptUtc is the
/// earliest scheduled attempt among LANE HEADS — a row queued behind a
/// backing-off head does not count, so "due now" never lies about a lane
/// that is in fact waiting. Null when nothing is waiting (empty, or every
/// eligible head is in flight right now).
/// </summary>
internal sealed record SpoolStats(
    long PendingCount,
    long QuarantinedCount,
    TimeSpan? OldestPendingAge,
    long StorageUsageBytes,
    DateTimeOffset? LastSettledAtUtc,
    DateTimeOffset? NextAttemptUtc = null);
