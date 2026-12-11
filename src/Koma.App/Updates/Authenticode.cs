using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Koma.App.Updates;

/// <summary>La firma digital de un .exe: si Windows la acepta y quién firmó.</summary>
internal static class Authenticode
{
    /// <summary>¿Windows acepta la firma? (WinVerifyTrust, como el aviso de «Editor verificado»; sin consultar revocaciones).</summary>
    public static bool IsTrusted(string file)
    {
        var info = new FileInfoStruct { cbStruct = (uint)Marshal.SizeOf<FileInfoStruct>(), pcwszFilePath = file };
        var infoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<FileInfoStruct>());
        try
        {
            Marshal.StructureToPtr(info, infoPtr, false);
            var data = new TrustData
            {
                cbStruct = (uint)Marshal.SizeOf<TrustData>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = infoPtr,
                dwStateAction = 0, // WTD_STATEACTION_IGNORE
            };
            var action = GenericVerifyV2;
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data) == 0;
        }
        finally
        {
            Marshal.DestroyStructure<FileInfoStruct>(infoPtr);
            Marshal.FreeHGlobal(infoPtr);
        }
    }

    /// <summary>El sujeto del certificado que firmó el archivo (<c>CN=…</c>), o null si no está firmado.</summary>
    public static string? Signer(string file)
    {
        try
        {
#pragma warning disable SYSLIB0057 // X509CertificateLoader no lee la firma de un ejecutable
            using var cert = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            return cert.Subject;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInfoStruct
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);
}
