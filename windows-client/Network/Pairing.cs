using System;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

internal static class Pairing
{
    internal const string KeyPrefix = "Pogo-CU-v1-";

    public static async Task<NodeIdentity> EnrollAsync(string server, string pin, string name,
        Action<PairingCode> showCode, Func<PairingApproval, CancellationToken, Task<bool>> confirm,
        bool selfTest, CancellationToken token)
    {
        var origin = Transport.Origin(server);
        pin = Transport.Pin(pin);
        using var http = Transport.Http(origin, pin);
        var gateway = await GatewayDiscovery.ResolveAsync(http, token);
        token.ThrowIfCancellationRequested();
        string keyName = KeyPrefix + (selfTest ? "test-" : "node-") + Wire.Id();
        // A named key is required by Windows Schannel. The fixture key is
        // never associated with the interactive user's saved enrollment.
        var key = CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters
        {
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing,
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider
        });
        try
        {
            using var signer = new ECDsaCng(key);
            var req = new CertificateRequest("CN=Pogo Windows", signer, HashAlgorithmName.SHA256);
            var csr = Convert.ToBase64String(req.CreateSigningRequest());
            var hash = Convert.ToHexStringLower(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()));
            var start = await Transport.Post(http, "/device-enroll/v1/requests", JsonContent.Create(new { name, csr }), null, token);
            var requestId = start.Key("request_id");
            var secret = start.Text("poll_secret", 512);
            if (!string.Equals(start.Text("fingerprint"), hash, StringComparison.OrdinalIgnoreCase)) throw Wire.Invalid();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(start.Number("expires_in", 1, 300)));
            var ct = timeout.Token;
            showCode(new(start.Text("user_code", 16), hash));
            while (true)
            {
                await Task.Delay(5000, ct);
                var poll = await Transport.Post(http, "/device-enroll/v1/poll", JsonContent.Create(new { request_id = requestId }), secret, ct);
                if (poll.Key("state") == "pending") continue;
                if (poll.Key("state") != "approved") throw new InvalidOperationException("配对被拒绝或已过期。");
                var principal = poll.Key("principal");
                var approval = new PairingApproval(principal, poll.Text("account", 128), poll.Text("alias", 128), hash,
                    origin.GetLeftPart(UriPartial.Authority), pin, gateway.ServerName, gateway.Subprotocol);
                if (!await confirm(approval, ct)) throw new OperationCanceledException("已拒绝配对。");
                ct.ThrowIfCancellationRequested();
                var signed = signer.SignData(Encoding.UTF8.GetBytes(poll.Text("challenge", 512)), HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence);
                var proof = new { request_id = requestId, signature = Convert.ToBase64String(signed) };
                var finish = await Transport.Post(http, "/device-enroll/v1/confirm", JsonContent.Create(proof), secret, ct);
                if (finish.Key("principal") != principal) throw Wire.Invalid();
                var der = Convert.FromBase64String(finish.Text("certificate", 16384));
                ct.ThrowIfCancellationRequested();
                return NodeIdentity.Create(new(origin.AbsoluteUri, pin, finish.Key("device"), principal,
                    keyName, der, RandomNumberGenerator.GetBytes(32), approval.Alias, gateway.Subprotocol), key, selfTest);
            }
        }
        catch
        {
            try { key.Delete(); }
            finally { key.Dispose(); }
            throw;
        }
    }
}
