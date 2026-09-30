using Microsoft.Extensions.Hosting;

namespace ForgeMission.ConversationHost.Api;

/// <summary>
/// Renews this Host's grain observers every 30 s (Phase 54 F2), well inside the grain's 2-minute
/// lease, and after each renewal tells the local readers to catch up from the Table. This restores
/// an observer list lost to a reactivation elsewhere and closes any window it left.
/// </summary>
public sealed class ConversationObserverRenewal(ConversationEventHub hub) : BackgroundService
{
    internal static readonly TimeSpan RenewalPeriod = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RenewalPeriod);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await hub.RenewAllAsync(stoppingToken);
    }
}
