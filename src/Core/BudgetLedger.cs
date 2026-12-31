using OfflineAnswer.Contracts;

namespace OfflineAnswer.Core;

internal sealed class BudgetLedger
{
    private sealed class Account(WorkItem item)
    {
        internal Budget Remaining = item.Cap;
        internal Budget Protected = item.Minimum;
        internal bool Closed;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Account> accounts = [];
    private readonly record struct Reservation(Budget Held, Budget FromProtected);
    private readonly Dictionary<EffectId, Reservation?> entries = [];
    private readonly RequestKey key;
    private readonly Budget total;
    private Budget remaining, shared;
    internal Budget Charged { get { lock (gate) return total - remaining; } }

    internal BudgetLedger(RequestKey request, Budget limit, IEnumerable<WorkItem> items)
    {
        key = request;
        if (!limit.Covers(default)) throw new ArgumentException(nameof(limit));
        total = remaining = shared = limit with { Upgrades = Math.Min(1, limit.Upgrades) };
        foreach (var item in items)
        {
            if (!item.Minimum.Covers(default) || !item.Cap.Covers(item.Minimum))
                throw new ArgumentException(nameof(items));
            if (!shared.Covers(item.Minimum)) throw new InsufficientBudgetException();
            shared -= item.Minimum;
            accounts.Add(item.Id, new(item));
        }
    }

    internal bool Reserve(EffectId id, Budget amount, bool preview = false)
    {
        lock (gate)
        {
            if (id.Request != key || id.Attempt <= 0 || entries.ContainsKey(id) ||
                !accounts.TryGetValue(id.Item, out var a) || a.Closed || !amount.Covers(default) ||
                !a.Remaining.Covers(amount) || !remaining.Covers(amount)) return false;
            var own = a.Protected.Min(amount);
            if (!shared.Covers(amount - own)) return false;
            if (preview) return true;
            shared -= amount - own;
            a.Protected -= own;
            a.Remaining -= amount;
            remaining -= amount;
            entries.Add(id, new(amount, own));
            return true;
        }
    }

    internal bool Settle(EffectId id, EffectState state, long? input = null, long? output = null, decimal? cost = null)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry) || entry is not Reservation reservation) return false;
            var held = reservation.Held;
            entries[id] = null;
            Budget refund = state switch
            {
                EffectState.ConfirmedNotApplied => held,
                EffectState.Applied => new(Input: input >= 0 && input < held.Input ? held.Input - input.Value : 0,
                    Output: output >= 0 && output < held.Output ? held.Output - output.Value : 0,
                    Cost: cost >= 0 && cost < held.Cost ? held.Cost - cost.Value : 0),
                _ => default
            };
            var account = accounts[id.Item];
            // An unsent attempt never consumed the item's guaranteed opportunity.
            // Close has already returned a retired item's guarantees to the pool.
            var restore = state == EffectState.ConfirmedNotApplied && !account.Closed
                ? reservation.FromProtected : default;
            remaining = Add(remaining, refund);
            account.Protected = Add(account.Protected, restore);
            shared = Add(shared, refund - restore);
            account.Remaining = Add(account.Remaining, refund);
            return true;
        }
    }

    private static Budget Add(Budget a, Budget b) => new(a.Models+b.Models, a.Tools+b.Tools, a.Input+b.Input,
        a.Output+b.Output, a.Cost+b.Cost, a.Recoveries+b.Recoveries, a.Upgrades+b.Upgrades);

    internal void Close(string item)
    {
        lock (gate)
        {
            var a = accounts[item];
            shared = Add(shared, a.Protected);
            a.Protected = default;
            a.Closed = true;
        }
    }
}

internal sealed class InsufficientBudgetException : Exception;
