using System.Diagnostics;
using HannesCloud.SmartHomeProxy.Cloud;
using Microsoft.Extensions.Options;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Cuts a clip from the segment buffer once a detection is over and uploads it to the event
/// it belongs to. A detection while a clip is still running extends that clip instead of
/// starting a second one, up to <see cref="CameraOptions.MaxClipSeconds" />.
/// </summary>
public class ClipRecorder(
    SmartHomeCloudClient cloud,
    IOptions<CameraOptions> options,
    TimeProvider time,
    ILogger<ClipRecorder> logger)
{
    /// <summary>Waited past the end, so ffmpeg has closed the segment holding it.</summary>
    private static readonly TimeSpan FlushDelay = TimeSpan.FromSeconds(5);

    private readonly Lock gate = new();
    private Recording? current;

    /// <summary>Starts a clip for this event, or extends the one that is running.</summary>
    public void Start(Guid eventId)
    {
        var camera = options.Value;
        if (string.IsNullOrEmpty(camera.RecordStreamUrl))
        {
            return;
        }

        var now = time.GetUtcNow();
        lock (this.gate)
        {
            if (this.current is not null)
            {
                this.current.Extend(now.AddSeconds(camera.PostRollSeconds));
                return;
            }

            this.current = new Recording(eventId, now.AddSeconds(-camera.PreRollSeconds),
                now.AddSeconds(camera.PostRollSeconds), now.AddSeconds(camera.MaxClipSeconds));
        }

        _ = Task.Run(this.FinishAsync);
    }

    /// <summary>The person is still there: keep the running clip going.</summary>
    public void Extend()
    {
        var until = time.GetUtcNow().AddSeconds(options.Value.PostRollSeconds);
        lock (this.gate)
        {
            this.current?.Extend(until);
        }
    }

    private async Task FinishAsync()
    {
        var wait = this.Remaining();
        while (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, time);
            wait = this.Remaining();
        }

        Recording recording;
        lock (this.gate)
        {
            recording = this.current!;
            this.current = null;
        }

        try
        {
            await this.CutAndUploadAsync(recording);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Camera clip for event {EventId} failed", recording.EventId);
        }
    }

    private TimeSpan Remaining()
    {
        lock (this.gate)
        {
            return this.current!.End + FlushDelay - time.GetUtcNow();
        }
    }

    private async Task CutAndUploadAsync(Recording recording)
    {
        var segments = ClipWindow.Select(ClipWindow.Read(options.Value.BufferDirectory), recording.From, recording.End);
        if (segments.Count == 0)
        {
            logger.LogWarning("No buffered video for event {EventId} — is go2rtc running?", recording.EventId);
            return;
        }

        var list = Path.Combine(options.Value.BufferDirectory, $"{recording.EventId:N}.txt");
        var clip = Path.Combine(Path.GetTempPath(), $"{recording.EventId:N}.mp4");
        await File.WriteAllLinesAsync(list, segments.Select(s => $"file '{s.Path}'"));
        try
        {
            await ConcatAsync(list, clip);
            var seconds = (recording.End - recording.From).TotalSeconds;
            await cloud.UploadCameraClipAsync(recording.EventId, clip, seconds);
        }
        finally
        {
            File.Delete(list);
            File.Delete(clip);
        }
    }

    private static async Task ConcatAsync(string list, string target)
    {
        var info = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true,
            ArgumentList =
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-f", "concat", "-safe", "0", "-i", list,
                "-c", "copy", "-movflags", "+faststart", target,
            },
        };

        using var process = Process.Start(info)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg concat failed: {error.Trim()}");
        }
    }

    private sealed class Recording(Guid eventId, DateTimeOffset from, DateTimeOffset end, DateTimeOffset latestEnd)
    {
        public Guid EventId { get; } = eventId;
        public DateTimeOffset From { get; } = from;
        public DateTimeOffset End { get; private set; } = end;

        public void Extend(DateTimeOffset until)
        {
            var capped = until > latestEnd ? latestEnd : until;
            if (capped > this.End)
            {
                this.End = capped;
            }
        }
    }
}
