using LlmHuddle.Core.Protocol;

namespace LlmHuddle.Core.Interfaces;

/// <summary>Optional store capability for rejecting duplicate or stale review transitions atomically.</summary>
public interface IReviewSessionCompareExchange
{
    Task<bool> TrySaveReviewSessionAsync(ReviewSession expected, ReviewSession updated, CancellationToken ct = default);
}

public sealed record ReviewSessionCompareExchangeRequest(ReviewSession Expected, ReviewSession Updated);
