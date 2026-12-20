using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Pogo.WindowsClient;

// Private keys stay in the per-user CNG provider. DPAPI seals the enrollment,
// maximum fence and action receipts as one atomic, user-bound record.
internal sealed class NodeIdentity : IDisposable
{
    // Existing DPAPI records predate discovery and reconnect as legacy
    // without contacting a new endpoint or changing the device identity.
    internal sealed record Enrollment(string Server, string Pin, string Device, string Principal,
        string KeyName, byte[] Certificate, byte[] DigestKey, string? Name = null, string Subprotocol = Wire.Version);
    private sealed class State(Enrollment enrollment)
    {
        public Enrollment Enrollment { get; init; } = enrollment;
        public long Fence { get; set; }
        public Dictionary<string, ReceiptEntry> Receipts { get; init; } = new();
    }

    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pogo", "ComputerUse");
    private static readonly string PathName = Path.Combine(DirectoryPath, "identity.bin");
    private readonly State state;
    private readonly CngKey key;
    private readonly object sync = new();
    private bool failed, disposed, connected;
    public string Device => state.Enrollment.Device;
    public string? Name => state.Enrollment.Name;
    public string Fingerprint { get; }
    public string Principal => state.Enrollment.Principal;
    public string Server => state.Enrollment.Server;
    public string Pin => state.Enrollment.Pin;
    public string Subprotocol { get; }
    public bool SelfTest { get; }
    public X509Certificate2 Certificate { get; }

    private NodeIdentity(State s, CngKey k, bool test)
    {
        state = s;
        Subprotocol = Wire.CheckedSubprotocol(s.Enrollment.Subprotocol);
        key = k;
        SelfTest = test;
        using var signer = new ECDsaCng(key);
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()));
        using var leaf = X509CertificateLoader.LoadCertificate(state.Enrollment.Certificate);
        if (leaf.NotAfter.ToUniversalTime() <= DateTime.UtcNow || leaf.NotBefore.ToUniversalTime() > DateTime.UtcNow)
            throw new CryptographicException("设备证书已过期或尚未生效。");
        Certificate = leaf.CopyWithPrivateKey(signer);
    }

    internal static NodeIdentity Create(Enrollment enrollment, CngKey key, bool selfTest)
    {
        var node = new NodeIdentity(new State(enrollment), key, selfTest);
        try { node.Save(first: true); return node; }
        catch { node.Certificate.Dispose(); throw; }
    }

    private static State Read()
    {
        byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(PathName), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<State>(clear, Wire.Json) ?? throw Wire.Invalid(); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public static NodeIdentity? Load(bool selfTest = false)
    {
        if (selfTest || !File.Exists(PathName)) return null;
        var state = Read();
        var k = CngKey.Open(state.Enrollment.KeyName);
        try { return new NodeIdentity(state, k, false); }
        catch { k.Dispose(); throw; }
    }

    public static void Forget(bool selfTest = false)
    {
        if (selfTest || !File.Exists(PathName)) return;
        var name = Read().Enrollment.KeyName;
        if (!name.StartsWith(Pairing.KeyPrefix, StringComparison.Ordinal)) throw Wire.Invalid();
        if (CngKey.Exists(name))
        {
            using var k = CngKey.Open(name);
            k.Delete();
        }
        File.Delete(PathName);
    }

    private void Save(bool first = false)
    {
        if (failed || disposed) throw Wire.Invalid();
        if (SelfTest) return;
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(state, Wire.Json);
        string tmp = PathName + "." + Wire.Id();
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var blob = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                f.Write(blob);
                f.Flush(true);
            }
            File.Move(tmp, PathName, overwrite: !first);
        }
        catch { failed = true; throw; }
        finally { CryptographicOperations.ZeroMemory(data); File.Delete(tmp); }
    }

    // ManagementClient drains the old executor before another channel can
    // obtain a fence. A null run selects the legacy device-wide barrier.
    private string? connectedRun;
    public bool Reserve(long fence, bool writable, string? run)
    {
        lock (sync)
        {
            if (fence <= state.Fence || failed || disposed) return false;
            state.Fence = fence;
            connectedRun = run;
            Save();
            return !writable || !Blocked();
        }
    }

    private bool Blocked() => state.Receipts.Count >= 4096 || state.Receipts.Values.Any(x => x.Blocks(connectedRun));

    internal void BeginConnection()
    {
        lock (sync)
        {
            if (connected || failed || disposed) throw Wire.Invalid();
            connected = true;
        }
    }

    internal void EndConnection()
    {
        lock (sync) connected = false;
    }

    internal PendingReceipt[] Pending()
    {
        lock (sync)
        {
            if (SelfTest || failed || disposed) return [];
            return state.Receipts.Where(p => p.Value.NeedsReview)
                .Select(p => new PendingReceipt(p.Key, p.Value.Status)).ToArray();
        }
    }

    // Invoked solely by the interactive window after an explicit, per-action
    // confirmation. A pending write starts as unknown too, so review is barred
    // until the connection and all its workers have drained.
    internal void ConfirmLocally(PendingReceipt pending)
    {
        lock (sync)
        {
            if (SelfTest || connected || failed || disposed ||
                !state.Receipts.TryGetValue(pending.ActionId, out var entry)) throw Wire.Invalid();
            state.Receipts[pending.ActionId] = entry.ConfirmedByOperator(pending.Status);
            try { Save(); }
            catch
            {
                state.Receipts[pending.ActionId] = entry;
                failed = true;
                throw;
            }
        }
    }

    private string Digest(object intent)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(intent, Wire.Json);
        try { return Convert.ToHexStringLower(HMACSHA256.HashData(state.Enrollment.DigestKey, data)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public ActionOutcome? Receipt(string id, object? intent = null)
    {
        lock (sync)
        {
            if (!state.Receipts.TryGetValue(id, out var item)) return null;
            if (intent != null && item.Digest != Digest(intent)) throw Wire.Invalid();
            return failed ? new("unknown") : new(item.Status, item.Evidence);
        }
    }

    // A crash between durable admission and the final receipt must leave
    // unknown. Never evict an unconfirmed action to admit another write.
    public void Begin(string id, object intent)
    {
        lock (sync)
        {
            if (Blocked()) throw Wire.Invalid();
            state.Receipts.Add(id, new(Digest(intent), "unknown", null, Run: connectedRun));
            Save();
        }
    }

    public void Finish(string id, ActionOutcome result)
    {
        lock (sync)
        {
            state.Receipts[id] = state.Receipts[id] with { Status = result.Status, Evidence = result.Evidence };
            Save();
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            Certificate.Dispose();
            CryptographicOperations.ZeroMemory(state.Enrollment.DigestKey);
            try { if (SelfTest) key.Delete(); }
            finally { key.Dispose(); }
        }
    }
}
