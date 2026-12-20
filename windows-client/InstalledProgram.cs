using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Pogo.WindowsClient;

// Native checks for installed applications. Never call IShellLink.Resolve,
// execute the link, load its icon, or use a shortcut-supplied working directory.
internal static class InstalledProgram
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, nint findData, uint flags);
    }

    internal static bool DirectLink(ReadOnlySpan<byte> header)
    {
        // MS-SHLLINK ShellLinkHeader. Require local LinkInfo. In particular
        // reject HasArguments, RunAsUser, installer, environment, UNC, shim
        // and link-to-link flags before letting the shell read the raw path.
        const uint linkInfo=2, args=0x20, noInfo=0x100, expand=0x200, darwin=0x1000,
            runAs=0x2000, unc=0x10000, shim=0x20000, chained=0x800000, preferEnvironment=0x2000000;
        if (header.Length<76 || BinaryPrimitives.ReadUInt32LittleEndian(header)!=76 ||
            new Guid(header.Slice(4,16))!=typeof(ShellLink).GUID) return false;
        uint flags=BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
        return (flags & (linkInfo|args|noInfo|expand|darwin|runAs|unc|shim|chained|preferEnvironment))==linkInfo;
    }

    internal static string? Shortcut(string link)
    {
        if (!Local(link)) return null;
        using var file=new FileStream(link,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (file.Length is <76 or >1024*1024) return null;
        Span<byte> header=stackalloc byte[76];
        file.ReadExactly(header);
        if (!DirectLink(header)) return null;
        var shell=new ShellLink();
        try
        {
            ((IPersistFile)shell).Load(link,0); // STGM_READ
            var target=new StringBuilder(1024);
            return ((IShellLinkW)shell).GetPath(target,target.Capacity,0,4 /* SLGP_RAWPATH */)==0
                ? target.ToString() : null;
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    // Check from the volume down, so a directory junction is rejected before
    // querying anything below it, including a potential network target.
    internal static bool Local(string path)
    {
        if (path.Length<4 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\' ||
            !path.Equals(Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(path[..3]).DriveType!=DriveType.Fixed) return false;
        for (int i=3; i<=path.Length; i++)
            if ((i==path.Length || path[i]=='\\') &&
                (File.GetAttributes(path[..i]) & FileAttributes.ReparsePoint)!=0) return false;
        return true;
    }

    // BY_HANDLE_FILE_INFORMATION has DWORD alignment (including FILETIME).
    [StructLayout(LayoutKind.Sequential, Pack=4)]
    internal struct FileInfo
    {
        internal uint Attributes;
        internal long Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links;
        internal ulong Index;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, int length, uint flags);

    internal readonly record struct Identity(uint Volume, ulong Index, long Modified, long Length);
    internal static Identity? Identify(FileStream file)
    {
        var path=new StringBuilder(1024);
        uint size=GetFinalPathNameByHandle(file.SafeFileHandle,path,path.Capacity,0);
        if (size==0 || size>=path.Capacity ||
            !path.ToString().Equals(@"\\?\"+file.Name,StringComparison.OrdinalIgnoreCase) ||
            !GetFileInformationByHandle(file.SafeFileHandle,out var info)) return null;
        return new(info.Volume,info.Index,info.Written,file.Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TrustFile
    {
        internal uint Size;
        internal nint Path, Handle, Subject;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct TrustData
    {
        internal uint Size;
        internal nint Policy, Sip;
        internal uint UI, Revocation, Choice;
        internal nint File;
        internal uint Action;
        internal nint State, Url;
        internal uint Flags, Context;
        internal nint Signature;
    }
    [DllImport("wintrust.dll", ExactSpelling=true)]
    private static extern int WinVerifyTrust(nint hwnd, in Guid action, ref TrustData data);

    // WinVerifyTrust validates the signed image and publisher chain. Do not
    // open dialogs or fetch certificates over the network during discovery.
    internal static bool Signed(FileStream file)
    {
        var action=new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // GENERIC_VERIFY_V2
        var data=new TrustData {
            Size=(uint)Marshal.SizeOf<TrustData>(), UI=2, Choice=1, // UI_NONE, CHOICE_FILE
            Flags=0x1000 | 0x8 | 0x2000 // cache only, machine certificates, disable MD2/MD4
        };
        var info=new TrustFile {Size=(uint)Marshal.SizeOf<TrustFile>(), Handle=file.SafeFileHandle.DangerousGetHandle()};
        try
        {
            info.Path=Marshal.StringToCoTaskMemUni(file.Name);
            data.File=Marshal.AllocHGlobal((int)info.Size);
            Marshal.StructureToPtr(info,data.File,false);
            return WinVerifyTrust(-1,in action,ref data)==0;
        }
        finally
        {
            Marshal.FreeHGlobal(data.File);
            Marshal.FreeCoTaskMem(info.Path);
            GC.KeepAlive(file);
        }
    }
}
