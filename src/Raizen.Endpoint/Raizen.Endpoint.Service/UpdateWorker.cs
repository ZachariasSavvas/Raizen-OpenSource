using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Raizen.Endpoint.Service;

/// <summary>
/// Periodically checks the server for a newer agent version and self-updates
/// by downloading the MSI and running msiexec silently.
///
/// The MSI handles stopping the service, replacing the binaries, and restarting —
/// so this worker does not need to coordinate shutdown.
///
/// The actual update logic lives in <see cref="AgentUpdateService"/> so that
/// <see cref="ElevationWorker"/> can also trigger an immediate update when
/// the server signals one via <c>SignedPollResponseDto.UpdateNow</c>.
/// </summary>
public sealed class UpdateWorker(
    AgentUpdateService updateService,
    AgentHealthState health,
    ILogger<UpdateWorker> log) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(30);
    private const int MaxConsecutiveFailures = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("UpdateWorker started.");

        CheckForStuckUpdate();
        AgentUpdateService.CleanupStaleTempMsis(log);

        await Task.Delay(StartupDelay, stoppingToken);

        int consecutiveFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await updateService.CheckAndUpdateAsync(stoppingToken);
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                log.LogWarning(ex, "Update check failed (attempt {Attempt}/{Max}).",
                    consecutiveFailures, MaxConsecutiveFailures);
            }

            var delay = consecutiveFailures > 0 && consecutiveFailures <= MaxConsecutiveFailures
                ? GetRetryDelay(consecutiveFailures)
                : CheckInterval;

            await Task.Delay(AddJitter(delay), stoppingToken);
        }
    }

    private static TimeSpan GetRetryDelay(int failures)
    {
        var delay = TimeSpan.FromSeconds(30 * Math.Pow(2, failures - 1));
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }

    private static TimeSpan AddJitter(TimeSpan delay)
    {
        var jitterFraction = (Random.Shared.NextDouble() - 0.5) * 0.3;
        return delay + TimeSpan.FromMilliseconds(delay.TotalMilliseconds * jitterFraction);
    }

    private void CheckForStuckUpdate()
    {
        var marker = UpdateMarker.Load();
        if (marker is null) return;

        var current = AgentUpdateService.LocalVersionString;

        if (marker.TargetVersion == current)
        {
            log.LogInformation("Update to {Version} completed successfully.", marker.TargetVersion);
            health.MarkCurrentVersionHealthy();
            UpdateMarker.Delete();
        }
        else
        {
            log.LogWarning(
                "Previous update to {Target} did not complete — still running {Current}. " +
                "Started at {StartedAt} (attempt {Attempt}).",
                marker.TargetVersion, current, marker.StartedAt, marker.AttemptCount);
            health.UpdateChecked("update-incomplete",
                $"Update to {marker.TargetVersion} did not complete (attempt {marker.AttemptCount}).");
        }
    }
}
