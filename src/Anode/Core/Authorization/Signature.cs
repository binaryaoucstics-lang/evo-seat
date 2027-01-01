using System.Runtime.InteropServices;
using System.Text;

namespace Anode.Core.Authorization;

/// <summary>Ask Windows to validate the signed file, then read the actual signer
/// from that same trust decision. No certificate selection UI or detached sidecar.</summary>
internal static class Signature
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoW
    {
        public uint Size;
        public nint Path, File, KnownSubject;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public nint Policy, Client;
        public uint UserInterface, Revocation, Choice;
        public nint Info;
        public uint StateAction;
        public nint State, Url;
        public uint Flags, Context;
        public nint SignatureSettings;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CertPrefix { public uint Size; public nint Context; }

    internal static unsafe string Verify(string path, nint file)
    {
        var policy=new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
        fixed(char* name=path)
        {
            var info=new FileInfoW { Size=(uint)sizeof(FileInfoW),Path=(nint)name,File=file };
            // WTD_UI_NONE, WTD_REVOKE_WHOLECHAIN, WTD_CHOICE_FILE, WTD_STATEACTION_VERIFY.
            // Exclude the root from revocation checks. Disable MD2/MD4 and do not fetch URLs
            // from a file supplied by a client. An unavailable trust decision fails closed.
            var trust=new TrustData { Size=(uint)sizeof(TrustData),UserInterface=2,Revocation=1,Choice=1,
                Info=(nint)(&info),StateAction=1,Flags=0x80|0x1000|0x2000 };
            try
            {
                int code=WinVerifyTrust(-1,ref policy,ref trust);
                if(code!=0 || trust.State==0)throw new InvalidDataException($"Windows could not verify the file signature (0x{code:X8}).");
                var data=WTHelperProvDataFromStateData(trust.State);
                var signer=data==0 ? 0 : WTHelperGetProvSignerFromChain(data,0,false,0);
                var cert=signer==0 ? 0 : WTHelperGetProvCertFromChain(signer,0);
                if(cert!=0)
                {
                    var c=Marshal.PtrToStructure<CertPrefix>(cert);
                    var text=new StringBuilder(257);
                    if(c.Size>=sizeof(CertPrefix) && c.Context!=0 &&
                        CertGetNameStringW(c.Context,4,0,0,text,text.Capacity)>1 && AdminPlan.Clean(text.ToString(),256))
                        return text.ToString();
                }
                throw new InvalidDataException("The verified publisher could not be identified.");
            }
            finally
            {
                trust.StateAction=2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(-1,ref policy,ref trust);
            }
        }
    }

    [DllImport("wintrust.dll", ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(nint window,ref Guid policy,ref TrustData data);
    [DllImport("wintrust.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperGetProvSignerFromChain(nint data,uint index,bool counter,uint counterIndex);
    [DllImport("wintrust.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer,uint index);
    [DllImport("crypt32.dll",ExactSpelling=true,CharSet=CharSet.Unicode),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CertGetNameStringW(nint cert,uint type,uint flags,nint parameter,StringBuilder buffer,int size);
}
