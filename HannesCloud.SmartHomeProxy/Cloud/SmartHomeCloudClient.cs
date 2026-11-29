using System.Net.Http.Headers;
using System.Net.Http.Json;
using HannesCloud.SmartHomeProxy.HomeAssistant.Models;
using Microsoft.Extensions.Options;

namespace HannesCloud.SmartHomeProxy.Cloud;

public class SmartHomeCloudClient(HttpClient httpClient, Auth0TokenProvider tokenProvider, IOptions<CloudOptions> options, ILogger<SmartHomeCloudClient> logger)
{
    /// <summary>Sends the states; false when the cloud turned them down.</summary>
    public async Task<bool> SendStatesAsync(IReadOnlyList<EntityState> states, CancellationToken ct = default)
    {
        var token = await tokenProvider.GetTokenAsync(ct);
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            UserId = options.Value.OwnerUserId,
            States = states.Select(s => new
            {
                s.EntityId,
                s.Domain,
                s.FriendlyName,
                s.State,
                AttributesJson = System.Text.Json.JsonSerializer.Serialize(s.Attributes),
                s.LastChanged,
                s.LastUpdated
            }).ToList()
        };

        var response = await httpClient.PostAsJsonAsync("smarthome/ingest", payload, ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            logger.LogWarning("Cloud ingest returned {StatusCode}: {Body}", (int)response.StatusCode, body);
            return false;
        }

        logger.LogDebug("Sent {Count} states to cloud", states.Count);
        return true;
    }

    /// <summary>Reports one camera detection; the cloud stores it and sends the push. Returns the event's id, null on failure.</summary>
    public async Task<Guid?> SendCameraEventAsync(CameraEvent cameraEvent, CancellationToken ct = default)
    {
        var token = await tokenProvider.GetTokenAsync(ct);
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new
        {
            UserId = options.Value.OwnerUserId,
            cameraEvent.CameraId,
            cameraEvent.CameraName,
            cameraEvent.Type,
            cameraEvent.DetectedAt,
            SnapshotBase64 = cameraEvent.Snapshot is null ? null : Convert.ToBase64String(cameraEvent.Snapshot),
        };

        var response = await httpClient.PostAsJsonAsync("smarthome/camera/events", payload, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            logger.LogWarning("Cloud camera event returned {StatusCode}: {Body}", (int)response.StatusCode, body);
            return null;
        }

        var created = await response.Content.ReadFromJsonAsync<CameraEventCreated>(ct);
        logger.LogInformation("Sent {Type} from {Camera} to cloud ({Bytes} bytes snapshot)",
            cameraEvent.Type, cameraEvent.CameraId, cameraEvent.Snapshot?.Length ?? 0);
        return created?.Id;
    }

    /// <summary>Uploads the MP4 of an event; the cloud files it in the user's storage.</summary>
    public async Task<bool> UploadCameraClipAsync(Guid eventId, string path, double seconds, CancellationToken ct = default)
    {
        var token = await tokenProvider.GetTokenAsync(ct);
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await using var file = File.OpenRead(path);
        using var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        var url = $"smarthome/camera/events/{eventId}/clip?seconds={seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var response = await httpClient.PostAsync(url, content, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            logger.LogWarning("Cloud camera clip returned {StatusCode}: {Body}", (int)response.StatusCode, body);
            return false;
        }

        logger.LogInformation("Uploaded clip for event {EventId} ({Bytes} bytes, {Seconds:F0} s)", eventId, file.Length, seconds);
        return true;
    }

    private sealed record CameraEventCreated(Guid Id, bool Notified);
}

public record CameraEvent(string CameraId, string CameraName, string Type, DateTimeOffset DetectedAt, byte[]? Snapshot);
