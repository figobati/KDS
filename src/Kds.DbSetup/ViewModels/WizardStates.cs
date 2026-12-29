namespace Kds.DbSetup.ViewModels;

/// <summary>
/// 五步向导状态（设计 §11.2）：S1 → S2 → S3 → S4 → S5 → Done；S5 可落 Failed / Cancelled。
/// </summary>
public static class WizardStates
{
    /// <summary>S1 选择数据库类型。</summary>
    public const string SelectProvider = "SelectProvider";

    /// <summary>S2 连接参数。</summary>
    public const string ConnectionParams = "ConnectionParams";

    /// <summary>S3 检测结果（12 项）。</summary>
    public const string Detect = "Detect";

    /// <summary>S4 初始化方式。</summary>
    public const string InitMode = "InitMode";

    /// <summary>S5 执行（停服 → 建库/迁移/种子 → 写 connection.json → 启服）。</summary>
    public const string Execute = "Execute";

    /// <summary>完成页（复检结果 + 服务协同按钮）。</summary>
    public const string Done = "Done";

    /// <summary>失败页（可重试 / 返回第 2 步 / 退出）。</summary>
    public const string Failed = "Failed";

    /// <summary>已取消（S5 执行中取消：当前步骤结束后生效，不进 Done、不写文件、不删库）。</summary>
    public const string Cancelled = "Cancelled";

    /// <summary>全部状态（闭集）。</summary>
    public static readonly IReadOnlyList<string> All =
    [
        SelectProvider,
        ConnectionParams,
        Detect,
        InitMode,
        Execute,
        Done,
        Failed,
        Cancelled,
    ];

    /// <summary>状态对应的中文标题（界面 / 步骤条）。</summary>
    /// <param name="state">状态。</param>
    public static string Title(string state) => state switch
    {
        SelectProvider => "第 1 步 / 共 5 步：选择数据库类型",
        ConnectionParams => "第 2 步 / 共 5 步：填写连接信息",
        Detect => "第 3 步 / 共 5 步：检查结果",
        InitMode => "第 4 步 / 共 5 步：选择初始化方式",
        Execute => "第 5 步 / 共 5 步：开始设置",
        Done => "设置完成",
        Failed => "设置未完成",
        Cancelled => "已取消",
        _ => state,
    };

    /// <summary>是否为终态。</summary>
    /// <param name="state">状态。</param>
    public static bool IsTerminal(string state) => state is Done or Failed or Cancelled;

    /// <summary>把状态映射到步骤条序号（1..5；Done/Failed/Cancelled 保留进度的最大步）。</summary>
    /// <param name="state">状态。</param>
    public static int StepNumber(string state) => state switch
    {
        SelectProvider => 1,
        ConnectionParams => 2,
        Detect => 3,
        InitMode => 4,
        _ => 5,
    };
}
