namespace Kds.Core.Auth;

/// <summary>
/// 11 项权限点（PRD §13.11.5 权限表；首行「作业屏划单 / 撤销自己的操作」拆为两项 → P01..P11）。
/// </summary>
public enum AdminPermission
{
    /// <summary>P01 作业屏划单。</summary>
    ScreenBump,

    /// <summary>P02 撤销自己的操作。</summary>
    ScreenUndoOwn,

    /// <summary>P03 屏上换人。</summary>
    ScreenHandover,

    /// <summary>P04 查报表 / 看板。</summary>
    ViewReports,

    /// <summary>P05 撤销他人操作。</summary>
    UndoOthers,

    /// <summary>P06 报损 / 沽清申请 / 恢复已清理。</summary>
    VoidSoldOutRecover,

    /// <summary>P07 补打单据。</summary>
    Reprint,

    /// <summary>P08 改档口 / 屏绑定 / 菜单 / 模板。</summary>
    ConfigEdit,

    /// <summary>P09 账号管理 / 在线会话（含登录日志查看）。</summary>
    AccountManage,

    /// <summary>P10 数据库设置 / 备份还原。</summary>
    DbAdmin,

    /// <summary>P11 导出诊断包。</summary>
    DiagnosticsExport,
}

/// <summary>账号角色线上值（PascalCase 字符串）。</summary>
public static class AdminRoles
{
    /// <summary>店主（全部 11 项权限）。</summary>
    public const string Owner = "Owner";

    /// <summary>店长（P01–P07 + P11）。</summary>
    public const string Manager = "Manager";

    /// <summary>只读（仅 P04 查报表/看板）。</summary>
    public const string Viewer = "Viewer";

    /// <summary>作业屏账号（对照：P01–P03；不进管理端）。</summary>
    public const string Operator = "Operator";
}

/// <summary>
/// 管理端权限矩阵（纯函数、无 IO；权限门禁方案 §3.10）。
/// </summary>
public static class AdminPermissionMatrix
{
    private static readonly IReadOnlyList<AdminPermission> OwnerPermissions = Array.AsReadOnly<AdminPermission>(
    [
        AdminPermission.ScreenBump,
        AdminPermission.ScreenUndoOwn,
        AdminPermission.ScreenHandover,
        AdminPermission.ViewReports,
        AdminPermission.UndoOthers,
        AdminPermission.VoidSoldOutRecover,
        AdminPermission.Reprint,
        AdminPermission.ConfigEdit,
        AdminPermission.AccountManage,
        AdminPermission.DbAdmin,
        AdminPermission.DiagnosticsExport,
    ]);

    private static readonly IReadOnlyList<AdminPermission> ManagerPermissions = Array.AsReadOnly<AdminPermission>(
    [
        AdminPermission.ScreenBump,
        AdminPermission.ScreenUndoOwn,
        AdminPermission.ScreenHandover,
        AdminPermission.ViewReports,
        AdminPermission.UndoOthers,
        AdminPermission.VoidSoldOutRecover,
        AdminPermission.Reprint,
        AdminPermission.DiagnosticsExport,
    ]);

    private static readonly IReadOnlyList<AdminPermission> ViewerPermissions = Array.AsReadOnly<AdminPermission>(
    [
        AdminPermission.ViewReports,
    ]);

    private static readonly IReadOnlyList<AdminPermission> OperatorPermissions = Array.AsReadOnly<AdminPermission>(
    [
        AdminPermission.ScreenBump,
        AdminPermission.ScreenUndoOwn,
        AdminPermission.ScreenHandover,
    ]);

    private static readonly IReadOnlyList<AdminPermission> NoPermissions = Array.Empty<AdminPermission>();

    /// <summary>枚举 → 线上码（UPPER_SNAKE：<c>ScreenBump</c> → <c>SCREEN_BUMP</c> …）。</summary>
    public static string ToWireCode(AdminPermission permission) => permission switch
    {
        AdminPermission.ScreenBump => "SCREEN_BUMP",
        AdminPermission.ScreenUndoOwn => "SCREEN_UNDO_OWN",
        AdminPermission.ScreenHandover => "SCREEN_HANDOVER",
        AdminPermission.ViewReports => "VIEW_REPORTS",
        AdminPermission.UndoOthers => "UNDO_OTHERS",
        AdminPermission.VoidSoldOutRecover => "VOID_SOLD_OUT_RECOVER",
        AdminPermission.Reprint => "REPRINT",
        AdminPermission.ConfigEdit => "CONFIG_EDIT",
        AdminPermission.AccountManage => "ACCOUNT_MANAGE",
        AdminPermission.DbAdmin => "DB_ADMIN",
        AdminPermission.DiagnosticsExport => "DIAGNOSTICS_EXPORT",
        _ => throw new ArgumentOutOfRangeException(nameof(permission), permission, "未知权限点"),
    };

    /// <summary>该角色是否拥有该权限（未知角色/空 → false）。</summary>
    public static bool Has(string? role, AdminPermission permission)
    {
        var permissions = PermissionsFor(role);
        for (var i = 0; i < permissions.Count; i++)
        {
            if (permissions[i] == permission)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>该角色的全部权限点（固定顺序 P01..P11；未知角色 → 空）。</summary>
    public static IReadOnlyList<AdminPermission> ForRole(string? role) => PermissionsFor(role);

    /// <summary>该角色权限点的线上码列表。</summary>
    public static IReadOnlyList<string> WireCodesFor(string? role)
    {
        var permissions = PermissionsFor(role);
        var wires = new string[permissions.Count];
        for (var i = 0; i < permissions.Count; i++)
        {
            wires[i] = ToWireCode(permissions[i]);
        }

        return wires;
    }

    /// <summary>能否进入管理端（AccountType=Admin 且 Role ∈ Owner/Manager/Viewer 且启用且未删）。</summary>
    public static bool CanAccessAdmin(string? accountType, string? role, bool isEnabled, bool isDeleted)
    {
        if (isDeleted || !isEnabled)
        {
            return false;
        }

        if (!string.Equals(accountType, "Admin", StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(role, AdminRoles.Owner, StringComparison.Ordinal)
            || string.Equals(role, AdminRoles.Manager, StringComparison.Ordinal)
            || string.Equals(role, AdminRoles.Viewer, StringComparison.Ordinal);
    }

    private static IReadOnlyList<AdminPermission> PermissionsFor(string? role) => role switch
    {
        AdminRoles.Owner => OwnerPermissions,
        AdminRoles.Manager => ManagerPermissions,
        AdminRoles.Viewer => ViewerPermissions,
        AdminRoles.Operator => OperatorPermissions,
        _ => NoPermissions,
    };
}
