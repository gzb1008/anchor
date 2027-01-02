using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Anchor.Core;

/// <summary>
/// Protects stored secrets (the AI API key and per-browser pairing secrets) with the Windows
/// current-user DPAPI. The stored value is "dpapi:v1:" followed by base64; in-memory callers
/// receive the plain value. A fixed application entropy is mixed in so another program cannot
/// decrypt the file with a bare CryptUnprotectData call.
/// </summary>
public static class DpapiSecretProtector
{
    public const string Prefix = "dpapi:v1:";
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Anchor.ApiKey.v1");

    public static bool IsProtected(string? value)
        => !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        var bytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            var protectedBytes = Transform(bytes, protect: true);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static string Unprotect(string protectedValue)
    {
        if (!IsProtected(protectedValue))
            throw new CryptographicException("The stored API key is not in DPAPI format.");
        var encoded = protectedValue[Prefix.Length..];
        byte[] protectedBytes;
        try { protectedBytes = Convert.FromBase64String(encoded); }
        catch (FormatException ex) { throw new CryptographicException("The stored API key is not valid base64.", ex); }
        byte[] plainBytes;
        try { plainBytes = Transform(protectedBytes, protect: false); }
        finally { CryptographicOperations.ZeroMemory(protectedBytes); }
        try
        {
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI is only available on Windows.");
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        DATA_BLOB output = default;
        try
        {
            var inBlob = new DATA_BLOB
            {
                cbData = input.Length,
                pbData = inHandle.AddrOfPinnedObject(),
            };
            var entropyBlob = new DATA_BLOB
            {
                cbData = Entropy.Length,
                pbData = entropyHandle.AddrOfPinnedObject(),
            };
            bool ok;
            if (protect)
            {
                ok = CryptProtectData(ref inBlob, "Anchor AI API key", ref entropyBlob,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            }
            else
            {
                ok = CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            }
            if (!ok)
            {
                var error = Marshal.GetLastWin32Error();
                throw new CryptographicException($"Windows DPAPI {(protect ? "encryption" : "decryption")} failed (error {error}).");
            }
            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            entropyHandle.Free();
            inHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn, string? szDataDescr, ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
