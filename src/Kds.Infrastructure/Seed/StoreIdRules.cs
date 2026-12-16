namespace Kds.Infrastructure.Seed;

/// <summary>
/// <c>StoreId</c> 口径：门店唯一标识，任意非空字符串（数字 / 字母 / 符号均可），长度 1–32。
/// <para>
/// 契约（<c>docs/Prd/schema/common.schema.json#/$defs/StoreId</c>）与库列宽（EF <c>HasMaxLength</c> / DDL）共用本处常量；
/// 不限定字符集、不做 pattern 校验。
/// </para>
/// </summary>
public static class StoreIdRules
{
    /// <summary>契约最大长度（schema <c>maxLength</c>）。</summary>
    public const int ContractMaxLength = 32;

    /// <summary>数据库列最大长度（EF <c>HasMaxLength</c> 与 DDL）。</summary>
    public const int DbMaxLength = 32;

    /// <summary>校验 <c>StoreId</c>：非空且长度不超过 <see cref="ContractMaxLength"/>；不限定字符集。</summary>
    /// <param name="value">待校验的门店标识。</param>
    /// <returns>合法返回 <see langword="true"/>。</returns>
    public static bool IsValid(string? value)
        => !string.IsNullOrEmpty(value) && value.Length <= ContractMaxLength;
}
