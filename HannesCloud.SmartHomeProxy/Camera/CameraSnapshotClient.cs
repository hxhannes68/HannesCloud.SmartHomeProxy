using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Takes a JPEG through Reolink's HTTP API (<c>cmd=Snap</c>). Logs in once with
/// <c>cmd=Login</c> (the password travels in the POST body over the pinned HTTPS connection)
/// and then uses the session token in the URL, so the admin password never sits in a query
/// string.
/// </summary>
public class CameraSnapshotClient(HttpClient http, IOptions<CameraOptions> options, TimeProvider time,
    ILogger<CameraSnapshotClient> logger)
{
    /// <summary>Renewed this long before the camera's lease runs out.</summary>
    private static readonly TimeSpan RenewMargin = TimeSpan.FromMinutes(1);

    private string? token;
    private DateTimeOffset tokenExpires;

    /// <summary>The snapshot, or null when the camera didn't deliver one — the event still goes out without it.</summary>
    public async Task<byte[]?> TakeAsync(CancellationToken ct)
    {
        try
        {
            var snapshot = await this.SnapAsync(ct);
            if (snapshot is not null)
            {
                return snapshot;
            }

            // Token rejected (camera rebooted, lease ended early): log in again, once.
            this.token = null;
            return await this.SnapAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Camera snapshot failed: {Message}", ex.Message);
            return null;
        }
    }

    private async Task<byte[]?> SnapAsync(CancellationToken ct)
    {
        var token = await this.GetTokenAsync(ct);
        if (token is null)
        {
            return null;
        }

        var url = $"https://{options.Value.Host}/cgi-bin/api.cgi?cmd=Snap&channel=0&rs={Guid.NewGuid():N}&token={Uri.EscapeDataString(token)}";
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "image/jpeg")
        {
            logger.LogDebug("Camera snapshot answered {Status} ({Type})", (int)response.StatusCode,
                response.Content.Headers.ContentType?.MediaType);
            return null;
        }

        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<string?> GetTokenAsync(CancellationToken ct)
    {
        if (this.token is not null && time.GetUtcNow() < this.tokenExpires)
        {
            return this.token;
        }

        var camera = options.Value;
        var login = new[]
        {
            new
            {
                cmd = "Login",
                param = new { User = new { Version = "0", userName = camera.Username, password = camera.Password } },
            },
        };
        using var response = await http.PostAsJsonAsync($"https://{camera.Host}/cgi-bin/api.cgi?cmd=Login", login, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        var lease = ReolinkLogin.ParseToken(body);
        if (lease is null)
        {
            logger.LogWarning("Camera login failed ({Status})", (int)response.StatusCode);
            return null;
        }

        this.token = lease.Value.Token;
        this.tokenExpires = time.GetUtcNow() + lease.Value.Lease - RenewMargin;
        return this.token;
    }
}

/// <summary>Reads Reolink's login answer: <c>[{"cmd":"Login","code":0,"value":{"Token":{"leaseTime":3600,"name":"…"}}}]</c>.</summary>
public static class ReolinkLogin
{
    public static (string Token, TimeSpan Lease)? ParseToken(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return null;
        }

        var answer = doc.RootElement[0];
        if (!answer.TryGetProperty("code", out var code) || code.GetInt32() != 0
            || !answer.TryGetProperty("value", out var value) || !value.TryGetProperty("Token", out var token))
        {
            return null;
        }

        var name = token.GetProperty("name").GetString();
        var lease = token.TryGetProperty("leaseTime", out var seconds) ? seconds.GetInt32() : 3600;
        return string.IsNullOrEmpty(name) ? null : (name, TimeSpan.FromSeconds(lease));
    }
}
