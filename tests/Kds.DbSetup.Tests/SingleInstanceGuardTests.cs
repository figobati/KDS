namespace Kds.DbSetup.Tests;

using Kds.DbSetup.Core;
using Xunit;

/// <summary>路由自检-卡11 / 设计 §11.8 / B111：单实例互斥（<c>Global\Kds.DbSetup</c>，第二个实例提示已有实例并退出）。</summary>
public sealed class SingleInstanceGuardTests
{
    [Fact]
    public void MutexName_IsGlobalKdsDbSetup()
    {
        Assert.Equal(@"Global\Kds.DbSetup", SingleInstanceGuard.MutexName);
    }

    [Fact]
    public void SecondInstance_IsNotPrimary()
    {
        var name = @"Local\Kds.DbSetup.Tests." + Guid.NewGuid().ToString("N");
        var first = new SingleInstanceGuard(name);
        Assert.True(first.IsPrimary);
        Assert.Null(first.DuplicateMessage);

        var second = new SingleInstanceGuard(name);
        Assert.False(second.IsPrimary);
        Assert.NotNull(second.DuplicateMessage);
        Assert.Contains("已在运行", second.DuplicateMessage);

        // 两个都释放后可以再拿到
        second.Dispose();
        first.Dispose();
        using var third = new SingleInstanceGuard(name);
        Assert.True(third.IsPrimary);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var name = @"Local\Kds.DbSetup.Tests." + Guid.NewGuid().ToString("N");
        var guard = new SingleInstanceGuard(name);
        guard.Dispose();
        guard.Dispose();
        Assert.False(guard.IsPrimary);
    }
}
