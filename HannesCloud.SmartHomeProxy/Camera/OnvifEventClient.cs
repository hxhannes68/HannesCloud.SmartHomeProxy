using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Options;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Minimal ONVIF event client: one PullPoint subscription, pulled in a loop. Hand-written
/// SOAP rather than a WCF stack — four calls are all it takes, and they are easy to read
/// in a log when the camera turns one down.
/// </summary>
public partial class OnvifEventClient(HttpClient http, IOptions<CameraOptions> options)
{
    private const string EventsNamespace = "http://www.onvif.org/ver10/events/wsdl";
    private const string CreateAction = EventsNamespace + "/EventPortType/CreatePullPointSubscriptionRequest";
    private const string PullAction = EventsNamespace + "/PullPointSubscription/PullMessagesRequest";
    private const string RenewAction = "http://docs.oasis-open.org/wsn/bw-2/SubscriptionManager/RenewRequest";
    private const string UnsubscribeAction = "http://docs.oasis-open.org/wsn/bw-2/SubscriptionManager/UnsubscribeRequest";

    /// <summary>Asks the device where its event service lives and subscribes there.</summary>
    public async Task<string> SubscribeAsync(CancellationToken ct)
    {
        var camera = options.Value;
        var deviceUrl = $"http://{camera.Host}:{camera.OnvifPort}/onvif/device_service";
        var services = await this.SendAsync(deviceUrl, null,
            "<GetServices xmlns=\"http://www.onvif.org/ver10/device/wsdl\"><IncludeCapability>false</IncludeCapability></GetServices>", ct);
        var eventsUrl = FindEventsAddress(services) ?? throw new InvalidOperationException("Camera offers no ONVIF event service");

        var created = await this.SendAsync(eventsUrl, CreateAction,
            $"<CreatePullPointSubscription xmlns=\"{EventsNamespace}\"><InitialTerminationTime>PT120S</InitialTerminationTime></CreatePullPointSubscription>", ct);
        return created.Descendants().First(e => e.Name.LocalName == "Address").Value.Trim();
    }

    /// <summary>Waits up to a few seconds for notifications and returns them.</summary>
    public async Task<IReadOnlyList<OnvifDetection>> PullAsync(string subscription, CancellationToken ct)
    {
        var pulled = await this.SendAsync(subscription, PullAction,
            $"<PullMessages xmlns=\"{EventsNamespace}\"><Timeout>PT5S</Timeout><MessageLimit>50</MessageLimit></PullMessages>", ct);
        return ParseNotifications(pulled);
    }

    public Task RenewAsync(string subscription, CancellationToken ct) =>
        this.SendAsync(subscription, RenewAction,
            "<Renew xmlns=\"http://docs.oasis-open.org/wsn/b-2\"><TerminationTime>PT120S</TerminationTime></Renew>", ct);

    /// <summary>Frees the pull point; the camera has only two.</summary>
    public Task UnsubscribeAsync(string subscription, CancellationToken ct) =>
        this.SendAsync(subscription, UnsubscribeAction, "<Unsubscribe xmlns=\"http://docs.oasis-open.org/wsn/b-2\"/>", ct);

    public static string? FindEventsAddress(XDocument services) =>
        services.Descendants()
            .Where(e => e.Name.LocalName == "Service")
            .Where(e => e.Elements().Any(n => n.Name.LocalName == "Namespace" && n.Value.Trim() == EventsNamespace))
            .SelectMany(e => e.Elements().Where(n => n.Name.LocalName == "XAddr"))
            .Select(n => n.Value.Trim())
            .FirstOrDefault();

    /// <summary>
    /// Reads <c>NotificationMessage</c> elements into topic and on/off. Reolink names the flag
    /// <c>State</c> for AI detections and <c>IsMotion</c> for cell motion; any data item that
    /// is "true" counts as on.
    /// </summary>
    public static IReadOnlyList<OnvifDetection> ParseNotifications(XDocument doc) =>
        doc.Descendants()
            .Where(e => e.Name.LocalName == "NotificationMessage")
            .Select(ParseNotification)
            .ToList();

    private static OnvifDetection ParseNotification(XElement message)
    {
        var topic = message.Descendants().FirstOrDefault(e => e.Name.LocalName == "Topic")?.Value.Trim() ?? string.Empty;
        var data = message.Descendants().FirstOrDefault(e => e.Name.LocalName == "Data");
        var active = data?.Descendants()
            .Where(e => e.Name.LocalName == "SimpleItem")
            .Any(e => string.Equals((string?)e.Attribute("Value"), "true", StringComparison.OrdinalIgnoreCase)) ?? false;
        return new OnvifDetection(topic, active);
    }

    /// <summary>WS-Security UsernameToken with password digest, as ONVIF devices expect it.</summary>
    public static string SecurityHeader(string username, string password, byte[] nonce, DateTime createdUtc)
    {
        var created = createdUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var digest = SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created + password)]);
        return
            "<Security s:mustUnderstand=\"1\" xmlns=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd\"><UsernameToken>" +
            $"<Username>{System.Security.SecurityElement.Escape(username)}</Username>" +
            $"<Password Type=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-username-token-profile-1.0#PasswordDigest\">{Convert.ToBase64String(digest)}</Password>" +
            $"<Nonce EncodingType=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-soap-message-security-1.0#Base64Binary\">{Convert.ToBase64String(nonce)}</Nonce>" +
            $"<Created xmlns=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd\">{created}</Created>" +
            "</UsernameToken></Security>";
    }

    private async Task<XDocument> SendAsync(string url, string? action, string body, CancellationToken ct)
    {
        var camera = options.Value;
        var addressing = action is null ? string.Empty : $"<a:Action>{action}</a:Action><a:To>{url}</a:To>";
        var security = SecurityHeader(camera.Username, camera.Password, RandomNumberGenerator.GetBytes(16), DateTime.UtcNow);
        var envelope =
            "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:a=\"http://www.w3.org/2005/08/addressing\">" +
            $"<s:Header>{addressing}{security}</s:Header><s:Body>{body}</s:Body></s:Envelope>";

        using var content = new StringContent(envelope, Encoding.UTF8, "application/soap+xml");
        using var response = await http.PostAsync(url, content, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode || text.Contains("Fault>", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"ONVIF {(int)response.StatusCode}: {FaultReason(text)}");
        }

        return XDocument.Parse(text);
    }

    private static string FaultReason(string text)
    {
        var match = FaultText().Match(text);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        return text.Length > 200 ? text[..200] : text;
    }

    [GeneratedRegex("<[^>]*:Text[^>]*>([^<]*)<")]
    private static partial Regex FaultText();
}
