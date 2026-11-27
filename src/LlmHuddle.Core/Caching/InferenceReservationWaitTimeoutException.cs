namespace LlmHuddle.Core.Caching;

/// <summary>A matching read-only inference is still owned elsewhere; retry without changing the review.</summary>
public sealed class InferenceReservationWaitTimeoutException(string message) : TimeoutException(message);
