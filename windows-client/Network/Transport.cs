using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

internal static class Transport
{
    public static Uri Origin(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 ||
            origin.Fragment.Length != 0 || origin.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new ArgumentException("请填写不含路径的 HTTPS 网关地址。");
        return origin;
    }

    public static string Pin(string pin)
    {
        if (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)) throw new ArgumentException("请核对服务器证书的 64 位 SHA-256 指纹。");
        return pin.ToLowerInvariant();
    }

    // Both the pin and the server identity must match. For the explicitly
    // pinned self-signed lab gateway, anchor trust to exactly that one leaf.
    internal static bool Verify(Uri origin, string pin, X509Certificate2? cert, SslPolicyErrors errors)
    {
        if (cert == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0 ||
            !cert.MatchesHostname(origin.IdnHost, allowWildcards: false, allowCommonName: false) ||
            !string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase) ||
            DateTime.UtcNow < cert.NotBefore.ToUniversalTime() || DateTime.UtcNow >= cert.NotAfter.ToUniversalTime()) return false;
        if (errors == SslPolicyErrors.None) return true;
        if (!cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData)) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(cert);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS server
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(cert) && chain.ChainElements.Count == 1;
    }

    public static SocketsHttpHandler Handler(Uri origin, string pin, X509Certificate2? client = null)
    {
        pin = Pin(pin);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowTlsResume = false,
                ClientCertificates = client == null ? null : new X509CertificateCollection { client },
                LocalCertificateSelectionCallback = client == null ? null : (_, _, _, _, _) => client,
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.Offline
                },
                RemoteCertificateValidationCallback = (_, cert, _, errors) => Verify(origin, pin, cert as X509Certificate2, errors)
            }
        };
    }

    public static HttpClient Http(Uri origin, string pin, X509Certificate2? client = null) =>
        new(Handler(origin, pin, client)) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 65536 };

    public static async Task<JsonElement> Post(HttpClient http, string path, HttpContent body, string? secret, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body };
        if (secret != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("网关拒绝请求。", null, response.StatusCode);
        return Wire.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }
}
