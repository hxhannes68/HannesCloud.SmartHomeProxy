using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HannesCloud.SmartHomeProxy.Camera;

/// <summary>
/// Pins the camera's self-signed certificate by its SHA-256 fingerprint. The camera has no
/// certificate a CA vouches for, and accepting any certificate would let any device on the
/// LAN pose as the camera and catch its admin login.
/// </summary>
public static class CameraCertificate
{
    /// <summary>
    /// The fingerprint written the way openssl prints it, or without colons; case does not matter.
    /// Empty pins nothing and therefore trusts nothing.
    /// </summary>
    public static bool Matches(X509Certificate2? certificate, string pinnedSha256)
    {
        var pinned = Normalize(pinnedSha256);
        if (certificate is null || pinned.Length == 0)
        {
            return false;
        }

        return string.Equals(Fingerprint(certificate), pinned, StringComparison.Ordinal);
    }

    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));

    private static string Normalize(string value) =>
        value.Replace(":", string.Empty).Replace(" ", string.Empty).Trim().ToUpperInvariant();

    /// <summary>The handler for the camera's HTTPS client; a mismatch is logged with the fingerprint seen.</summary>
    public static HttpClientHandler Handler(CameraOptions options, ILogger logger) => new()
    {
        ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
        {
            if (Matches(certificate, options.CertificateSha256))
            {
                return true;
            }

            logger.LogWarning(
                "Camera certificate not trusted (seen SHA-256 {Fingerprint}). If that is your camera, set Camera__CertificateSha256 to it.",
                certificate is null ? "none" : Fingerprint(certificate));
            return false;
        },
    };
}
