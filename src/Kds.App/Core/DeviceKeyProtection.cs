using System.Runtime.InteropServices;
using System.Text;

namespace Kds.App.Core;

/// <summary>
/// DeviceKey 的 DPAPI CurrentUser 加密/解密（CryptProtectData / CryptUnprotectData，crypt32.dll）。
/// profile 中仅存 Base64 密文（DeviceKeyProtected）；解密失败按空处理并记壳日志，不崩（设计 §3.4）。
/// </summary>
public static class DeviceKeyProtection
{
    private const int CryptProtectUiForbidden = 0x1;

    /// <summary>DPAPI 加密明文并返回 Base64；空串返回空串。</summary>
    public static string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        var inputBytes = Encoding.UTF8.GetBytes(plaintext);
        var inputPtr = Marshal.AllocHGlobal(inputBytes.Length);
        try
        {
            Marshal.Copy(inputBytes, 0, inputPtr, inputBytes.Length);
            var inputBlob = new DataBlob { Size = inputBytes.Length, Data = inputPtr };
            if (!CryptProtectData(ref inputBlob, "Kds.App.DeviceKey", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outputBlob))
            {
                throw new InvalidOperationException($"DPAPI 加密失败（Win32 错误 {Marshal.GetLastWin32Error()}）");
            }

            try
            {
                var outputBytes = new byte[outputBlob.Size];
                Marshal.Copy(outputBlob.Data, outputBytes, 0, outputBlob.Size);
                return Convert.ToBase64String(outputBytes);
            }
            finally
            {
                LocalFree(outputBlob.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPtr);
        }
    }

    /// <summary>
    /// DPAPI 解密；空输入视为「未配置」返回 true + 空串；
    /// 密文非法或解密失败返回 false（调用方按空处理并记日志）。
    /// </summary>
    public static bool TryUnprotect(string? protectedBase64, out string plaintext, out string? error)
    {
        plaintext = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return true;
        }

        byte[] inputBytes;
        try
        {
            inputBytes = Convert.FromBase64String(protectedBase64.Trim());
        }
        catch (FormatException)
        {
            error = "DeviceKeyProtected 不是合法 Base64";
            return false;
        }

        if (inputBytes.Length == 0)
        {
            return true;
        }

        var inputPtr = Marshal.AllocHGlobal(inputBytes.Length);
        try
        {
            Marshal.Copy(inputBytes, 0, inputPtr, inputBytes.Length);
            var inputBlob = new DataBlob { Size = inputBytes.Length, Data = inputPtr };
            if (!CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outputBlob))
            {
                error = $"DPAPI 解密失败（Win32 错误 {Marshal.GetLastWin32Error()}）";
                return false;
            }

            try
            {
                if (outputBlob.Size <= 0)
                {
                    return true;
                }

                var outputBytes = new byte[outputBlob.Size];
                Marshal.Copy(outputBlob.Data, outputBytes, 0, outputBlob.Size);
                plaintext = Encoding.UTF8.GetString(outputBytes);
                return true;
            }
            finally
            {
                LocalFree(outputBlob.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
