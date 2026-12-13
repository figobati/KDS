namespace Kds.Core.Domain.Enums;

/// <summary>
/// 转换原因（设计 §2.2）。同一状态对在不同原因下合法性不同，矩阵判定必须带原因。
/// </summary>
public enum TransitionCause
{
    /// <summary>订单接入时进入第一个有效阶段（脚注 ①）。</summary>
    EngineEnterFirstStage = 0,

    /// <summary>本阶段划完（脚注 ⑤⑥⑦）。</summary>
    Bump = 1,

    /// <summary>撤销回退（脚注 ⑧ + §5.5 回滚清单）。</summary>
    Undo = 2,

    /// <summary>POS 退菜直达（脚注 ②）。</summary>
    PosCancel = 3,

    /// <summary>报损（脚注 ③⑨）。</summary>
    Void = 4,

    /// <summary>跨营业日清理（脚注 ④）。</summary>
    CrossDayClose = 5,

    /// <summary>管理端【恢复】已清理行（脚注 ⑩）。</summary>
    CrossDayRecover = 6,
}
