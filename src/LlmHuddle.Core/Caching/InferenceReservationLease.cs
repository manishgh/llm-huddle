using LlmHuddle.Core.Interfaces;

namespace LlmHuddle.Core.Caching;

/// <summary>Renews a fenced reservation while a backend is running; loss cancels cooperative backends.</summary>
public sealed class InferenceReservationLease : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _execution;
    private readonly Task _renewal;
    private Exception? _failure;
    public CancellationToken Token => _execution.Token;

    public InferenceReservationLease(IInferenceCacheCoordinator coordinator, string key, string owner,
        TimeSpan ttl, CancellationToken ct)
    {
        _execution = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _renewal = RenewAsync();
        async Task RenewAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromTicks(ttl.Ticks / 3), _stop.Token);
                    if (!await coordinator.RenewInferenceAsync(key, owner, ttl, _stop.Token))
                        throw new InvalidOperationException("Inference reservation expired or was replaced.");
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _failure = ex;
                _execution.Cancel();
            }
        }
    }

    public void ThrowIfLost()
    {
        if (_failure is { } failure) throw new InvalidOperationException("Inference reservation could not be maintained.", failure);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _renewal;
        _stop.Dispose();
        _execution.Dispose();
    }
}
