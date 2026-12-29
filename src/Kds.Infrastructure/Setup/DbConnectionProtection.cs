namespace Kds.Infrastructure.Setup;

using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// 数据库连接密码的 DPAPI <b>LocalMachine</b> 加密/解密（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §10.3）。
/// </summary>
/// <remarks>
/// <para>
/// 与屏端 <c>Kds.App.Core.DeviceKeyProtection</c>（CurrentUser 作用域）<b>是两套东西</b>，故意不复用：
/// 服务运行账号（<c>NT SERVICE\KdsMaster</c> / LocalSystem）与 <c>Kds.DbSetup.exe</c> 的管理员账号不同，
/// 必须用 <c>CRYPTPROTECT_LOCAL_MACHINE</c> 才能「同一台机器任何账号可解」；代价是<b>拷到别的机器解不开</b>。
/// </para>
/// <para>
/// 安全边界：LocalMachine DPAPI 只防「配置文件被拷走 / 被提交到 Git 后直接可用」，<b>不防本机高权限进程</b>；
/// 本机防线是文件 ACL（见 <see cref="ConnectionFileStore.ApplyAcl"/>，§10.4）。
/// </para>
/// <para>
/// 明文 = DB 登录密码（UTF-8）；输出 Blob → Base64 存入 <c>passwordProtected</c>；空密码 → <c>""</c>。
/// 非 Windows 平台：<see cref="Protect"/> 抛 <see cref="InvalidOperationException"/>，
/// <see cref="TryUnprotect"/> 返回 <see langword="false"/> + 错误原因（不抛）。
/// </para>
/// </remarks>
public static class DbConnectionProtection
{
    /// <summary>DPAPI 描述串（加密/解密诊断用，固定常量）。</summary>
    public const string Description = "Kds.DbConnection";

    /// <summary>固定 entropy 字节数（§10.3：16 字节常量，加密解密两侧同一值）。</summary>
    public const int EntropyLength = 16;

    private const int CryptProtectUiForbidden = 0x1;

    private const int CryptProtectLocalMachine = 0x4;

    private const int ProtectFlags = CryptProtectLocalMachine | CryptProtectUiForbidden;

    /// <summary>固定 entropy：<c>"Kds.DbConn.v1\0\0\0"</c> 的 UTF-8（恰好 16 字节）。</summary>
    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("Kds.DbConn.v1\0\0\0");

    /// <summary>加密侧实际使用的 flags（<c>LOCAL_MACHINE | UI_FORBIDDEN</c>），测试断言用。</summary>
    internal static int FlagsForTests => ProtectFlags;

    /// <summary>加密侧实际使用的 entropy（测试断言长度/固定值）。</summary>
    internal static byte[] EntropyForTests => EntropyBytes;

    /// <summary>DPAPI LocalMachine 加密明文并返回 Base64；<see langword="null"/> / 空串返回空串（空密码允许，§10.2）。</summary>
    /// <param name="plaintext">明文密码。</param>
    /// <returns>Base64 密文；空密码为 <c>""</c>。</returns>
    /// <exception cref="InvalidOperationException">非 Windows 平台，或 DPAPI 加密失败（带 Win32 错误码）。</exception>
    public static string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("数据库连接密码加密仅支持 Windows（DPAPI LocalMachine 不可用）");
        }

        var inputBytes = Encoding.UTF8.GetBytes(plaintext);
        var inputPtr = Marshal.AllocHGlobal(inputBytes.Length);
        var entropyPtr = Marshal.AllocHGlobal(EntropyBytes.Length);
        try
        {
            Marshal.Copy(inputBytes, 0, inputPtr, inputBytes.Length);
            Marshal.Copy(EntropyBytes, 0, entropyPtr, EntropyBytes.Length);
            var inputBlob = new DataBlob { Size = inputBytes.Length, Data = inputPtr };
            var entropyBlob = new DataBlob { Size = EntropyBytes.Length, Data = entropyPtr };

            if (!CryptProtectData(
                    ref inputBlob,
                    Description,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    ProtectFlags,
                    out var outputBlob))
            {
                throw new InvalidOperationException($"数据库连接密码加密失败（Win32 错误 {Marshal.GetLastWin32Error()}）");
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
            Marshal.FreeHGlobal(entropyPtr);
        }
    }

    /// <summary>
    /// DPAPI LocalMachine 解密；<see langword="null"/> / 空白输入视为「未配置密码」返回 <see langword="true"/> + 空串；
    /// 非法 Base64 / 换机 / 被篡改 → 返回 <see langword="false"/>（不抛），<paramref name="error"/> 带 Win32 错误码 + 人话。
    /// </summary>
    /// <param name="protectedBase64"><c>passwordProtected</c> 字段原值。</param>
    /// <param name="plaintext">解密出的明文（失败时为空串）。</param>
    /// <param name="error">失败原因（成功为 <see langword="null"/>）。</param>
    public static bool TryUnprotect(string? protectedBase64, out string plaintext, out string? error)
    {
        plaintext = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            error = "非 Windows 平台不支持 DPAPI 解密";
            return false;
        }

        byte[] inputBytes;
        try
        {
            inputBytes = Convert.FromBase64String(protectedBase64.Trim());
        }
        catch (FormatException)
        {
            error = "passwordProtected 不是合法 Base64";
            return false;
        }

        if (inputBytes.Length == 0)
        {
            return true;
        }

        var inputPtr = Marshal.AllocHGlobal(inputBytes.Length);
        var entropyPtr = Marshal.AllocHGlobal(EntropyBytes.Length);
        try
        {
            Marshal.Copy(inputBytes, 0, inputPtr, inputBytes.Length);
            Marshal.Copy(EntropyBytes, 0, entropyPtr, EntropyBytes.Length);
            var inputBlob = new DataBlob { Size = inputBytes.Length, Data = inputPtr };
            var entropyBlob = new DataBlob { Size = EntropyBytes.Length, Data = entropyPtr };

            // 解密侧只传 UI_FORBIDDEN（LOCAL_MACHINE 是加密作用域标志，CryptUnprotectData 不认它）
            if (!CryptUnprotectData(
                    ref inputBlob,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out var outputBlob))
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
            Marshal.FreeHGlobal(entropyPtr);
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
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
