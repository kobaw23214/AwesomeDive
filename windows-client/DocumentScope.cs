using System.Collections.Generic;

namespace Pogo.WindowsClient;

// Per grant. The worker serializes operations. Only an edit verified under
// this grant can unlock one save on the very same document. No retries on
// uncertain results and no subsequent edits after saving.
internal sealed class DocumentScope
{
    // The foreground document adapters synthesize field labels (e.g. A2),
    // never the value. A tree-only grant may see these labels, but must
    // not create action bindings or expose unchecked manual controls.
    internal static bool ShowLabel(bool authorized, bool foreground, bool writable, string? op)
        => authorized || (foreground && !writable && op == "set_value");

    // Roles exported to the model must carry adapter provenance. Local
    // UIA binding and confirmation still use the original Edit/Button role.
    internal static string ExportRole(bool excel, bool document, string role, string? op) =>
        (excel, document, role, op) switch
        {
            (true, true, "Edit", "set_value") => "ExcelCell",
            (true, true, "Button", "invoke") => "ExcelSave",
            _ => role
        };

    private readonly HashSet<string> edited = new();
    private string? document;
    private bool finished;

    internal bool Allows(string identity, string key, string? op) =>
        !finished && identity.Length > 0 && key.Length > 0 &&
        (document == null || document == identity) && op switch
        {
            "set_value" => !edited.Contains(key),
            "invoke" => edited.Count > 0,
            _ => false
        };

    internal void Record(string identity, string key, string op, string status)
    {
        if (status != "verified" || !Allows(identity, key, op) || op == "invoke")
        {
            finished = true;
            return;
        }
        document = identity;
        edited.Add(key);
    }
}
