using System.Collections.Immutable;
using OfflineAnswer.Contracts;

namespace OfflineAnswer.Core;

// A session retains only the current projection and the last published immutable index.
// Building an index never runs under this lock. Historical results retain version IDs only.
internal sealed class RequestSession
{
    internal sealed class Run(RequestKey key, CancellationToken cancellation) : IDisposable
    {
        internal readonly RequestKey Key = key;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        internal EndReason? Interrupted;
        internal RequestResult? Terminal;
        public void Dispose() => Stop.Dispose();
    }

    private readonly object gate = new();
    private PublishedSnapshot published = new(new("default", "empty", "text"), ImmutableDictionary<AnswerScope,string>.Empty);
    private Run? active;
    private Projection? projection;
    private long generation;
    internal Projection? Latest { get { lock (gate) return projection; } }

    internal void Publish(PublishedSnapshot snapshot)
    {
        lock (gate) published = snapshot;
    }

    internal void Revoke(PublishedSnapshot replacement)
    {
        lock (gate)
        {
            published = replacement;
            Interrupt(EndReason.Revoked);
            projection = null;
        }
    }

    internal (Run, PublishedSnapshot) Begin(CancellationToken cancellation)
    {
        lock (gate)
        {
            Interrupt(EndReason.Superseded);
            active = new(new(Guid.NewGuid(), ++generation), cancellation);
            projection = new(active.Key, 0, ImmutableDictionary<string,ItemResult>.Empty, null);
            return (active, published);
        }
    }

    internal void Cancel(RequestKey key)
    {
        lock (gate)
            if (active?.Key == key) Interrupt(EndReason.Cancelled);
    }

    private void Interrupt(EndReason reason)
    {
        if (active is not { Terminal: null, Interrupted: null } run) return;
        run.Interrupted = reason;
        _ = run.Stop.CancelAsync();
    }

    internal EndReason? Status(Run run)
    {
        lock (gate) return run.Interrupted ?? (run.Stop.IsCancellationRequested ? EndReason.Cancelled : null);
    }

    internal void Project(Run run, ItemResult item)
    {
        lock (gate)
            if (run == active && run.Terminal == null && Status(run) == null && projection is { } p)
                projection = p with { Revision = p.Revision + 1, Items = p.Items.SetItem(item.Id, item) };
    }

    internal RequestResult Commit(Run run, RequestResult result)
    {
        lock (gate)
        {
            if (run.Terminal != null) return run.Terminal;
            if (Status(run) is { } stop)
                result = result with { Reason = stop, Completion = Completion.None,
                    Items = result.Items.Select(i => new ItemResult(i.Id, stop)).ToImmutableArray() };
            run.Terminal = result;
            if (run == active && projection is { } p)
                projection = new(run.Key, p.Revision + 1, result.Items.ToImmutableDictionary(i => i.Id), result);
            return result;
        }
    }
}

// Single foreground execution slot. Reserved tickets expire lazily under the same lock as commit.
internal sealed class ExecutionSlot(TimeProvider clock, TimeSpan ttl)
{
    internal enum State { Pending, Reserved, Committed, Released, Expired }
    internal sealed class Ticket(ExecutionSlot owner, long start) : IDisposable
    {
        internal readonly long Start = start;
        internal readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal State Status { get; set; } = State.Reserved;
        internal bool Commit() => owner.Commit(this);
        public void Dispose() => owner.Release(this);
    }
    private readonly object gate = new();
    private Ticket? current;
    private void Expire()
    {
        if (current is { Status: State.Reserved } t && clock.GetElapsedTime(t.Start) >= ttl)
        {
            t.Status = State.Expired;
            t.Released.TrySetResult();
            current = null;
        }
    }
    internal Ticket? TryAcquire()
    {
        lock (gate)
        {
            Expire();
            return current == null ? current = new(this, clock.GetTimestamp()) : null;
        }
    }
    // A cancelled producer may be unwinding after its caller returned. Wait only
    // inside the new item's slice, without holding a ticket or a budget debit.
    internal async Task<Ticket?> AcquireAsync(TimeSpan remaining, CancellationToken token)
    {
        long start = clock.GetTimestamp();
        while (true)
        {
            Task release;
            TimeSpan wait;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                Expire();
                wait = remaining - clock.GetElapsedTime(start);
                if (wait <= TimeSpan.Zero) return null;
                if (current == null) return current = new(this, clock.GetTimestamp());
                if (current.Status == State.Reserved)
                {
                    var untilExpiry = ttl - clock.GetElapsedTime(current.Start);
                    if (untilExpiry <= TimeSpan.Zero) continue;
                    if (untilExpiry < wait) wait = untilExpiry;
                }
                release = current.Released.Task;
            }
            // A wake can mean release, expiry or conversion to a committed lease.
            // Always inspect the current owner again under the lock.
            try
            {
                var maxWait = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
                await release.WaitAsync(wait < maxWait ? wait : maxWait, clock, token).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
        }
    }

    private bool Commit(Ticket ticket)
    {
        lock (gate)
        {
            Expire();
            if (ticket != current || ticket.Status != State.Reserved) return false;
            ticket.Status = State.Committed;
            return true;
        }
    }
    private void Release(Ticket ticket)
    {
        lock (gate)
        {
            if (ticket != current) return;
            ticket.Status = State.Released;
            ticket.Released.TrySetResult();
            current = null;
        }
    }
}
