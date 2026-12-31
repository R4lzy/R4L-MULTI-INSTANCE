using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace R4L.MultiInstance.Core.Security;

/// <summary>
/// Encrypts account cookies with Windows DPAPI (CurrentUser scope).
/// Only the same Windows user on this machine can decrypt them; nothing is sent to a server.
/// </summary>
public static class CookieProtector
{
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("R4L.MultiInstance.cookie.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            throw new ArgumentException("Cookie is empty.", nameof(plainText));
        }

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        IntPtr inputPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        IntPtr outputPtr = IntPtr.Zero;
        try
        {
            inputPtr = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inputPtr, plainBytes.Length);
            entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);

            var input = new DataBlob { Size = plainBytes.Length, Data = inputPtr };
            var entropy = new DataBlob { Size = Entropy.Length, Data = entropyPtr };

            if (!CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
            {
                throw new CookieProtectionException(
                    "Windows could not encrypt the cookie.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            }

            outputPtr = output.Data;
            byte[] protectedBytes = new byte[output.Size];
            Marshal.Copy(output.Data, protectedBytes, 0, output.Size);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (entropyPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(entropyPtr);
            }

            if (outputPtr != IntPtr.Zero)
            {
                LocalFree(outputPtr);
            }
        }
    }

    public static string Unprotect(string protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            throw new CookieProtectionException("No saved cookie for this account.");
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(protectedBase64);
        }
        catch (FormatException ex)
        {
            throw new CookieProtectionException("The saved cookie is corrupted.", ex);
        }

        IntPtr inputPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        IntPtr outputPtr = IntPtr.Zero;
        try
        {
            inputPtr = Marshal.AllocHGlobal(protectedBytes.Length);
            Marshal.Copy(protectedBytes, 0, inputPtr, protectedBytes.Length);
            entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);

            var input = new DataBlob { Size = protectedBytes.Length, Data = inputPtr };
            var entropy = new DataBlob { Size = Entropy.Length, Data = entropyPtr };

            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
            {
                throw new CookieProtectionException(
                    "Windows could not decrypt the saved cookie. It was most likely saved under a different Windows user or PC.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            }

            outputPtr = output.Data;
            byte[] plainBytes = new byte[output.Size];
            Marshal.Copy(output.Data, plainBytes, 0, output.Size);
            try
            {
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (entropyPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(entropyPtr);
            }

            if (outputPtr != IntPtr.Zero)
            {
                LocalFree(outputPtr);
            }
        }
    }
}
