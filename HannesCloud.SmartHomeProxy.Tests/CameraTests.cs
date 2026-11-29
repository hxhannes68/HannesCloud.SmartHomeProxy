using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using HannesCloud.SmartHomeProxy.Camera;
using Shouldly;

namespace HannesCloud.SmartHomeProxy.Tests;

public class CameraDetectionFilterTests
{
    private const string People = "tns1:RuleEngine/MyRuleDetector/PeopleDetect";
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 13, 0, 0, TimeSpan.Zero);

    private static CameraDetectionFilter Filter() => new(["PeopleDetect", "Package"], TimeSpan.FromSeconds(30));

    [Fact]
    public void A_person_appearing_is_reported_once()
    {
        var filter = Filter();

        filter.Accept(new OnvifDetection(People, true), T0).ShouldBe("PeopleDetect");
        filter.Accept(new OnvifDetection(People, true), T0.AddSeconds(1)).ShouldBeNull();
    }

    [Fact]
    public void Flickering_detection_stays_quiet_for_the_cooldown()
    {
        var filter = Filter();
        filter.Accept(new OnvifDetection(People, true), T0);
        filter.Accept(new OnvifDetection(People, false), T0.AddSeconds(5));

        filter.Accept(new OnvifDetection(People, true), T0.AddSeconds(10)).ShouldBeNull();
        filter.Accept(new OnvifDetection(People, false), T0.AddSeconds(20));
        filter.Accept(new OnvifDetection(People, true), T0.AddSeconds(31)).ShouldBe("PeopleDetect");
    }

    [Fact]
    public void Unconfigured_detections_are_ignored()
    {
        Filter().Accept(new OnvifDetection("tns1:RuleEngine/CellMotionDetector/Motion", true), T0).ShouldBeNull();
    }

    [Fact]
    public void A_person_already_there_when_subscribing_is_not_news()
    {
        var filter = Filter();
        filter.ResetStates([new OnvifDetection(People, true)]);

        filter.Accept(new OnvifDetection(People, true), T0).ShouldBeNull();
        filter.Accept(new OnvifDetection(People, false), T0.AddSeconds(1));
        filter.Accept(new OnvifDetection(People, true), T0.AddSeconds(2)).ShouldBe("PeopleDetect");
    }
}

public class OnvifEventClientTests
{
    [Fact]
    public void Reads_topic_and_state_from_a_reolink_pull_response()
    {
        // Shape as the RLC-840A answered PullMessages in the spike, trimmed to two messages.
        var xml = """
            <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:wsnt="http://docs.oasis-open.org/wsn/b-2" xmlns:tt="http://www.onvif.org/ver10/schema">
              <s:Body><PullMessagesResponse>
                <wsnt:NotificationMessage>
                  <wsnt:Topic Dialect="http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet">tns1:RuleEngine/MyRuleDetector/PeopleDetect</wsnt:Topic>
                  <wsnt:Message><tt:Message UtcTime="2026-11-29T11:14:31Z">
                    <tt:Source><tt:SimpleItem Name="Source" Value="000"/></tt:Source>
                    <tt:Data><tt:SimpleItem Name="State" Value="true"/></tt:Data>
                  </tt:Message></wsnt:Message>
                </wsnt:NotificationMessage>
                <wsnt:NotificationMessage>
                  <wsnt:Topic>tns1:RuleEngine/CellMotionDetector/Motion</wsnt:Topic>
                  <wsnt:Message><tt:Message>
                    <tt:Source><tt:SimpleItem Name="Rule" Value="true"/></tt:Source>
                    <tt:Data><tt:SimpleItem Name="IsMotion" Value="false"/></tt:Data>
                  </tt:Message></wsnt:Message>
                </wsnt:NotificationMessage>
              </PullMessagesResponse></s:Body>
            </s:Envelope>
            """;

        var detections = OnvifEventClient.ParseNotifications(XDocument.Parse(xml));

        detections.ShouldBe([
            new OnvifDetection("tns1:RuleEngine/MyRuleDetector/PeopleDetect", true),
            // A "true" in the source part must not count — only the data says on or off.
            new OnvifDetection("tns1:RuleEngine/CellMotionDetector/Motion", false),
        ]);
    }

    [Fact]
    public void Finds_the_event_service_among_the_device_services()
    {
        var xml = """
            <Envelope><Body><GetServicesResponse>
              <Service><Namespace>http://www.onvif.org/ver10/device/wsdl</Namespace><XAddr>http://cam:8000/onvif/device_service</XAddr></Service>
              <Service><Namespace>http://www.onvif.org/ver10/events/wsdl</Namespace><XAddr>http://cam:8000/onvif/event_service</XAddr></Service>
            </GetServicesResponse></Body></Envelope>
            """;

        OnvifEventClient.FindEventsAddress(XDocument.Parse(xml)).ShouldBe("http://cam:8000/onvif/event_service");
    }

    [Fact]
    public void The_password_digest_follows_the_ws_security_formula()
    {
        var nonce = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var created = new DateTime(2026, 11, 29, 11, 0, 0, DateTimeKind.Utc);

        var header = OnvifEventClient.SecurityHeader("admin", "secret", nonce, created);

        var expected = Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes("2026-11-29T11:00:00.000Zsecret")]));
        header.ShouldContain($">{expected}</Password>");
        header.ShouldContain("<Created xmlns=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd\">2026-11-29T11:00:00.000Z</Created>");
        header.ShouldNotContain("secret<");
    }
}

public class ClipWindowTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static BufferSegment Segment(int offset) => new($"{T0.ToUnixTimeSeconds() + offset}.ts", T0.ToUnixTimeSeconds() + offset);

    [Fact]
    public void Starts_with_the_segment_running_at_the_pre_roll()
    {
        // Segments at -8, -6, -4 … +20; the clip starts 5 s before the detection.
        var segments = Enumerable.Range(-4, 15).Select(i => Segment(i * 2)).ToList();

        var clip = ClipWindow.Select(segments, T0.AddSeconds(-5), T0.AddSeconds(10));

        clip.First().StartUnixSeconds.ShouldBe(T0.ToUnixTimeSeconds() - 6);
        clip.Last().StartUnixSeconds.ShouldBe(T0.ToUnixTimeSeconds() + 10);
    }

    [Fact]
    public void Leaves_out_the_segment_ffmpeg_is_still_writing()
    {
        var segments = new[] { Segment(0), Segment(2), Segment(4) };

        var clip = ClipWindow.Select(segments, T0, T0.AddSeconds(30));

        clip.Select(s => s.StartUnixSeconds - T0.ToUnixTimeSeconds()).ShouldBe([0L, 2L]);
    }

    [Fact]
    public void An_empty_buffer_gives_no_clip()
    {
        ClipWindow.Select([Segment(0)], T0, T0.AddSeconds(10)).ShouldBeEmpty();
    }
}

public class CameraOptionsTests
{
    [Fact]
    public void Configured_topics_are_listed_once()
    {
        var config = Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder(),new Dictionary<string, string?>
            {
                ["Camera:Topics:0"] = "PeopleDetect",
                ["Camera:Topics:1"] = "Package",
            })
            .Build();
        var options = new CameraOptions();
        Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(config.GetSection("Camera"), options);

        options.EffectiveTopics.ShouldBe(["PeopleDetect", "Package"]);
        new CameraOptions().EffectiveTopics.ShouldBe(CameraOptions.DefaultTopics);
    }
}

public class CameraSnapshotSecurityTests
{
    [Fact]
    public void Reads_the_session_token_from_the_login_answer()
    {
        var lease = ReolinkLogin.ParseToken("""[{"cmd":"Login","code":0,"value":{"Token":{"leaseTime":3600,"name":"abc123"}}}]""");

        lease.ShouldNotBeNull();
        lease.Value.Token.ShouldBe("abc123");
        lease.Value.Lease.ShouldBe(TimeSpan.FromHours(1));
    }

    [Fact]
    public void A_refused_login_gives_no_token()
    {
        ReolinkLogin.ParseToken("""[{"cmd":"Login","code":1,"error":{"detail":"login failed","rspCode":-7}}]""").ShouldBeNull();
    }

    [Fact]
    public void Only_the_pinned_certificate_is_trusted()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=camera", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var camera = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var fingerprint = CameraCertificate.Fingerprint(camera);
        var opensslStyle = string.Join(":", Enumerable.Range(0, fingerprint.Length / 2).Select(i => fingerprint.Substring(i * 2, 2)));

        CameraCertificate.Matches(camera, opensslStyle).ShouldBeTrue();
        CameraCertificate.Matches(camera, fingerprint.ToLowerInvariant()).ShouldBeTrue();
        CameraCertificate.Matches(camera, new string('A', 64)).ShouldBeFalse();
        CameraCertificate.Matches(camera, "").ShouldBeFalse();
        CameraCertificate.Matches(null, fingerprint).ShouldBeFalse();
    }
}
