namespace Kds.Infrastructure.Setup;

using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>检测级别闭集（设计 <c>routing-selfcheck-and-dbsetup.md</c> §11.3 / 附录 B；<c>Info</c> 只用于 #6 与「未检测」）。</summary>
public static class DbProbeLevels
{
    /// <summary>通过。</summary>
    public const string Ok = "Ok";

    /// <summary>阻断级失败（1/2/3/5/7）。</summary>
    public const string Error = "Error";

    /// <summary>提示级（4/8/9/10/11/12，不阻断）。</summary>
    public const string Warn = "Warn";

    /// <summary>信息项（#6 目标库是否存在；或前序失败时的「未检测」）。</summary>
    public const string Info = "Info";
}

/// <summary>检测项 Code 闭集（PRD 10 §13.10.3 / 设计 §11.3 表；1..12 固定，SQLite 两项为 §11.6 补充）。</summary>
public static class DbProbeCodes
{
    /// <summary>#1 网络可达。</summary>
    public const string NetReachable = "NET_REACHABLE";

    /// <summary>#2 登录成功。</summary>
    public const string LoginOk = "LOGIN_OK";

    /// <summary>#3 实例版本（≥ 2012）。</summary>
    public const string InstanceVersion = "INSTANCE_VERSION";

    /// <summary>#4 实例版本上限提示（2012/2014 → Warn）。</summary>
    public const string InstanceVersionSoft = "INSTANCE_VERSION_SOFT";

    /// <summary>#5 建库权限。</summary>
    public const string CreateDbPermission = "CREATE_DB_PERMISSION";

    /// <summary>#6 目标库是否已存在（恒 Info）。</summary>
    public const string DbExists = "DB_EXISTS";

    /// <summary>#7 库内权限（库已存在时）。</summary>
    public const string DbOwnerPermission = "DB_OWNER_PERMISSION";

    /// <summary>#8 磁盘空间（&lt; 2GB → Warn）。</summary>
    public const string DiskSpace = "DISK_SPACE";

    /// <summary>#9 排序规则（非 Chinese_PRC_CI_AS → Warn）。</summary>
    public const string Collation = "COLLATION";

    /// <summary>#10 加密/TLS（仅明文可连 → Warn）。</summary>
    public const string TlsEncrypt = "TLS_ENCRYPT";

    /// <summary>#11 RCSI 现状（=0 → Warn）。</summary>
    public const string RcsiState = "RCSI_STATE";

    /// <summary>#12 恢复模式现状（FULL → Warn）。</summary>
    public const string RecoveryMode = "RECOVERY_MODE";

    /// <summary>Provider=Sqlite：数据库文件位置可写。</summary>
    public const string SqlitePathWritable = "SQLITE_PATH_WRITABLE";

    /// <summary>Provider=Sqlite：数据库文件是否存在（Info）。</summary>
    public const string SqliteDbExists = "SQLITE_DB_EXISTS";
}

/// <summary>检测项定义（No 固定 1..12；<see cref="Severity"/> 为该项的「失败时级别归类」）。</summary>
/// <param name="No">序号（1..12 固定）。</param>
/// <param name="Code">机器可读 Code。</param>
/// <param name="Title">中文标题（界面直接显示）。</param>
/// <param name="Severity">该项的阻断归类：<see cref="DbProbeLevels.Error"/> / <see cref="DbProbeLevels.Warn"/> / <see cref="DbProbeLevels.Info"/>。</param>
public sealed record DbProbeItemDefinition(int No, string Code, string Title, string Severity);

/// <summary>
/// 12 项检测目录（唯一真源：序号 / Code / 标题 / 级别归类）。错误分类冻结：
/// <b>Error = 1/2/3/5/7 阻断；Warn = 4/8/9/10/11/12 不阻断</b>（PRD 原表，设计 §11.3）。
/// </summary>
public static class DbProbeCatalog
{
    /// <summary>12 项定义（按 No 升序）。</summary>
    public static readonly IReadOnlyList<DbProbeItemDefinition> Items =
    [
        new(1, DbProbeCodes.NetReachable, "网络可达", DbProbeLevels.Error),
        new(2, DbProbeCodes.LoginOk, "登录成功", DbProbeLevels.Error),
        new(3, DbProbeCodes.InstanceVersion, "实例版本", DbProbeLevels.Error),
        new(4, DbProbeCodes.InstanceVersionSoft, "实例版本上限提示", DbProbeLevels.Warn),
        new(5, DbProbeCodes.CreateDbPermission, "建库权限", DbProbeLevels.Error),
        new(6, DbProbeCodes.DbExists, "目标库是否已存在", DbProbeLevels.Info),
        new(7, DbProbeCodes.DbOwnerPermission, "库内权限", DbProbeLevels.Error),
        new(8, DbProbeCodes.DiskSpace, "磁盘空间", DbProbeLevels.Warn),
        new(9, DbProbeCodes.Collation, "排序规则", DbProbeLevels.Warn),
        new(10, DbProbeCodes.TlsEncrypt, "加密/TLS", DbProbeLevels.Warn),
        new(11, DbProbeCodes.RcsiState, "RCSI 现状", DbProbeLevels.Warn),
        new(12, DbProbeCodes.RecoveryMode, "恢复模式现状", DbProbeLevels.Warn),
    ];

    /// <summary>阻断级 Error 序号集合（恒为 {1,2,3,5,7}）。</summary>
    public static readonly IReadOnlyList<int> BlockingErrorNumbers = [1, 2, 3, 5, 7];

    /// <summary>Warn 序号集合（恒为 {4,8,9,10,11,12}）。</summary>
    public static readonly IReadOnlyList<int> WarnNumbers = [4, 8, 9, 10, 11, 12];

    /// <summary>Info 序号集合（恒为 {6}）。</summary>
    public static readonly IReadOnlyList<int> InfoNumbers = [6];

    /// <summary>Title: SQLite 两项（不在 12 项编号表内，Provider=Sqlite 专用）。</summary>
    public const string SqlitePathWritableTitle = "数据库文件位置可写";

    /// <summary>Title: SQLite 两项（Provider=Sqlite 专用）。</summary>
    public const string SqliteDbExistsTitle = "数据库文件是否存在";

    /// <summary>按 No 查定义；越界返回 <see langword="null"/>。</summary>
    /// <param name="no">检测序号。</param>
    public static DbProbeItemDefinition? Find(int no)
    {
        foreach (var item in Items)
        {
            if (item.No == no)
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>把单项判定包成报告条目（Code / Title 取自目录）。</summary>
    /// <param name="no">检测序号（1..12）。</param>
    /// <param name="verdict">判定结果。</param>
    public static DbProbeCheck CreateCheck(int no, DbProbeVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        var definition = Find(no) ?? throw new ArgumentOutOfRangeException(nameof(no), no, "检测序号必须是 1..12");
        return new DbProbeCheck
        {
            No = no,
            Code = definition.Code,
            Level = verdict.Level,
            Title = definition.Title,
            Measured = verdict.Measured,
            Message = verdict.Message,
            Detail = verdict.Detail,
        };
    }
}

/// <summary>单项判定结果（级别 + 实测值 + 可读提示 + 可选技术细节）。</summary>
/// <param name="Level">见 <see cref="DbProbeLevels"/>。</param>
/// <param name="Measured">实测值（界面「实测 {Measured}」）。</param>
/// <param name="Message">可读提示（zh-CN）。</param>
/// <param name="Detail">技术细节（脱敏后；不含密码/连接串）。</param>
public sealed record DbProbeVerdict(string Level, string Measured, string Message, string? Detail = null);

/// <summary>12 项检测请求（§11.6 请求体契约：PascalCase；<c>Password</c> 仅内存、不落日志）。</summary>
public sealed record DbProbeRequest
{
    /// <summary>数据库类型：<c>SqlServer</c> / <c>Sqlite</c>（大小写不敏感）。</summary>
    public string? Provider { get; init; }

    /// <summary>服务器：<c>主机\实例名</c> / <c>主机,端口</c>（Provider=SqlServer 必填）。</summary>
    public string? Server { get; init; }

    /// <summary>数据库名（Provider=SqlServer 必填；正则校验）。</summary>
    public string? Database { get; init; }

    /// <summary>认证方式：<c>SqlLogin</c> / <c>Windows</c>。</summary>
    public string? AuthMode { get; init; }

    /// <summary>用户名（SqlLogin 必填）。</summary>
    public string? User { get; init; }

    /// <summary>明文密码（仅内存；null 表示未给，空串允许）。</summary>
    public string? Password { get; init; }

    /// <summary>是否强制加密连接（默认 true）。</summary>
    public bool Encrypt { get; init; } = true;

    /// <summary>是否信任服务器证书（仅测试环境）。</summary>
    public bool TrustServerCertificate { get; init; }

    /// <summary>SQLite 库文件路径（Provider=Sqlite 可空 = 缺省 <c>&lt;DataRoot&gt;\data\kds.db</c>）。</summary>
    public string? SqlitePath { get; init; }
}

/// <summary>检测模式（#5 建库权限的级别归类依此切换）。</summary>
public static class DbProbeInitModes
{
    /// <summary>自动建库（#5 无权限 → Error 阻断）。</summary>
    public const string AutoCreate = "AutoCreate";

    /// <summary>使用已有库（#5 无权限 → 降级 Info 不阻断）。</summary>
    public const string UseExisting = "UseExisting";
}

/// <summary>检测选项（非 §11.6 契约；超时 / 模式 / SQLite 根 / 盘容量注入）。</summary>
public sealed record DbProbeOptions
{
    /// <summary>单次探测超时（毫秒，<c>Kds:Setup:ProbeTimeoutMs</c>；缺省 3000）。</summary>
    public int TimeoutMs { get; init; } = 3000;

    /// <summary>检测模式，见 <see cref="DbProbeInitModes"/>；缺省自动建库。</summary>
    public string InitMode { get; init; } = DbProbeInitModes.AutoCreate;

    /// <summary>SQLite 相对路径 / 缺省路径的锚（<c>DataRoot</c>）；缺省 exe 目录。</summary>
    public string? DataRoot { get; init; }

    /// <summary>盘剩余空间注入（测试用；入参为盘根如 <c>D:\</c>；返回 null = 走真实 <see cref="DriveInfo"/>）。</summary>
    public Func<string, long?>? FreeSpaceBytesProvider { get; init; }
}

/// <summary>单项检测结果（§11.3 / §11.6 响应 <c>Checks[]</c>）。</summary>
public sealed record DbProbeCheck
{
    /// <summary>序号（1..12；Provider=Sqlite 为 1..2）。</summary>
    public required int No { get; init; }

    /// <summary>机器可读 Code（见 <see cref="DbProbeCodes"/>）。</summary>
    public required string Code { get; init; }

    /// <summary>级别：<see cref="DbProbeLevels"/> 四值。</summary>
    public required string Level { get; init; }

    /// <summary>中文标题。</summary>
    public required string Title { get; init; }

    /// <summary>实测值。</summary>
    public string Measured { get; init; } = string.Empty;

    /// <summary>可读提示（zh-CN）。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>技术细节（脱敏后；不写密码/连接串）。</summary>
    public string? Detail { get; init; }
}

/// <summary>报告汇总（Info 不计入；Error 阻断，Warn 不阻断）。</summary>
/// <param name="ErrorCount">Error 项数。</param>
/// <param name="WarnCount">Warn 项数。</param>
/// <param name="OkCount">Ok 项数。</param>
public sealed record DbProbeSummary(int ErrorCount, int WarnCount, int OkCount);

/// <summary>12 项检测报告（§11.3 / §11.6 响应 <c>Item</c>）。</summary>
public sealed record DbProbeReport
{
    /// <summary>检测时间（ISO 8601 带时区，秒级）。</summary>
    public required DateTimeOffset TestedAt { get; init; }

    /// <summary>总耗时（毫秒）。</summary>
    public required long DurationMs { get; init; }

    /// <summary>汇总。</summary>
    public required DbProbeSummary Summary { get; init; }

    /// <summary>逐项结果（按 No 升序；SqlServer 恒 12 项，Sqlite 2 项）。</summary>
    public required IReadOnlyList<DbProbeCheck> Checks { get; init; }
}

/// <summary>服务器地址解析结果（#1 网络可达）。</summary>
/// <param name="Host">主机名 / IP。</param>
/// <param name="Port">端口（命名实例固定回显 1433；实际端口由 SQL Browser 解析）。</param>
/// <param name="IsNamedInstance">是否命名实例（<c>主机\实例名</c>）。</param>
public sealed record DbProbeServerEndpoint(string Host, int Port, bool IsNamedInstance);

/// <summary>
/// 12 项检测的<b>判定规则</b>（纯函数，唯一口径；服务只负责取数、这里负责定级）。
/// </summary>
/// <remarks>
/// 逐项按 PRD 10 §13.10.3 / 设计 §11.3 表：Error = 1/2/3/5/7（阻断），Warn = 4/8/9/10/11/12（不阻断），
/// Info = 6（与「未检测」）。级别文案与可读提示是界面直接显示的 zh-CN 原文。
/// </remarks>
public static class DbProbeRules
{
    /// <summary>推荐排序规则（PRD 10 §13.10.4 建库脚本原文）。</summary>
    public const string RecommendedCollation = "Chinese_PRC_CI_AS";

    /// <summary>磁盘最小剩余（2GB，§11.3 #8）。</summary>
    public const long MinimumDiskFreeBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>最低实例主版本（11 = SQL Server 2012）。</summary>
    public const int MinimumMajorVersion = 11;

    /// <summary>推荐实例主版本（13 = SQL Server 2016）。</summary>
    public const int RecommendedMajorVersion = 13;

    /// <summary>前序（#1）失败时后续项实测值：未检测（网络不可达）。</summary>
    public const string NotTestedNetworkUnreachable = "未检测（网络不可达）";

    /// <summary>前序（#2）失败时后续项实测值：未检测（登录失败）。</summary>
    public const string NotTestedLoginFailed = "未检测（登录失败）";

    /// <summary>#1 失败的可读提示。</summary>
    /// <param name="server">原始服务器文本。</param>
    /// <param name="port">端口（仅用于第 ② 条提示）。</param>
    /// <param name="timeoutSeconds">超时秒数。</param>
    public static string BuildUnreachableMessage(string? server, int port, int timeoutSeconds) =>
        $"无法连接 {server}（超时 {timeoutSeconds} 秒）。请确认：① 数据库服务已启动 ② 防火墙放行 {port} 端口 ③ 命名实例需开启 SQL Browser 服务";

    /// <summary>#2 登录失败的可读提示（PRD 原表）。</summary>
    public const string LoginFailureMessage =
        "登录失败：账号或密码错误 / 账号被禁用 / 该服务器仅允许 Windows 认证。请检查用户名、密码和认证方式";

    /// <summary>SQL Server 登录类错误号（18456 / 18452 / 4060 / 40615，§11.3 #2）。</summary>
    /// <param name="number">SqlException.Number。</param>
    public static bool IsLoginErrorNumber(int number) => number is 18456 or 18452 or 4060 or 40615;

    /// <summary>登录失败的技术原因（拼进 <c>Detail</c>）。</summary>
    /// <param name="sqlErrorNumber">SqlException.Number。</param>
    public static string DescribeLoginFailure(int? sqlErrorNumber) => sqlErrorNumber switch
    {
        18452 => "Windows 身份验证失败（该登录来自不受信任的域）",
        4060 => "无法打开请求的数据库（账号无该库访问权限）",
        40615 => "该服务器仅允许 Windows 身份验证",
        18456 => "账号或密码错误，或账号被禁用",
        _ => "登录失败",
    };

    /// <summary>解析服务器地址（<c>主机\实例名</c> / <c>主机,端口</c> / 裸主机）。</summary>
    /// <param name="server">请求里的 Server 原文。</param>
    /// <param name="endpoint">解析结果。</param>
    public static bool TryParseServerEndpoint(string? server, out DbProbeServerEndpoint endpoint)
    {
        endpoint = new DbProbeServerEndpoint(string.Empty, 0, false);
        if (string.IsNullOrWhiteSpace(server))
        {
            return false;
        }

        var text = server.Trim();
        if (text.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..].Trim();
        }

        var backslash = text.IndexOf('\\');
        if (backslash >= 0)
        {
            var hostPart = text[..backslash].Trim();
            var instancePart = text[(backslash + 1)..].Trim();
            if (hostPart.Length == 0 || instancePart.Length == 0)
            {
                return false;
            }

            endpoint = new DbProbeServerEndpoint(hostPart, 1433, IsNamedInstance: true);
            return true;
        }

        var comma = text.LastIndexOf(',');
        if (comma >= 0)
        {
            var hostPart = text[..comma].Trim();
            var portText = text[(comma + 1)..].Trim();
            if (hostPart.Length == 0
                || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                || port is < 1 or > 65535)
            {
                return false;
            }

            endpoint = new DbProbeServerEndpoint(hostPart, port, IsNamedInstance: false);
            return true;
        }

        if (text.Length == 0)
        {
            return false;
        }

        endpoint = new DbProbeServerEndpoint(text, 1433, IsNamedInstance: false);
        return true;
    }

    /// <summary>SQL Server 主版本 → 年份名（11=2012 … 17=2025；未知返回 null）。</summary>
    /// <param name="major">ProductMajorVersion。</param>
    public static string? SqlServerYearName(int major) => major switch
    {
        9 => "2005",
        10 => "2008",
        11 => "2012",
        12 => "2014",
        13 => "2016",
        14 => "2017",
        15 => "2019",
        16 => "2022",
        17 => "2025",
        _ => null,
    };

    /// <summary>#3 实例版本：主版本 &lt; 11（2012）→ Error；≥ 11 → Ok。</summary>
    /// <param name="productVersion">SERVERPROPERTY('ProductVersion') 原值。</param>
    /// <param name="majorVersion">ProductMajorVersion。</param>
    public static DbProbeVerdict EvaluateInstanceVersion(string? productVersion, int majorVersion)
    {
        var versionText = string.IsNullOrWhiteSpace(productVersion)
            ? majorVersion.ToString(CultureInfo.InvariantCulture)
            : productVersion!.Trim();
        var year = SqlServerYearName(majorVersion);
        var yearName = year is null ? $"SQL Server {versionText}" : $"SQL Server {year}";

        if (majorVersion < MinimumMajorVersion)
        {
            return new DbProbeVerdict(
                DbProbeLevels.Error,
                versionText,
                $"实例版本 {versionText}（{yearName}），本系统最低要求 SQL Server 2012。建议门店改用 SQLite，或升级数据库实例。");
        }

        return new DbProbeVerdict(
            DbProbeLevels.Ok,
            $"{yearName}（{versionText}）",
            "实例版本满足最低要求（SQL Server 2012 或更新）");
    }

    /// <summary>#4 实例版本上限提示：11/12（2012/2014）→ Warn；≥ 13 → Ok。</summary>
    /// <param name="majorVersion">ProductMajorVersion。</param>
    public static DbProbeVerdict EvaluateInstanceVersionSoft(int majorVersion)
    {
        var year = SqlServerYearName(majorVersion) ?? majorVersion.ToString(CultureInfo.InvariantCulture);
        var measured = $"SQL Server {year}（{majorVersion}）";
        if (majorVersion is 11 or 12)
        {
            return new DbProbeVerdict(
                DbProbeLevels.Warn,
                measured,
                "实例为 SQL Server 2012/2014，可以运行但不推荐（建议 2016 或更新）。");
        }

        return new DbProbeVerdict(DbProbeLevels.Ok, measured, "实例版本满足推荐值（SQL Server 2016 或更新）");
    }

    /// <summary>#5 建库权限：任一为 1 → Ok；全 0 → Error（自动建库）/ Info（使用已有库）。</summary>
    /// <param name="dbCreator">IS_SRVROLEMEMBER('dbcreator')。</param>
    /// <param name="sysAdmin">IS_SRVROLEMEMBER('sysadmin')。</param>
    /// <param name="createAnyDatabase">HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE')。</param>
    /// <param name="initMode">见 <see cref="DbProbeInitModes"/>。</param>
    public static DbProbeVerdict EvaluateCreateDbPermission(
        bool dbCreator, bool sysAdmin, bool createAnyDatabase, string? initMode)
    {
        if (dbCreator || sysAdmin || createAnyDatabase)
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "有", "具备建库权限");
        }

        if (string.Equals(initMode, DbProbeInitModes.UseExisting, StringComparison.OrdinalIgnoreCase))
        {
            return new DbProbeVerdict(
                DbProbeLevels.Info,
                "无",
                "当前账号没有新建数据库的权限（使用已有库不需要建库权限）");
        }

        return new DbProbeVerdict(
            DbProbeLevels.Error,
            "无",
            "当前账号没有新建数据库的权限。可以改用【使用已有库】，或请数据库管理员授予建库权限。");
    }

    /// <summary>#6 目标库是否已存在：恒 Info（仅提示语不同）。</summary>
    /// <param name="exists">DB_ID(@db) 是否非空。</param>
    /// <param name="database">库名。</param>
    public static DbProbeVerdict EvaluateDatabaseExists(bool exists, string database) =>
        exists
            ? new DbProbeVerdict(
                DbProbeLevels.Info,
                "已存在",
                $"数据库 {database} 已存在。下一步只会执行结构升级，不会删除已有数据。")
            : new DbProbeVerdict(
                DbProbeLevels.Info,
                "不存在",
                $"数据库 {database} 不存在，可以自动新建。");

    /// <summary>#7 库内权限：库不存在 → Ok 跳过；存在且 db_owner 或建表权限 → Ok；全无 → Error。</summary>
    /// <param name="databaseExists">目标库是否存在。</param>
    /// <param name="dbOwner">IS_MEMBER('db_owner')。</param>
    /// <param name="canCreateTable">HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE')。</param>
    /// <param name="database">库名。</param>
    public static DbProbeVerdict EvaluateDbOwnerPermission(
        bool databaseExists, bool dbOwner, bool canCreateTable, string database)
    {
        if (!databaseExists)
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "跳过", "新库，建库后自动授权");
        }

        if (dbOwner || canCreateTable)
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "有", "库内权限满足（db_owner / 建表权限）");
        }

        return new DbProbeVerdict(
            DbProbeLevels.Error,
            "无",
            $"当前账号对数据库 {database} 的权限不足，结构升级会失败。请授予该账号此库的完整管理权限（db_owner）。");
    }

    /// <summary>#8 磁盘空间：剩余 &lt; 2GB → Warn；≥ 2GB → Ok。</summary>
    /// <param name="drive">盘符（如 <c>D:</c>）。</param>
    /// <param name="freeBytes">剩余字节数。</param>
    public static DbProbeVerdict EvaluateDiskSpace(string? drive, long freeBytes)
    {
        var driveLabel = string.IsNullOrWhiteSpace(drive) ? "(未知盘符)" : drive.Trim();
        var gigabytes = (freeBytes / 1024d / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture);
        if (freeBytes < MinimumDiskFreeBytes)
        {
            return new DbProbeVerdict(
                DbProbeLevels.Warn,
                $"{driveLabel} 剩余 {gigabytes}GB（建议 ≥ 2GB）",
                $"数据目录所在磁盘 {driveLabel} 剩余 {gigabytes} GB，建议至少保留 2GB（数据会持续增长）。");
        }

        return new DbProbeVerdict(DbProbeLevels.Ok, $"{driveLabel} 剩余 {gigabytes}GB", "磁盘空间充足");
    }

    /// <summary>#9 排序规则：库存在 → 比对实际值；库不存在 → 看实例是否支持推荐 collation。</summary>
    /// <param name="databaseExists">库是否存在。</param>
    /// <param name="actualCollation">DATABASEPROPERTYEX(...,'Collation')（库存在时）。</param>
    /// <param name="instanceSupportsRecommended">sys.fn_helpcollations() 是否含推荐值（库不存在时）。</param>
    public static DbProbeVerdict EvaluateCollation(
        bool databaseExists, string? actualCollation, bool instanceSupportsRecommended)
    {
        if (databaseExists)
        {
            var actual = string.IsNullOrWhiteSpace(actualCollation) ? "(未知)" : actualCollation.Trim();
            return string.Equals(actual, RecommendedCollation, StringComparison.OrdinalIgnoreCase)
                ? new DbProbeVerdict(DbProbeLevels.Ok, actual, $"排序规则符合推荐值 {RecommendedCollation}")
                : new DbProbeVerdict(
                    DbProbeLevels.Warn,
                    actual,
                    $"当前排序规则 {actual} 与推荐值 {RecommendedCollation} 不同（不影响基础功能，核对后继续）");
        }

        return instanceSupportsRecommended
            ? new DbProbeVerdict(DbProbeLevels.Ok, RecommendedCollation, $"实例支持推荐排序规则 {RecommendedCollation}")
            : new DbProbeVerdict(
                DbProbeLevels.Warn,
                "实例默认排序规则",
                $"实例不支持推荐排序规则 {RecommendedCollation}，建库将回退实例默认排序规则（不影响基础功能，核对后继续）");
    }

    /// <summary>#10 加密/TLS：加密可连 → Ok；仅明文可连 → Warn；都失败 → 不阻断（Info，错误由 #2 报）。</summary>
    /// <param name="encryptedOk">Encrypt=True 连接成功。</param>
    /// <param name="plaintextOk">Encrypt=False 连接成功。</param>
    public static DbProbeVerdict EvaluateTls(bool encryptedOk, bool plaintextOk)
    {
        if (encryptedOk)
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "已加密连接", "加密连接正常");
        }

        if (plaintextOk)
        {
            return new DbProbeVerdict(
                DbProbeLevels.Warn,
                "明文连接",
                "服务器不支持加密连接，将以明文连接（内网可接受；跨网段请升级服务器证书）");
        }

        return new DbProbeVerdict(DbProbeLevels.Info, "未检测", "未检测（连接失败）");
    }

    /// <summary>#11 RCSI 现状：库存在且 =0 → Warn；=1 → Ok；库不存在 → Ok（新库将开启）。</summary>
    /// <param name="databaseExists">库是否存在。</param>
    /// <param name="rcsiOn">is_read_committed_snapshot_on（库存在时）。</param>
    public static DbProbeVerdict EvaluateRcsi(bool databaseExists, bool? rcsiOn)
    {
        if (!databaseExists)
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "不存在", "新库将开启读已提交快照（RCSI）");
        }

        if (rcsiOn == true)
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "1", "已开启读已提交快照（RCSI）");
        }

        return new DbProbeVerdict(
            DbProbeLevels.Warn,
            "0",
            "该数据库未开启“读已提交快照”，报表查询可能卡住划单。建议开启（开启时会短暂独占数据库，约几秒）。");
    }

    /// <summary>#12 恢复模式现状：FULL → Warn；SIMPLE → Ok；库不存在 → Ok（新库将设 SIMPLE）。</summary>
    /// <param name="databaseExists">库是否存在。</param>
    /// <param name="recoveryModelDesc">recovery_model_desc（库存在时）。</param>
    public static DbProbeVerdict EvaluateRecoveryMode(bool databaseExists, string? recoveryModelDesc)
    {
        if (!databaseExists)
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "不存在", "新库将设为简单恢复模式（SIMPLE）");
        }

        var desc = recoveryModelDesc?.Trim().ToUpperInvariant();
        if (desc == "SIMPLE")
        {
            return new DbProbeVerdict(DbProbeLevels.Ok, "SIMPLE", "恢复模式为简单模式（SIMPLE）");
        }

        if (desc == "FULL")
        {
            return new DbProbeVerdict(
                DbProbeLevels.Warn,
                "FULL",
                "该数据库是完整恢复模式（FULL）。若没有配置日志备份，日志文件会一直变大。建议改成简单模式（SIMPLE）或确认已配置日志备份。");
        }

        return new DbProbeVerdict(
            DbProbeLevels.Warn,
            string.IsNullOrWhiteSpace(recoveryModelDesc) ? "(未知)" : recoveryModelDesc.Trim(),
            $"该数据库恢复模式为 {recoveryModelDesc}，建议改成简单模式（SIMPLE）或确认已配置日志备份。");
    }

    /// <summary>Provider=Sqlite 第 1 项：目录不可写 → Error；可写但空间 &lt; 2GB → Warn；否则 Ok。</summary>
    /// <param name="path">SQLite 库文件完整路径。</param>
    /// <param name="directoryWritable">目标目录（或其最近存在的上级目录）是否可写。</param>
    /// <param name="freeBytes">目标盘剩余字节（null = 未取到，不报空间 Warn）。</param>
    public static DbProbeVerdict EvaluateSqlitePathWritable(string path, bool directoryWritable, long? freeBytes)
    {
        if (!directoryWritable)
        {
            var directory = Path.GetDirectoryName(path);
            return new DbProbeVerdict(
                DbProbeLevels.Error,
                "不可写",
                $"数据库目录不可写：{directory}。请检查目录权限或更换数据库文件位置。");
        }

        if (freeBytes is { } bytes && bytes < MinimumDiskFreeBytes)
        {
            var drive = Path.GetPathRoot(path) ?? string.Empty;
            var gigabytes = (bytes / 1024d / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture);
            return new DbProbeVerdict(
                DbProbeLevels.Warn,
                $"{drive} 剩余 {gigabytes}GB（建议 ≥ 2GB）",
                $"数据目录所在磁盘 {drive} 剩余 {gigabytes} GB，建议至少保留 2GB（数据会持续增长）。");
        }

        return new DbProbeVerdict(DbProbeLevels.Ok, "可写", "数据库目录可写，空间充足");
    }

    /// <summary>Provider=Sqlite 第 2 项：库文件存在与否（恒 Info）。</summary>
    /// <param name="exists">文件是否存在。</param>
    public static DbProbeVerdict EvaluateSqliteDbExists(bool exists) =>
        exists
            ? new DbProbeVerdict(DbProbeLevels.Info, "已存在", "数据库文件已存在，将执行结构升级。")
            : new DbProbeVerdict(DbProbeLevels.Info, "不存在", "数据库文件不存在，将自动新建。");
}

/// <summary>
/// 12 项检测请求校验（§11.6 的 <c>VALIDATION_FAILED</c> + <c>Reason</c> 闭集；端点与 WPF 工具共用同一份）。
/// </summary>
public static class DbProbeRequestValidator
{
    /// <summary>Reason：Provider 缺 / 非 Sqlite|SqlServer。</summary>
    public const string ProviderInvalid = "ProviderInvalid";

    /// <summary>Reason：Server 缺 / 超长（≤ 256）。</summary>
    public const string ServerRequired = "ServerRequired";

    /// <summary>Reason：Database 缺。</summary>
    public const string DatabaseRequired = "DatabaseRequired";

    /// <summary>Reason：Database 不满足 <c>^[A-Za-z_][A-Za-z0-9_]{0,63}$</c>。</summary>
    public const string DatabaseNameInvalid = "DatabaseNameInvalid";

    /// <summary>Reason：AuthMode 非 SqlLogin|Windows。</summary>
    public const string AuthModeInvalid = "AuthModeInvalid";

    /// <summary>Reason：SqlLogin 缺 User / 超长（≤ 128）。</summary>
    public const string UserRequired = "UserRequired";

    /// <summary>Reason：SqlLogin 且 Password 为 null（空串允许）。</summary>
    public const string PasswordRequired = "PasswordRequired";

    /// <summary>Reason：SqlitePath 非法（超长 / 非法字符 / 以目录分隔符结尾）。</summary>
    public const string SqlitePathInvalid = "SqlitePathInvalid";

    /// <summary>Server 长度上限（同 §10.2）。</summary>
    public const int MaxServerLength = 256;

    /// <summary>User 长度上限（同 §10.2）。</summary>
    public const int MaxUserLength = 128;

    /// <summary>SqlitePath 长度上限（同 §10.2）。</summary>
    public const int MaxSqlitePathLength = 512;

    private static readonly Regex DatabaseNamePattern = new(
        @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>校验请求；返回 <see langword="null"/> = 通过，否则为 §11.6 的 <c>Reason</c>。</summary>
    /// <param name="request">请求。</param>
    public static string? Validate(DbProbeRequest? request)
    {
        if (request is null)
        {
            return ProviderInvalid;
        }

        var provider = request.Provider?.Trim();
        if (string.IsNullOrEmpty(provider)
            || (!string.Equals(provider, KdsApiProviderNames.SqlServer, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(provider, KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase)))
        {
            return ProviderInvalid;
        }

        if (string.Equals(provider, KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase))
        {
            var path = request.SqlitePath?.Trim();
            if (!string.IsNullOrEmpty(path))
            {
                if (path.Length > MaxSqlitePathLength
                    || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0
                    || path.EndsWith('\\')
                    || path.EndsWith('/')
                    || string.IsNullOrWhiteSpace(Path.GetFileName(path)))
                {
                    return SqlitePathInvalid;
                }
            }

            return null;
        }

        var server = request.Server?.Trim();
        if (string.IsNullOrEmpty(server) || server.Length > MaxServerLength)
        {
            return ServerRequired;
        }

        var database = request.Database?.Trim();
        if (string.IsNullOrEmpty(database))
        {
            return DatabaseRequired;
        }

        if (!DatabaseNamePattern.IsMatch(database))
        {
            return DatabaseNameInvalid;
        }

        var authMode = request.AuthMode?.Trim();
        if (string.IsNullOrEmpty(authMode)
            || (!string.Equals(authMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(authMode, DbAuthModes.Windows, StringComparison.OrdinalIgnoreCase)))
        {
            return AuthModeInvalid;
        }

        if (string.Equals(authMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase))
        {
            var user = request.User?.Trim();
            if (string.IsNullOrEmpty(user) || user.Length > MaxUserLength)
            {
                return UserRequired;
            }

            if (request.Password is null)
            {
                return PasswordRequired;
            }
        }

        return null;
    }
}
