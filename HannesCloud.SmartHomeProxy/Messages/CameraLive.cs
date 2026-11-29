namespace HannesCloud.Messages.SmartHome;

// Mirrors of HannesCloud.Messages.SmartHome/CameraLive.cs in the backend, like the other
// messages in this folder. The subject has to stay in step with nats/nats.conf, which lets
// this household's NATS user subscribe to its own subject only.
public static class CameraLiveSubjects
{
    public const string Prefix = "smarthome.camera.live";

    public static string ForUser(Guid userId) => $"{Prefix}.{userId:N}";
}

public record CameraLiveOffer(string Sdp, bool Hd);

public record CameraLiveAnswer(string? Sdp, string? Error);
