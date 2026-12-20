using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

// Discovery is only used before enrollment. It cannot change the HTTPS
// origin, TLS pin, path layout or authority granted to an enrolled device.
internal sealed record GatewayDiscovery(string ServerName, string Subprotocol)
{
    internal const string Path = "/.well-known/awesomedive";
    internal const int Limit = 8192;

    public static async Task<GatewayDiscovery> ResolveAsync(HttpClient http, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        using var response = await http.GetAsync(Path, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // Only a pinned legacy gateway without a discovery document may
        // use the old wire contract. Never fall back after a failed upgrade.
        if (response.StatusCode == HttpStatusCode.NotFound) return new("兼容网关", Wire.Version);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("无法确认服务端支持的协议。", null, response.StatusCode);
        var type = response.Content.Headers.ContentType;
        if (type == null || !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            !response.Content.Headers.TryGetValues("Content-Type", out var types) || types.Count() != 1 ||
            type.Parameters.Count > 1 || (type.Parameters.Count != 0 &&
                !string.Equals(type.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
            throw Wire.Invalid();
        await response.Content.LoadIntoBufferAsync(Limit, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length > Limit) throw Wire.Invalid();
        var m = Wire.Parse(bytes);
        m.Fields("protocol versions server capabilities");
        string name = m.Text("server", 64);
        if (m.Text("protocol") != "awesomedive" || name.Trim() != name ||
            name.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or
                UnicodeCategory.OtherNotAssigned || Rune.IsWhiteSpace(r) && r.Value != ' ')) throw Wire.Invalid();
        var versions = Tokens(m.GetProperty("versions"));
        var capabilities = Tokens(m.GetProperty("capabilities"));
        if (!versions.Contains(Wire.AwesomeDiveV1) ||
            !capabilities.IsSupersetOf(["pairing", "management", "control", "frames"]))
            throw new InvalidOperationException("此服务端不支持 AwesomeDive v1 所需的协议或能力。");
        return new(name, Wire.AwesomeDiveV1);
    }

    private static HashSet<string> Tokens(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is < 1 or > 32) throw Wire.Invalid();
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String) throw Wire.Invalid();
            var text = entry.GetString()!;
            if (text.Length is < 1 or > 64 ||
                !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || !values.Add(text))
                throw Wire.Invalid();
        }
        return values;
    }
}
