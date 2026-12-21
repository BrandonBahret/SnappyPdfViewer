using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Encrypts saved API keys with the Windows Data Protection API (current-user scope), so
/// state.json never contains plaintext credentials.
/// </summary>
internal static class DpapiProtector
{
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(plaintext);
        IntPtr inputPtr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, inputPtr, bytes.Length);
            var input = new DataBlob { Size = bytes.Length, Data = inputPtr };
            if (!CryptProtectData(ref input, "SnappyPdfViewer API key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return Convert.ToBase64String(result);
            }
            finally
            {
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPtr);
        }
    }

    public static string Unprotect(string? protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText)) return string.Empty;
        try
        {
            byte[] bytes = Convert.FromBase64String(protectedText);
            if (bytes.Length == 0) return string.Empty;
            IntPtr inputPtr = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, inputPtr, bytes.Length);
                var input = new DataBlob { Size = bytes.Length, Data = inputPtr };
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        CryptProtectUiForbidden, out var output))
                    return string.Empty;
                try
                {
                    byte[] result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return Encoding.UTF8.GetString(result);
                }
                finally
                {
                    if (output.Data != IntPtr.Zero) LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inputPtr);
            }
        }
        catch
        {
            return string.Empty;
        }
    }
}
