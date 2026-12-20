using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Pogo.WindowsClient;

// The inventory is observation data, never a source of target references.
// Enumerate on explicit leases only and never share a result between frames.
internal sealed class DesktopInventory : IDisposable
{
    internal sealed record Window(ScreenWindow Owner,bool Minimized);
    internal sealed record Tab(string Name,bool Selected);
    internal sealed record Group(Window Window,Tab[] Tabs,bool NoTabs=false);
    internal sealed record Sample(List<Group> Groups,bool Complete);

    private readonly string scope;
    private readonly CancellationTokenSource lifetime;
    private readonly Thread? worker;
    private Sample? result;
    private static int busy;

    internal DesktopInventory(string scope,DesktopLocation source,CancellationToken ct)
    {
        this.scope=scope;
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(800);
        if (ct.IsCancellationRequested || Interlocked.CompareExchange(ref busy,1,0)!=0) return;
        var token=lifetime.Token;
        worker=new Thread(()=>
        {
            try { result=DesktopInventorySource.Read(scope,source,token); }
            catch { /* Unavailable Shell or UIA is not proof of an empty desktop. */ }
            finally { Interlocked.Exchange(ref busy,0); }
        }) { IsBackground=true, Name="Dive view inventory" };
        if (OperatingSystem.IsWindows()) worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private const int Limit=48;
    private static readonly Regex Private=new(
        @"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\\/@…]|\.\.\.|[a-z0-9_-]{28}|[0-9]{8}|secret|token|api.?key|passcode|credential|登录|令牌|密钥|验证码",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    internal static bool Safe(string? name) =>
        name is { Length: >0 and <=96 } && name.Trim()==name && name.EnumerateRunes().Count()<=48 &&
        !ScreenWindow.SensitiveLabel(name) && !Private.IsMatch(name) &&
        (Environment.UserName.Length==0 || !name.Contains(Environment.UserName,StringComparison.OrdinalIgnoreCase));

    // Use a single verified Shell view when the host has no tab strip.
    // With tabs the selected page must agree with the registered view. Some
    // hosts register every tab; others register only the active one.
    internal static Tab[]? Reconcile(IReadOnlyList<string> names,Tab[]? tabs)
    {
        if (names.Count==0 || names.Any(n=>!Safe(n)) || tabs==null) return null;
        if (tabs.Length==0) return names.Count==1 ? [new(names[0],true)] : null;
        if (tabs.Length==1 && names.Count==1 && tabs[0].Name==names[0]) return [new(names[0],true)];
        if (tabs.Count(t=>t.Selected)!=1 || tabs.Any(t=>!Safe(t.Name))) return null;
        if (names.Count==1) return tabs.Any(t=>t.Selected && t.Name==names[0]) ? tabs : null;
        return names.Order(StringComparer.Ordinal).SequenceEqual(tabs.Select(t=>t.Name).Order(StringComparer.Ordinal))
            ? tabs : null;
    }

    internal static List<DesktopNode> Project(string scope,Sample? sample,int budget)
    {
        List<DesktopNode> rows=[];
        if (budget<1) return rows;
        bool complete=sample?.Complete==true;
        int groups=0;
        foreach (var group in sample?.Groups ?? [])
        {
            var tabs=group.Tabs;
            bool noTabs=scope=="tabs" && group.NoTabs;
            if (tabs.Length<1 || tabs.Any(t=>!Safe(t.Name)) ||
                tabs.Count(t=>t.Selected)!=(noTabs?0:1) || noTabs && tabs.Length!=1 ||
                tabs.Length>Math.Min(Limit,budget-1)-rows.Count)
            {
                complete=false;
                continue;
            }
            groups++;
            for (int i=0;i<tabs.Length;i++)
            {
                var tab=tabs[i];
                string text=FormattableString.Invariant($"{groups}:{(noTabs?0:i+1)}:{(group.Window.Minimized?1:0)}:{(tab.Selected?1:0)}:{tab.Name}");
                rows.Add(new(FormattableString.Invariant($"inventory_{rows.Count+1}"),"Text",text,[]));
            }
        }
        string status=complete?"complete":"partial";
        rows.Insert(0,new("inventory","Text",FormattableString.Invariant($"{scope}:{status}:{groups}:{rows.Count}"),[]));
        return rows;
    }

    internal List<DesktopNode> Finish(int budget,CancellationToken ct)
    {
        while (worker!=null && !lifetime.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            if (worker.Join(20)) return Project(scope,result,budget);
        }
        ct.ThrowIfCancellationRequested();
        return Project(scope,null,budget);
    }
}
