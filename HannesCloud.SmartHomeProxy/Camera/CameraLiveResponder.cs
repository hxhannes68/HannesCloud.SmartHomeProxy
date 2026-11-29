using System.Text;
using HannesCloud.Messages.SmartHome;
using HannesCloud.SmartHomeProxy.Cloud;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.Serializers.Json;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Answers the live view's WebRTC offers. The SmartHome service sends them over NATS to this
/// household's subject; the offer goes to the local go2rtc, its answer goes back. go2rtc's
/// API therefore never has to be reachable from outside the compose network.
/// </summary>
public class CameraLiveResponder(
    IHttpClientFactory httpClientFactory,
    IOptions<NatsOptions> natsOptions,
    IOptions<CloudOptions> cloudOptions,
    IOptions<CameraOptions> cameraOptions,
    ILogger<CameraLiveResponder> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var subject = CameraLiveSubjects.ForUser(cloudOptions.Value.OwnerUserId);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await this.ServeAsync(subject, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Camera live signalling lost, retrying in 15s");
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }

    private async Task ServeAsync(string subject, CancellationToken ct)
    {
        await using var connection = new NatsConnection(natsOptions.Value.ToNatsOpts());
        logger.LogInformation("Camera live signalling listening on {Subject}", subject);

        await foreach (var msg in connection.SubscribeAsync<CameraLiveOffer>(subject, cancellationToken: ct))
        {
            var answer = await this.AnswerAsync(msg.Data, ct);
            await msg.ReplyAsync(answer, cancellationToken: ct);
        }
    }

    private async Task<CameraLiveAnswer> AnswerAsync(CameraLiveOffer? offer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(offer?.Sdp))
        {
            return new CameraLiveAnswer(null, "empty offer");
        }

        try
        {
            var http = httpClientFactory.CreateClient(nameof(CameraLiveResponder));
            var stream = offer.Hd ? "door" : "door_sub";
            var url = $"{cameraOptions.Value.Go2RtcApiUrl.TrimEnd('/')}/api/webrtc?src={stream}";
            var camera = cameraOptions.Value;
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(offer.Sdp, Encoding.UTF8, "application/sdp"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{camera.Go2RtcApiUser}:{camera.Go2RtcApiPassword}")));
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("go2rtc answered {Status}: {Body}", (int)response.StatusCode, body);
                return new CameraLiveAnswer(null, $"go2rtc {(int)response.StatusCode}");
            }

            logger.LogInformation("Camera live view opened ({Stream})", stream);
            return new CameraLiveAnswer(body, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("go2rtc not reachable: {Message}", ex.Message);
            return new CameraLiveAnswer(null, "go2rtc not reachable");
        }
    }
}
