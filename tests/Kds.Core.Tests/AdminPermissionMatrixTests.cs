using Kds.Core.Auth;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 权限门禁方案 §3.10：11 项权限矩阵（P01..P11）与管理端进入判据。
/// </summary>
public sealed class AdminPermissionMatrixTests
{
    private static readonly AdminPermission[] AllPermissions =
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
    ];

    private static readonly string[] AllWireCodes =
    [
        "SCREEN_BUMP",
        "SCREEN_UNDO_OWN",
        "SCREEN_HANDOVER",
        "VIEW_REPORTS",
        "UNDO_OTHERS",
        "VOID_SOLD_OUT_RECOVER",
        "REPRINT",
        "CONFIG_EDIT",
        "ACCOUNT_MANAGE",
        "DB_ADMIN",
        "DIAGNOSTICS_EXPORT",
    ];

    [Fact]
    public void RoleConstants_MatchContract()
    {
        Assert.Equal("Owner", AdminRoles.Owner);
        Assert.Equal("Manager", AdminRoles.Manager);
        Assert.Equal("Viewer", AdminRoles.Viewer);
        Assert.Equal("Operator", AdminRoles.Operator);
    }

    [Fact]
    public void Owner_HasAllElevenPermissions()
    {
        foreach (var permission in AllPermissions)
        {
            Assert.True(AdminPermissionMatrix.Has(AdminRoles.Owner, permission), permission.ToString());
        }

        Assert.Equal(AllPermissions, AdminPermissionMatrix.ForRole(AdminRoles.Owner));
        Assert.Equal(AllWireCodes, AdminPermissionMatrix.WireCodesFor(AdminRoles.Owner));
    }

    [Fact]
    public void Manager_HasP01ToP07PlusP11_WithoutConfigAccountDb()
    {
        var expected = new[]
        {
            AdminPermission.ScreenBump,
            AdminPermission.ScreenUndoOwn,
            AdminPermission.ScreenHandover,
            AdminPermission.ViewReports,
            AdminPermission.UndoOthers,
            AdminPermission.VoidSoldOutRecover,
            AdminPermission.Reprint,
            AdminPermission.DiagnosticsExport,
        };

        Assert.Equal(expected, AdminPermissionMatrix.ForRole(AdminRoles.Manager));
        Assert.True(AdminPermissionMatrix.Has(AdminRoles.Manager, AdminPermission.DiagnosticsExport));
        Assert.False(AdminPermissionMatrix.Has(AdminRoles.Manager, AdminPermission.ConfigEdit));
        Assert.False(AdminPermissionMatrix.Has(AdminRoles.Manager, AdminPermission.AccountManage));
        Assert.False(AdminPermissionMatrix.Has(AdminRoles.Manager, AdminPermission.DbAdmin));
        Assert.Equal(
            new[]
            {
                "SCREEN_BUMP",
                "SCREEN_UNDO_OWN",
                "SCREEN_HANDOVER",
                "VIEW_REPORTS",
                "UNDO_OTHERS",
                "VOID_SOLD_OUT_RECOVER",
                "REPRINT",
                "DIAGNOSTICS_EXPORT",
            },
            AdminPermissionMatrix.WireCodesFor(AdminRoles.Manager));
    }

    [Fact]
    public void Viewer_HasOnlyViewReports()
    {
        var expected = new[] { AdminPermission.ViewReports };

        Assert.Equal(expected, AdminPermissionMatrix.ForRole(AdminRoles.Viewer));
        Assert.Equal(new[] { "VIEW_REPORTS" }, AdminPermissionMatrix.WireCodesFor(AdminRoles.Viewer));
        foreach (var permission in AllPermissions)
        {
            var shouldHave = permission == AdminPermission.ViewReports;
            Assert.Equal(shouldHave, AdminPermissionMatrix.Has(AdminRoles.Viewer, permission));
        }
    }

    [Fact]
    public void Operator_HasP01ToP03Only()
    {
        var expected = new[]
        {
            AdminPermission.ScreenBump,
            AdminPermission.ScreenUndoOwn,
            AdminPermission.ScreenHandover,
        };

        Assert.Equal(expected, AdminPermissionMatrix.ForRole(AdminRoles.Operator));
        Assert.Equal(
            new[] { "SCREEN_BUMP", "SCREEN_UNDO_OWN", "SCREEN_HANDOVER" },
            AdminPermissionMatrix.WireCodesFor(AdminRoles.Operator));
        foreach (var permission in AllPermissions)
        {
            var shouldHave = permission is AdminPermission.ScreenBump
                or AdminPermission.ScreenUndoOwn
                or AdminPermission.ScreenHandover;
            Assert.Equal(shouldHave, AdminPermissionMatrix.Has(AdminRoles.Operator, permission));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("owner")]
    [InlineData("OWNER")]
    [InlineData("Admin")]
    [InlineData("Unknown")]
    [InlineData("Owner ")]
    public void UnknownOrEmptyRole_HasNothing(string? role)
    {
        foreach (var permission in AllPermissions)
        {
            Assert.False(AdminPermissionMatrix.Has(role, permission));
        }

        Assert.Empty(AdminPermissionMatrix.ForRole(role));
        Assert.Empty(AdminPermissionMatrix.WireCodesFor(role));
    }

    [Theory]
    [InlineData(AdminPermission.ScreenBump, "SCREEN_BUMP")]
    [InlineData(AdminPermission.ScreenUndoOwn, "SCREEN_UNDO_OWN")]
    [InlineData(AdminPermission.ScreenHandover, "SCREEN_HANDOVER")]
    [InlineData(AdminPermission.ViewReports, "VIEW_REPORTS")]
    [InlineData(AdminPermission.UndoOthers, "UNDO_OTHERS")]
    [InlineData(AdminPermission.VoidSoldOutRecover, "VOID_SOLD_OUT_RECOVER")]
    [InlineData(AdminPermission.Reprint, "REPRINT")]
    [InlineData(AdminPermission.ConfigEdit, "CONFIG_EDIT")]
    [InlineData(AdminPermission.AccountManage, "ACCOUNT_MANAGE")]
    [InlineData(AdminPermission.DbAdmin, "DB_ADMIN")]
    [InlineData(AdminPermission.DiagnosticsExport, "DIAGNOSTICS_EXPORT")]
    public void ToWireCode_MapsToUpperSnake(AdminPermission permission, string expected)
    {
        Assert.Equal(expected, AdminPermissionMatrix.ToWireCode(permission));
    }

    [Theory]
    [InlineData("Admin", "Owner")]
    [InlineData("Admin", "Manager")]
    [InlineData("Admin", "Viewer")]
    public void CanAccessAdmin_AdminRolesEnabledNotDeleted_ReturnsTrue(string accountType, string role)
    {
        Assert.True(AdminPermissionMatrix.CanAccessAdmin(accountType, role, isEnabled: true, isDeleted: false));
    }

    [Theory]
    [InlineData("Admin", "Operator")]
    [InlineData("Admin", null)]
    [InlineData("Admin", "")]
    [InlineData("Admin", "owner")]
    [InlineData("Operator", "Owner")]
    [InlineData("operator", "Owner")]
    [InlineData(null, "Owner")]
    [InlineData("", "Owner")]
    [InlineData("admin", "Owner")]
    public void CanAccessAdmin_NonAdminTypeOrRole_ReturnsFalse(string? accountType, string? role)
    {
        Assert.False(AdminPermissionMatrix.CanAccessAdmin(accountType, role, isEnabled: true, isDeleted: false));
    }

    [Theory]
    [InlineData("Owner")]
    [InlineData("Manager")]
    [InlineData("Viewer")]
    public void CanAccessAdmin_DisabledOrDeleted_ReturnsFalse(string role)
    {
        Assert.False(AdminPermissionMatrix.CanAccessAdmin("Admin", role, isEnabled: false, isDeleted: false));
        Assert.False(AdminPermissionMatrix.CanAccessAdmin("Admin", role, isEnabled: true, isDeleted: true));
        Assert.False(AdminPermissionMatrix.CanAccessAdmin("Admin", role, isEnabled: false, isDeleted: true));
    }
}
