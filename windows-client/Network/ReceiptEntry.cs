using System;
using System.Text.Json.Serialization;

namespace Pogo.WindowsClient;

// Only these two fields may reach the local review panel. Never show the
// operation digest, input, window title, control label or other device data.
internal sealed record PendingReceipt(string ActionId, string Status)
{
    public string Label => Status == "dispatched" ? "已派发 · dispatched" : "结果未知 · unknown";
}

internal sealed record ReceiptEntry(string Digest, string Status, string? Evidence,
    string? PriorStatus = null, DateTimeOffset? ReviewedAtUtc = null, string? Run = null)
{
    [JsonIgnore]
    public bool NeedsReview => Status is "dispatched" or "unknown";

    // Legacy connections keep their device-wide barrier. On a v9
    // connection an uncertain operation fences its own run only. A v8
    // receipt has no run tag locally, but its gateway ledger has one.
    internal bool Blocks(string? run) => NeedsReview && (run == null || Run == run);

    internal ReceiptEntry ConfirmedByOperator(string expected)
    {
        if (!NeedsReview || expected != Status || ReviewedAtUtc != null) throw Wire.Invalid();
        return this with
        {
            PriorStatus = Status,
            ReviewedAtUtc = DateTimeOffset.UtcNow,
            Status = "verified",
            Evidence = "fresh_observation"
        };
    }
}
