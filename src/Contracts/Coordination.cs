using System.Collections.Immutable;

namespace OfflineAnswer.Contracts;

internal readonly record struct RequestKey(Guid Id, long Generation);
internal readonly record struct EffectId(RequestKey Request, string Item, int Attempt);
internal enum EffectState { ConfirmedNotApplied, Applied, Unknown }
internal enum EndReason { Completed, Failed, Cancelled, Superseded, Revoked, Deadline, Budget, BlockedByUpstream, Busy, InvalidPlan, IncompleteInput, UnverifiedInput, MissingDependency, InputLimit }
internal enum Completion { None, Partial, Full }
internal enum DeliveryState { NotAttempted }
internal sealed record ExecutionVersion(string Configuration, string Knowledge, string Capabilities,
    Fingerprints? Foundation = null);
internal readonly record struct AnswerScope(string Source, string InputVersion, string Item);
internal sealed record PublishedSnapshot(ExecutionVersion Version, ImmutableDictionary<AnswerScope, string> AuthorizedAnswers);
internal sealed record RequestLimits(TimeSpan Interaction, TimeSpan Processing, TimeSpan Lifetime, Budget Total);
internal sealed record CapturedBatch(string InputVersion, ImmutableArray<WorkItem> Items);
internal abstract record Step;
internal enum DirectEligibility { Unverified, Incomplete, Eligible }
internal delegate DirectEligibility InputGate(InputEnvelope input, InputRequest request);
internal sealed record TrustedAnswer(string Source, InputGate? Gate = null) : Step;
internal sealed record Calculate(decimal Left, char Operator, decimal Right) : Step;
internal sealed record ModelStep(string Text, int OutputLimit, Func<CancellationToken, Task<TextFoundation>> Acquire) : Step;
internal sealed record WorkItem(string Id, Step Step, Budget Minimum, Budget Cap, TimeSpan MinimumTime,
    TimeSpan Slice, string? Requires = null, ModelStep? Upgrade = null, InputRequest? Input = null);
internal sealed record ItemResult(string Id, EndReason Reason, string? Body = null, TextResult? Model = null,
    VerificationReport? Verification = null);
internal sealed record RequestResult(RequestKey Key, ExecutionVersion Version, string? InputVersion,
    Completion Completion, EndReason Reason, ImmutableArray<ItemResult> Items, Budget Charged,
    TimeSpan Interaction, TimeSpan Processing, TimeSpan Lifetime, DeliveryState Delivery = DeliveryState.NotAttempted);
internal sealed record Projection(RequestKey Key, long Revision, ImmutableDictionary<string, ItemResult> Items,
    RequestResult? Terminal);

// Consumables are distinct from the monotonic clock and the execution lease.
internal readonly record struct Budget(int Models = 0, int Tools = 0, long Input = 0, long Output = 0,
    decimal Cost = 0, int Recoveries = 0, int Upgrades = 0)
{
    internal bool Covers(Budget b) => Models >= b.Models && Tools >= b.Tools && Input >= b.Input &&
        Output >= b.Output && Cost >= b.Cost && Recoveries >= b.Recoveries && Upgrades >= b.Upgrades;
    public static Budget operator -(Budget a, Budget b) => new(a.Models - b.Models, a.Tools - b.Tools,
        a.Input - b.Input, a.Output - b.Output, a.Cost - b.Cost, a.Recoveries - b.Recoveries, a.Upgrades - b.Upgrades);
    internal Budget Min(Budget b) => new(Math.Min(Models,b.Models), Math.Min(Tools,b.Tools),
        Math.Min(Input,b.Input), Math.Min(Output,b.Output), Math.Min(Cost,b.Cost),
        Math.Min(Recoveries,b.Recoveries), Math.Min(Upgrades,b.Upgrades));
}
