namespace Kds.Core;

/// <summary>
/// 业务错误码（PRD 08 §10.6 契约名，**号段只增不改**）。
/// </summary>
/// <remarks>
/// 本类型当前只登记档口反选与行可见性判定（本卡 §4）用到的码，
/// 其余策略卡按同一类型追加，禁止改名、禁止复用旧值。
/// 策略一律"返回错误码而非抛异常"（设计 §6.4 E3）。
/// </remarks>
public enum ErrorCode
{
    /// <summary>允许 / 无业务错误。</summary>
    OK = 0,

    /// <summary>品项未命中任何启用档口 → 该工序无屏承接（03 §2.11.2，致命配置错误）。</summary>
    STAGE_NO_STATION = 10,

    /// <summary>非综合屏未绑定任何档口 → 该屏永远无数据（03 §2.11.2）。</summary>
    SCREEN_NO_STATION = 20,

    /// <summary>请求工序不在该屏有效可见工序内（403，08 §10.6）。</summary>
    STAGE_NOT_VISIBLE = 30,
}
