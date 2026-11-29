namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>One buffered segment: a file ffmpeg names after the Unix second it starts at.</summary>
public record BufferSegment(string Path, long StartUnixSeconds);

/// <summary>Which buffered segments make up a clip. Kept apart from ffmpeg so it can be tested.</summary>
public static class ClipWindow
{
    /// <summary>
    /// The segments from the one running at <paramref name="from" /> up to <paramref name="to" />.
    /// The newest segment is left out: ffmpeg is still writing it.
    /// </summary>
    public static IReadOnlyList<BufferSegment> Select(IReadOnlyList<BufferSegment> segments,
        DateTimeOffset from, DateTimeOffset to)
    {
        var ordered = segments.OrderBy(s => s.StartUnixSeconds).ToList();
        if (ordered.Count < 2)
        {
            return [];
        }

        var finished = ordered[..^1];
        var fromSeconds = from.ToUnixTimeSeconds();
        var toSeconds = to.ToUnixTimeSeconds();

        // The segment that was running at "from" started before it, so it is the last one
        // starting at or before that moment.
        var first = finished.LastOrDefault(s => s.StartUnixSeconds <= fromSeconds) ?? finished[0];
        return finished
            .Where(s => s.StartUnixSeconds >= first.StartUnixSeconds && s.StartUnixSeconds <= toSeconds)
            .ToList();
    }

    public static IReadOnlyList<BufferSegment> Read(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.GetFiles(directory, "*.ts")
            .Select(path => (Path: path, Ok: long.TryParse(System.IO.Path.GetFileNameWithoutExtension(path), out var start), Start: start))
            .Where(x => x.Ok)
            .Select(x => new BufferSegment(x.Path, x.Start))
            .ToList();
    }
}
