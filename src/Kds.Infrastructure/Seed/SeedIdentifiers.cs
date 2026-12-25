namespace Kds.Infrastructure.Seed;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// 种子数据的确定性标识（PRD 07 §8.6.2 第 8 项：不用 <c>HasData</c>，主键按业务键稳定派生）。
/// <para>
/// 业务键 → SHA-256 → Guid（RFC 4122 v5 形态），同一业务键在任何机器、任何次数下都得到同一 <c>Uid</c>：
/// 既保证种子幂等（按业务键判存在），也让 <c>TerminalConfig.StationIds</c> 这类跨行引用在种子内部可写死。
/// </para>
/// <para>这些 Guid 只用于**门店初始化演示数据**，不进模型、不影响迁移。</para>
/// </summary>
public static class SeedIdentifiers
{
    /// <summary>演示门店编码。</summary>
    public const string StoreCode = "SILE-CY-001";

    /// <summary>演示门店名称（PRD 原型演示口径：思乐餐厅朝阳店）。</summary>
    public const string StoreName = "思乐餐厅朝阳店";

    /// <summary>演示门店区域（厅面）：一楼大厅。</summary>
    public const string AreaFirstFloorHall = "一楼大厅";

    /// <summary>演示门店区域（厅面）：二楼包间。</summary>
    public const string AreaSecondFloorRoom = "二楼包间";

    /// <summary>演示门店区域（厅面）：露台。</summary>
    public const string AreaTerrace = "露台";

    /// <summary>默认门店标识（<c>StoreConfig.StoreId</c> 及其下全部行的 <c>StoreId</c>；任意非空字符串，见 <see cref="StoreIdRules"/>）。</summary>
    public const string StoreId = "123";

    /// <summary>旧种子版本写入的 Guid 门店标识（36 字符 <c>D</c> 格式，供升级识别 / 迁移测试与文档校验用）。</summary>
    public const string LegacyStoreId = "22b16167-2770-5997-bbb4-c2598a99cf26";

    /// <summary>演示门店的管理员账号（首装由向导设密码，见 PRD §13.11.8）。</summary>
    public const string AdminUserName = "admin";

    /// <summary>演示门店的操作员账号（原型演示口径：张师傅）。</summary>
    public const string OperatorUserName = "zhangshifu";

    /// <summary>按业务键派生确定性 <c>Uid</c>。</summary>
    /// <param name="businessKey">业务键（如 <c>dish-type:HT</c>）。</param>
    /// <returns>稳定的 <c>Uid</c>（文本形态即 RFC 4122 v5：第 3 组首字符恒为 5，第 4 组首字符落在 8–b）。</returns>
    public static Guid Create(string businessKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(businessKey);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("kds.seed.v1:" + businessKey));
        var hex = Convert.ToHexString(hash, 0, 16);
        var variantNibble = Convert.ToInt32(hex[16].ToString(), 16) % 4;

        var builder = new StringBuilder(36);
        builder.Append(hex, 0, 8).Append('-')
            .Append(hex, 8, 4).Append('-')
            .Append('5').Append(hex, 13, 3).Append('-')
            .Append("89ab"[variantNibble]).Append(hex, 17, 3).Append('-')
            .Append(hex, 20, 12);

        return Guid.Parse(builder.ToString());
    }

    /// <summary>品项类型 <c>Uid</c>。</summary>
    /// <param name="typeCode">类型编码，如 <c>HT</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid DishType(string typeCode) => Create("dish-type:" + typeCode);

    /// <summary>品项 <c>Uid</c>。</summary>
    /// <param name="itemCode">品项编码，如 <c>d_kungpao</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid DishItem(string itemCode) => Create("dish-item:" + itemCode);

    /// <summary>档口 <c>Uid</c>。</summary>
    /// <param name="stationCode">档口编码，如 <c>ST-HTP01</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid Station(string stationCode) => Create("station:" + stationCode);

    /// <summary>桌台 <c>Uid</c>。</summary>
    /// <param name="tableCode">桌台编码，如 <c>ka001</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid DiningTable(string tableCode) => Create("table:" + tableCode);

    /// <summary>屏配置 <c>Uid</c>。</summary>
    /// <param name="terminalCode">屏幕编码，如 <c>SCR-PREP-01</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid TerminalConfig(string terminalCode) => Create("terminal:" + terminalCode);

    /// <summary>品类级工序流程 <c>Uid</c>（<c>Workflow</c> 表，Scope = <c>Type</c>）。</summary>
    /// <param name="typeCode">类型编码，如 <c>HT</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid WorkflowForType(string typeCode) => Create("workflow:type:" + typeCode);

    /// <summary>语音模板 <c>Uid</c>。</summary>
    /// <param name="templateKind">场景，如 <c>Call</c>。</param>
    /// <param name="lang">语言，如 <c>zh-CN</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid VoiceTemplate(string templateKind, string lang) => Create($"voice-template:{templateKind}:{lang}");

    /// <summary>
    /// 打印模板 <c>Uid</c>（模板语言无关：一类模板一条默认种子）。
    /// <para>
    /// 派生键仍带 <c>:zh-CN</c> 后缀——旧版种子按 <c>print-template:{kind}:zh-CN</c> 派生，
    /// 改键会让升级存量库时判不出「这是种子行」而重复插入，还会撞 <c>UX_PrintTemplate_Default</c>。
    /// </para>
    /// </summary>
    /// <param name="templateKind">模板类型，如 <c>ItemSlip</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid PrintTemplate(string templateKind) => Create($"print-template:{templateKind}:zh-CN");

    /// <summary>账号 <c>Uid</c>。</summary>
    /// <param name="userName">登录名，如 <c>admin</c>。</param>
    /// <returns>稳定的 <c>Uid</c>。</returns>
    public static Guid UserAccount(string userName) => Create("user-account:" + userName);
}
