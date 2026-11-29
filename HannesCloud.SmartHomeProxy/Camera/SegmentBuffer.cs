using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Keeps the last couple of minutes of the camera's main stream as 2-second segments, so a
/// clip can start a few seconds before the detection. ffmpeg only copies the stream; nothing
/// is re-encoded. Restarted after a pause whenever ffmpeg exits (stream lost, go2rtc restart).
/// </summary>
public class SegmentBuffer(IOptions<CameraOptions> options, TimeProvider time, ILogger<SegmentBuffer> logger)
    : BackgroundService
{
    /// <summary>Older segments are deleted; a clip never reaches further back than this.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var directory = options.Value.BufferDirectory;
        Directory.CreateDirectory(directory);
        using var pruning = this.StartPruning(directory, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await this.RunFfmpegAsync(directory, stoppingToken);
            await Task.Delay(RestartDelay, time, stoppingToken);
        }
    }

    private async Task RunFfmpegAsync(string directory, CancellationToken ct)
    {
        var info = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true,
            ArgumentList =
            {
                "-hide_banner", "-loglevel", "error",
                "-rtsp_transport", "tcp", "-i", options.Value.RecordStreamUrl,
                "-c", "copy", "-f", "segment", "-segment_time", "2", "-reset_timestamps", "1",
                "-strftime", "1", Path.Combine(directory, "%s.ts"),
            },
        };

        try
        {
            using var process = Process.Start(info)!;
            logger.LogInformation("Camera segment buffer recording from {Url}", options.Value.RecordStreamUrl);
            await using var registration = ct.Register(() => process.Kill());
            var error = await process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(CancellationToken.None);
            if (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Camera segment buffer stopped ({Code}): {Error}", process.ExitCode, error.Trim());
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogError("ffmpeg could not be started: {Message}", ex.Message);
        }
    }

    private Timer StartPruning(string directory, CancellationToken ct) =>
        new(_ => this.Prune(directory, ct), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    private void Prune(string directory, CancellationToken ct)
    {
        var limit = time.GetUtcNow() - Keep;
        foreach (var segment in ClipWindow.Read(directory).Where(s => s.StartUnixSeconds < limit.ToUnixTimeSeconds()))
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            TryDelete(segment.Path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Still open by a clip being cut; the next round gets it.
        }
    }
}
