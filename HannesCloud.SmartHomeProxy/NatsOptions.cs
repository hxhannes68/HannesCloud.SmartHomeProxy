using NATS.Client.Core;
using NATS.Client.Serializers.Json;

namespace HannesCloud.SmartHomeProxy;

public class NatsOptions
{
    /// <summary>
    /// The proxy's own reply inbox. nats.conf lets the smarthomeproxy user subscribe to this
    /// prefix only, not to the shared <c>_INBOX.&gt;</c> where other clients' replies arrive.
    /// </summary>
    public const string InboxPrefix = "_INBOX_smarthomeproxy";

    public string Url { get; set; } = string.Empty;

    public NatsOpts ToNatsOpts() => new()
    {
        Url = this.Url,
        InboxPrefix = InboxPrefix,
        SerializerRegistry = NatsJsonSerializerRegistry.Default,
    };
}
