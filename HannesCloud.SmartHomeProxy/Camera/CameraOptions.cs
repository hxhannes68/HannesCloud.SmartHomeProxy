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
    /// ONVIF detections that are forwarded, matched against the end of the topic
    /// (<c>tns1:RuleEngine/MyRuleDetector/PeopleDetect</c>). Plain motion is left out on purpose:
    /// leaves, shadows and headlights trigger it all day.
    /// </summary>
    public List<string> Topics { get; set; } = ["PeopleDetect", "Package", "Visitor"];

    /// <summary>How long one detection type stays quiet after it was forwarded.</summary>
    public int CooldownSeconds { get; set; } = 30;
}
