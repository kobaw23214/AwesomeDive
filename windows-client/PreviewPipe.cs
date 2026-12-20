using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Pogo.WindowsClient;

// DXGI allows only one duplication per process and output. The isolated
// sensor receives only a one-byte quality selector, never credentials, a
// WebSocket, a lease or an input channel. Neither pipe has a public name.
internal sealed class PreviewPipe : IPreviewFrames
{
    private readonly AnonymousPipeServerStream commands;
    private readonly AnonymousPipeServerStream frames;
    private readonly SafeProcessHandle child;
    private readonly CancellationTokenRegistration stop;
    private readonly Func<bool> allowed;
    private readonly Action closed;
    private readonly byte[] jpeg=new byte[PreviewOptions.MaxBytes];
    public bool Authorized=>allowed();

    internal PreviewPipe(Func<bool> allowed,Action closed,CancellationToken ct)
    {
        this.allowed=allowed;
        this.closed=closed;
        commands=new(PipeDirection.Out,HandleInheritability.Inheritable);
        try
        {
            frames=new(PipeDirection.In,HandleInheritability.Inheritable);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!allowed()) throw new InvalidOperationException();
                child=Start(commands.ClientSafePipeHandle,frames.ClientSafePipeHandle);
                commands.DisposeLocalCopyOfClientHandle();
                frames.DisposeLocalCopyOfClientHandle();
                stop=ct.Register(Terminate);
            }
            catch { frames.Dispose(); throw; }
        }
        catch { commands.Dispose(); throw; }
    }

    public ReadOnlyMemory<byte> Capture(PreviewOptions options)
    {
        if (!Authorized) throw new InvalidOperationException();
        using var limit=new CancellationTokenSource(3500);
        using var abort=limit.Token.Register(Terminate);
        commands.WriteByte((byte)(options.Quality switch {45=>1,68=>2,85=>3,_=>throw Wire.Invalid()}));
        Span<byte> prefix=stackalloc byte[4];
        frames.ReadExactly(prefix);
        int length=BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <4 or >PreviewOptions.MaxBytes) throw Wire.Invalid();
        frames.ReadExactly(jpeg.AsSpan(0,length));
        limit.Token.ThrowIfCancellationRequested();
        return jpeg.AsMemory(0,length);
    }

    private void Terminate()=>TerminateProcess(child,1);
    public void Dispose()
    {
        stop.Dispose();
        try
        {
            commands.Dispose();
            frames.Dispose();
            if (WaitForSingleObject(child,250)!=0) Terminate();
            child.Dispose();
            Array.Clear(jpeg);
        }
        finally { closed(); }
    }

    // Neither a console invocation nor redirecting the executable from a
    // different program is a preview admission. Both endpoints must belong
    // to one active copy of this same worker on the current desktop.
    internal static int Child()
    {
        try
        {
            if (!GetNamedPipeClientProcessId(GetStdHandle(-10),out int writer) ||
                !GetNamedPipeServerProcessId(GetStdHandle(-11),out int reader) ||
                writer!=reader || writer<=0 || writer==Environment.ProcessId) return 2;
            using var parent=Process.GetProcessById(writer);
            if (parent.SessionId!=Native.SessionId || Environment.ProcessPath is not { } path ||
                !path.Equals(parent.MainModule?.FileName,StringComparison.OrdinalIgnoreCase)) return 2;
            using var input=Console.OpenStandardInput();
            using var output=Console.OpenStandardOutput();
            bool Allowed()=>!parent.HasExited && Native.Interactive();
            if (!Allowed()) return 1;
            using var sampler=new DesktopPreview(Allowed,()=>{});
            Span<byte> prefix=stackalloc byte[4];
            while (input.ReadByte() is int quality && quality!=-1)
            {
                var jpeg=sampler.Capture(PreviewOptions.Preset(1,quality));
                if (!Allowed()) return 1;
                BinaryPrimitives.WriteInt32LittleEndian(prefix,jpeg.Length);
                output.Write(prefix);
                output.Write(jpeg.Span);
                output.Flush();
            }
            return 0;
        }
        catch { return 1; }
    }

    // Allow-list only the two child handles. In particular, the management
    // worker's own Wails command and receipt pipes must not be inherited.
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public nint Reserved,Desktop,Title;
        public uint X,Y,W,H,Columns,Rows,Fill,Flags;
        public ushort Show,ReservedSize;
        public nint ReservedBytes,Input,Output,Error,Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Created { public nint Process,Thread; public uint Pid,Tid; }
    [DllImport("kernel32.dll")] private static extern bool InitializeProcThreadAttributeList(nint list,int count,int flags,ref nuint bytes);
    [DllImport("kernel32.dll")] private static extern bool UpdateProcThreadAttribute(nint list,int flags,nuint attribute,nint value,nuint bytes,nint prior,nint size);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern bool CreateProcess(string exe,StringBuilder args,nint process,nint thread,bool inherit,
        uint flags,nint environment,string? directory,ref Startup startup,out Created created);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle handle,uint code);
    [DllImport("kernel32.dll")] private static extern int WaitForSingleObject(SafeProcessHandle handle,int timeout);
    [DllImport("kernel32.dll")] private static extern nint GetStdHandle(int kind);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(nint pipe,out int pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(nint pipe,out int pid);

    private static SafeProcessHandle Start(SafePipeHandle input,SafePipeHandle output)
    {
        const uint extended=0x80000,noWindow=0x8000000,useStdHandles=0x100;
        const nuint handleList=0x20002;
        string exe=Environment.ProcessPath??throw new InvalidOperationException();
        nuint size=0;
        InitializeProcThreadAttributeList(0,1,0,ref size);
        if (size==0 || size>65536) throw new InvalidOperationException();
        var list=Marshal.AllocHGlobal((int)size);
        bool initialized=false;
        var handles=GCHandle.Alloc(new nint[]{input.DangerousGetHandle(),output.DangerousGetHandle()},GCHandleType.Pinned);
        try
        {
            initialized=InitializeProcThreadAttributeList(list,1,0,ref size);
            if (!initialized || !UpdateProcThreadAttribute(list,0,handleList,handles.AddrOfPinnedObject(),
                (nuint)(2*IntPtr.Size),0,0)) throw new InvalidOperationException();
            Startup info=new(){Size=Marshal.SizeOf<Startup>(),Flags=useStdHandles,Input=input.DangerousGetHandle(),
                Output=output.DangerousGetHandle(),Error=output.DangerousGetHandle(),Attributes=list};
            if (!CreateProcess(exe,new StringBuilder("\""+exe+"\" --preview-pipe"),0,0,true,extended|noWindow,
                0,AppContext.BaseDirectory,ref info,out var pi)) throw new InvalidOperationException();
            CloseHandle(pi.Thread);
            return new SafeProcessHandle(pi.Process,true);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            handles.Free();
            Marshal.FreeHGlobal(list);
            GC.KeepAlive(input);
            GC.KeepAlive(output);
        }
    }
}
