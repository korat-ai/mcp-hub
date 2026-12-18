using Korat.GrainInterfaces;
using Orleans.Runtime;

namespace Korat.Grains;

public sealed class WorkAppReturnGrain(TimeProvider time) : Grain, IWorkAppReturnGrain
{
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(10);

    private string? _protectedDestination;
    private DateTimeOffset _expiresAt;
    private bool _used;
    private IGrainTimer? _expiryTimer;

    public Task<bool> RememberAsync(string protectedDestination, DateTimeOffset expiresAt)
    {
        var now = time.GetUtcNow();
        var lifetime = expiresAt - now;
        if (_used || string.IsNullOrWhiteSpace(protectedDestination)
            || lifetime <= TimeSpan.Zero)
            return Task.FromResult(false);

        // A slightly slower silo clock must not discard a fresh web request.
        // Never extend the original deadline or keep data longer than ten minutes.
        if (lifetime > MaxLifetime) lifetime = MaxLifetime;
        DelayDeactivation(lifetime);
        _expiryTimer = this.RegisterGrainTimer(
            static (grain, _) => grain.ExpireAsync(), this,
            new GrainTimerCreationOptions
            {
                DueTime = lifetime,
                Period = Timeout.InfiniteTimeSpan
            });

        _used = true;
        _expiresAt = now + lifetime;
        _protectedDestination = protectedDestination;
        return Task.FromResult(true);
    }

    public Task<string?> TakeAsync()
    {
        if (_protectedDestination is null)
            return Task.FromResult<string?>(null);

        if (time.GetUtcNow() >= _expiresAt)
        {
            _protectedDestination = null;
            return Task.FromResult<string?>(null);
        }

        var destination = _protectedDestination;
        _protectedDestination = null;
        return Task.FromResult<string?>(destination);
    }

    public Task ForgetAsync()
    {
        // Keep the empty slot until expiry so a delayed Remember cannot resurrect it.
        _used = true;
        _protectedDestination = null;
        return Task.CompletedTask;
    }

    private Task ExpireAsync()
    {
        _protectedDestination = null;
        _expiryTimer?.Dispose();
        _expiryTimer = null;
        DeactivateOnIdle();
        return Task.CompletedTask;
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        _protectedDestination = null;
        _expiryTimer?.Dispose();
        _expiryTimer = null;
        return base.OnDeactivateAsync(reason, cancellationToken);
    }
}
