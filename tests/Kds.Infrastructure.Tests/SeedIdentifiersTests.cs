namespace Kds.Infrastructure.Tests;

using Kds.Infrastructure.Seed;
using Xunit;

/// <summary>
/// 种子标识测试：同业务键必得同一 <c>Uid</c>（幂等前提），不同业务键不得撞号，文本形态为 RFC 4122 v5。
/// </summary>
public sealed class SeedIdentifiersTests
{
    [Fact]
    public void Create_SameBusinessKey_IsStable()
    {
        Assert.Equal(SeedIdentifiers.DishType("HT"), SeedIdentifiers.DishType("HT"));
        Assert.Equal(SeedIdentifiers.DiningTable("ka001"), SeedIdentifiers.DiningTable("ka001"));
    }

    [Fact]
    public void Create_DifferentBusinessKeys_DoNotCollide()
    {
        var hot = SeedIdentifiers.DishType("HT");
        var cold = SeedIdentifiers.DishType("LC");
        var table = SeedIdentifiers.DiningTable("ka001");

        Assert.NotEqual(hot, cold);
        Assert.NotEqual(hot, table);
        Assert.NotEqual(Guid.Empty, hot);
    }

    [Fact]
    public void Create_ProducesRfc4122V5Shape()
    {
        var text = SeedIdentifiers.Create("dish-type:HT").ToString("D");

        Assert.Equal('5', text[14]);
        Assert.Contains(text[19], "89ab");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_RejectsEmptyBusinessKey(string businessKey)
    {
        Assert.ThrowsAny<ArgumentException>(() => SeedIdentifiers.Create(businessKey));
    }
}
