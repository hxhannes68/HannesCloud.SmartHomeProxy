using HannesCloud.SmartHomeProxy.Cloud;
using Microsoft.Extensions.Options;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Listens to the camera's ONVIF detections and forwards each new one to the cloud with a
/// snapshot. A lost subscription (camera reboot, network gap) is set up again after a pause.
/// </summary>
public class CameraEventWorker(
    OnvifEventClient onvif,
    CameraSnapshotClient snapshots,
    SmartHomeCloudClient cloud,
    IOptions<CameraOptions> options,
    TimeProvider time,
    ILogger<CameraEventWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(60);

    private readonly CameraDetectionFilter filter = new(
        options.Value.Topics, TimeSpan.FromSeconds(options.Value.CooldownSeconds));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Camera {Name}: listening for {Topics}", options.Value.Name,
            string.Join(", ", options.Value.Topics));

        while (!stoppingToken.IsCancellationRequested)
        {
            await this.RunSubscriptionAsync(stoppingToken);
            await Task.Delay(RetryDelay, time, stoppingToken);
        }
    }

    private async Task RunSubscriptionAsync(CancellationToken ct)
    {
        string? subscription = null;
        try
        {
            subscription = await onvif.SubscribeAsync(ct);
            logger.LogInformation("Camera {Name}: ONVIF subscription active", options.Value.Name);
            await this.PullLoopAsync(subscription, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Camera {Name}: {Message} — retrying in {Delay}s", options.Value.Name, ex.Message,
                RetryDelay.TotalSeconds);
        }
        finally
        {
            await this.UnsubscribeQuietlyAsync(subscription);
        }
    }

    private async Task PullLoopAsync(string subscription, CancellationToken ct)
    {
        // The first pull answers with the state of every rule; a person already standing
        // there is not news.
        this.filter.ResetStates(await onvif.PullAsync(subscription, ct));
        var renewedAt = time.GetUtcNow();

        while (!ct.IsCancellationRequested)
        {
            renewedAt = await this.RenewIfDueAsync(subscription, renewedAt, ct);
            var detections = await onvif.PullAsync(subscription, ct);
            await this.HandleAsync(detections, ct);
        }
    }

    private async Task<DateTimeOffset> RenewIfDueAsync(string subscription, DateTimeOffset renewedAt, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (now - renewedAt < RenewEvery)
        {
            return renewedAt;
        }

        await onvif.RenewAsync(subscription, ct);
        return now;
    }

    private async Task HandleAsync(IReadOnlyList<OnvifDetection> detections, CancellationToken ct)
    {
        foreach (var detection in detections)
        {
            await this.HandleAsync(detection, ct);
        }
    }

    private async Task HandleAsync(OnvifDetection detection, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var type = this.filter.Accept(detection, now);
        if (type is null)
        {
            return;
        }

        logger.LogInformation("Camera {Name}: {Type} detected", options.Value.Name, type);
        var snapshot = await snapshots.TakeAsync(ct);
        var camera = options.Value;
        await cloud.SendCameraEventAsync(new CameraEvent(camera.CameraId, camera.Name, type, now, snapshot), ct);
    }

    private async Task UnsubscribeQuietlyAsync(string? subscription)
    {
        if (subscription is null)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await onvif.UnsubscribeAsync(subscription, timeout.Token);
        }
        catch (Exception ex)
        {
            // The pull point expires on its own after two minutes.
            logger.LogDebug("Camera unsubscribe failed: {Message}", ex.Message);
        }
    }
}
