namespace Kds.Api.Health;

/// <summary>
/// 统一健康检查的类别名常量（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.1 / §8.2）。
/// </summary>
/// <remarks>
/// 类别名是端点 <c>GET /api/Admin/Health/SelfCheck</c>、诊断包 <c>health.json</c> 与前端健康页的稳定契约：
/// **只增不改**。顺序由 <see cref="HealthSelfCheckAggregator.CategoryOrder"/> 固定（前 5 位本期已接，
/// Routing / Printing / I18n 三类由后续卡接入，本卡只保留名称常量）。
/// </remarks>
public static class HealthCategoryNames
{
    /// <summary>语音叫号自检（§8.1 第 1 位）。</summary>
    public const string Voice = "Voice";

    /// <summary>归档自检（§8.1 第 2 位）。</summary>
    public const string Archive = "Archive";

    /// <summary>文件日志自检（§8.1 第 3 位）。</summary>
    public const string Logs = "Logs";

    /// <summary>数据库自检（§8.1 第 4 位）。</summary>
    public const string Database = "Database";

    /// <summary>跨日未完成自检（§8.1 第 5 位）。</summary>
    public const string CrossDay = "CrossDay";

    /// <summary>路由自检（§8.1 第 6 位；接入见后续卡）。</summary>
    public const string Routing = "Routing";

    /// <summary>打印自检（§8.1 第 7 位；接入见后续卡）。</summary>
    public const string Printing = "Printing";

    /// <summary>语言包自检（§8.1 第 8 位；接入见后续卡）。</summary>
    public const string I18n = "I18n";
}
