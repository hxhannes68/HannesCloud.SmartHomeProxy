using Microsoft.Extensions.Options;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Takes a JPEG through Reolink's HTTP API (<c>cmd=Snap</c>). The camera only speaks HTTPS
/// with a self-signed certificate, so this client's handler accepts that — it talks to the
/// one camera on the LAN and nothing else.
/// </summary>
public class CameraSnapshotClient(HttpClient http, IOptions<CameraOptions> options, ILogger<CameraSnapshotClient> logger)
{
    /// <summary>The snapshot, or null when the camera didn't deliver one — the event still goes out without it.</summary>
    public async Task<byte[]?> TakeAsync(CancellationToken ct)
    {
        var camera = options.Value;
        var url = $"https://{camera.Host}/cgi-bin/api.cgi?cmd=Snap&channel=0&rs={Guid.NewGuid():N}" +
                  $"&user={Uri.EscapeDataString(camera.Username)}&password={Uri.EscapeDataString(camera.Password)}";
        try
        {
            using var response = await http.GetAsync(url, ct);
            var isJpeg = response.Content.Headers.ContentType?.MediaType == "image/jpeg";
            if (!response.IsSuccessStatusCode || !isJpeg)
            {
                logger.LogWarning("Camera snapshot failed with {Status} ({Type})", (int)response.StatusCode,
                    response.Content.Headers.ContentType?.MediaType);
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Camera snapshot failed: {Message}", ex.Message);
            return null;
        }
    }
}
