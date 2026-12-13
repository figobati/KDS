using System.Reflection;
using Kds.Core;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 铁律 E1 / E3 的可测部分：Core 零第三方依赖、零 IO。
/// </summary>
public sealed class CoreConstraintsTests
{
    private static readonly string[] ForbiddenAssemblies =
    [
        "EntityFrameworkCore",
        "Dapper",
        "System.Net.Http",
        "Microsoft.AspNetCore",
        "Microsoft.Extensions.Configuration",
        "Microsoft.Extensions.Logging",
        "MQTTnet",
        "System.Data",
        "System.Data.Common",
    ];

    [Fact]
    public void Core_ReferencesOnlyTheBaseClassLibrary()
    {
        // 设计 §6.1：Core 零第三方依赖（唯一例外是 Workflow 可以用 Logging.Abstractions）
        var referenced = typeof(QtyMath).Assembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name ?? string.Empty)
            .ToArray();

        Assert.All(ForbiddenAssemblies, forbidden =>
            Assert.DoesNotContain(referenced, name => name.Contains(forbidden, StringComparison.OrdinalIgnoreCase)));
    }
}
