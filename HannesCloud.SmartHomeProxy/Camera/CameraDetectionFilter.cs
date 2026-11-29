namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>One ONVIF notification: which detection, and whether it is on or off.</summary>
public record OnvifDetection(string Topic, bool Active);

/// <summary>
/// Turns the camera's stream of on/off notifications into the moments worth reporting.
///
/// ONVIF sends the current state of every rule when the subscription starts and then on
/// each change, so a person at the door shows up as PeopleDetect=true, false, true … within
/// seconds. Only a change from off to on counts, and once one went out the same type stays
/// quiet for the cooldown.
/// </summary>
public class CameraDetectionFilter(IReadOnlyList<string> topics, TimeSpan cooldown)
{
    private readonly Dictionary<string, bool> active = [];
    private readonly Dictionary<string, DateTimeOffset> lastReported = [];

    /// <summary>The configured type this detection is about, or null when it is not one of them.</summary>
    public string? Match(string topic) =>
        topics.FirstOrDefault(t => topic.EndsWith(t, StringComparison.OrdinalIgnoreCase));

    /// <summary>Returns the type to report, or null when this notification is not news.</summary>
    public string? Accept(OnvifDetection detection, DateTimeOffset now)
    {
        var type = this.Match(detection.Topic);
        if (type is null)
        {
            return null;
        }

        var wasActive = this.active.GetValueOrDefault(type);
        this.active[type] = detection.Active;
        if (!detection.Active || wasActive)
        {
            return null;
        }

        if (this.lastReported.TryGetValue(type, out var last) && now - last < cooldown)
        {
            return null;
        }

        this.lastReported[type] = now;
        return type;
    }

    /// <summary>
    /// Forgets the on/off state after a new subscription: the camera sends the current state
    /// again, and a person who was already there is not news.
    /// </summary>
    public void ResetStates(IEnumerable<OnvifDetection> initial)
    {
        foreach (var detection in initial)
        {
            this.Remember(detection);
        }
    }

    private void Remember(OnvifDetection detection)
    {
        var type = this.Match(detection.Topic);
        if (type is null)
        {
            return;
        }

        this.active[type] = detection.Active;
    }
}
