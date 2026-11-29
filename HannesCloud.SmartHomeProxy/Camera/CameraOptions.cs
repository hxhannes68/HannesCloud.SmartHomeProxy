namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>The Reolink camera at the front door. Empty <see cref="Host" /> switches the camera off.</summary>
public class CameraOptions
{
    /// <summary>Stable id sent to the cloud; events and notifications are grouped by it.</summary>
    public string CameraId { get; set; } = "haustuer";

    /// <summary>Name shown in notifications.</summary>
    public string Name { get; set; } = "Haustür";

    public string Host { get; set; } = string.Empty;
    public int OnvifPort { get; set; } = 8000;
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 fingerprint of the camera's self-signed HTTPS certificate. Snapshots only work
    /// once it is set; a mismatch is logged with the fingerprint seen.
    /// </summary>
    public string CertificateSha256 { get; set; } = string.Empty;

    /// <summary>
    /// ONVIF detections that are forwarded, matched against the end of the topic
    /// (<c>tns1:RuleEngine/MyRuleDetector/PeopleDetect</c>). Plain motion is left out on purpose:
    /// leaves, shadows and headlights trigger it all day. Which of these push is decided in the
    /// cloud's camera settings; all of them are recorded.
    /// </summary>
    /// <remarks>
    /// Starts empty: the configuration binder appends to a list it finds filled, which listed
    /// every topic twice. <see cref="EffectiveTopics" /> falls back to the defaults.
    /// </remarks>
    public List<string> Topics { get; set; } = [];

    public static readonly IReadOnlyList<string> DefaultTopics =
        ["PeopleDetect", "Package", "Visitor", "DogCatDetect", "VehicleDetect"];

    public IReadOnlyList<string> EffectiveTopics => this.Topics.Count > 0 ? this.Topics.Distinct().ToList() : DefaultTopics;

    /// <summary>How long one detection type stays quiet after it was forwarded.</summary>
    public int CooldownSeconds { get; set; } = 30;

    /// <summary>Stream the clips are recorded from (go2rtc's copy of the main stream). Empty: no clips.</summary>
    public string RecordStreamUrl { get; set; } = "rtsp://go2rtc:8554/door";

    /// <summary>Seconds before the detection a clip starts with, taken from the rolling buffer.</summary>
    public int PreRollSeconds { get; set; } = 6;

    /// <summary>Seconds after the last detection a clip runs on.</summary>
    public int PostRollSeconds { get; set; } = 15;

    /// <summary>Longest clip; a detection that never ends must not record forever.</summary>
    public int MaxClipSeconds { get; set; } = 120;

    public string BufferDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "camera-buffer");

    /// <summary>go2rtc's API inside the compose network, for the live view's WebRTC answers.</summary>
    public string Go2RtcApiUrl { get; set; } = "http://go2rtc:1984";

    public string Go2RtcApiUser { get; set; } = "proxy";

    /// <summary>Bound from <c>Go2Rtc__ApiPassword</c> (see Program), the same value as in go2rtc.env.</summary>
    public string Go2RtcApiPassword { get; set; } = string.Empty;
}
