namespace OfflineAnswer.Contracts;

internal enum SupportState { Unknown, Unsupported, Supported }
internal enum CountSource { EngineTemplate, Conservative }
internal enum StopReason { Complete, Length, InvalidStream, Deadline, Cancelled, Context, Incompatible, Repetition, Stalled, Failed }
internal enum Check { Unknown, Passed, Failed, NotApplicable }
internal sealed record VerificationReport(Check Completeness, Check ComputationOrLogic, Check SourceAuthorization,
    Check VerbatimFidelity, Check ParameterExtraction, Check ConflictStatus, bool EligibleForAutoDelivery);
internal sealed record Fingerprints(string Asset, string Launch, string? EffectiveExecution, string Policy);
internal sealed record Prompt(string Content, bool? Thinking);
internal sealed record TokenCount(int Tokens, CountSource Source);
internal sealed record Frame(string Text, int ReasoningChars, StopReason? End = null, int? PromptTokens = null);
internal sealed record TextResult(StopReason Reason, string? Delivered, VerificationReport Verification,
    TokenCount? Input, int ReasoningChars, Fingerprints? Identity, int? ActualPromptTokens);

internal interface IModelDialectAdapter
{
    Prompt Prepare(string text, SupportState thinking);
    bool AcceptBody(string question, string body) => true;
}

internal interface ITokenCounter
{
    Task<TokenCount> CountAsync(Prompt prompt, CancellationToken token);
}

internal interface IInferenceBackend
{
    IAsyncEnumerable<Frame> GenerateAsync(Prompt prompt, int limit, CancellationToken token);
}

internal sealed record TextFoundation(IModelDialectAdapter Dialect, ITokenCounter Counter,
    IInferenceBackend Backend, SupportState Thinking, int Context, Fingerprints Identity);

