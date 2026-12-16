using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Kds.App.Core;

/// <summary>
/// 当前用户 Startup 文件夹快捷方式（设计 §3.7）：
/// <c>%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\KDS 作业屏 - &lt;profile&gt;.lnk</c>，
/// 通过 IShellLinkW + IPersistFile COM 创建，不用 .bat/.cmd。
/// </summary>
public static class StartupShortcut
{
    /// <summary>Startup 文件夹路径。</summary>
    public static string ShortcutDirectory => Environment.GetFolderPath(Environment.SpecialFolder.Startup);

    /// <summary>指定 profile 的快捷方式完整路径。</summary>
    public static string GetShortcutPath(string profile) =>
        Path.Combine(ShortcutDirectory, $"KDS 作业屏 - {profile}.lnk");

    /// <summary>创建或更新快捷方式：目标 = Kds.App.exe，参数 = <c>--mode screen --profile &lt;profile&gt;</c>。</summary>
    public static void CreateOrUpdate(string profile, string exePath)
    {
        var nameError = ProfileRules.ValidateName(profile);
        if (nameError is not null)
        {
            throw new ArgumentException(nameError, nameof(profile));
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("exe 路径为空", nameof(exePath));
        }

        var shortcutPath = GetShortcutPath(profile);
        Directory.CreateDirectory(ShortcutDirectory);

        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(exePath);
            link.SetArguments($"--mode screen --profile {profile}");
            link.SetWorkingDirectory(Path.GetDirectoryName(exePath) ?? string.Empty);
            link.SetDescription($"KDS 作业屏 - {profile}");
            link.SetIconLocation(exePath, 0);
            ((IPersistFile)link).Save(shortcutPath, true);
        }
        finally
        {
            Marshal.ReleaseComObject(link);
        }
    }

    /// <summary>删除指定 profile 的 Startup 快捷方式（不存在则无操作）。</summary>
    public static void Delete(string profile)
    {
        var path = GetShortcutPath(profile);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>快捷方式是否存在。</summary>
    public static bool Exists(string profile) => File.Exists(GetShortcutPath(profile));

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);

        void GetIDList(out IntPtr ppidl);

        void SetIDList(IntPtr pidl);

        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);

        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);

        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);

        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);

        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);

        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);

        void GetHotkey(out short pwHotkey);

        void SetHotkey(short wHotkey);

        void GetShowCmd(out int piShowCmd);

        void SetShowCmd(int iShowCmd);

        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);

        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);

        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);

        void Resolve(IntPtr hwnd, uint fFlags);

        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);

        void IsDirty();

        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);

        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);

        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);

        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
