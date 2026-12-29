namespace Kds.Api.Contracts;

using Kds.Infrastructure.Setup;

/// <summary>
/// <c>POST /api/Admin/Setup/TestDb</c> 请求体（设计 <c>routing-selfcheck-and-dbsetup.md</c> §11.6；PascalCase）。
/// </summary>
/// <remarks>
/// 字段全部可选（校验交给 <see cref="DbProbeRequestValidator"/> 统一返回 §11.6 的 <c>Reason</c>）；
/// <see cref="Password"/> 是明文，只在内存里用于本次连接探测：不落日志、不回显、不入 <c>OperationLog</c>、不写 <c>connection.json</c>。
/// </remarks>
public sealed record SetupTestDbRequest
{
    /// <summary>数据库类型：<c>SqlServer</c> / <c>Sqlite</c>。</summary>
    public string? Provider { get; init; }

    /// <summary>服务器（<c>主机\实例名</c> / <c>主机,端口</c>）。</summary>
    public string? Server { get; init; }

    /// <summary>数据库名。</summary>
    public string? Database { get; init; }

    /// <summary>认证方式：<c>SqlLogin</c> / <c>Windows</c>。</summary>
    public string? AuthMode { get; init; }

    /// <summary>用户名（SqlLogin 必填）。</summary>
    public string? User { get; init; }

    /// <summary>明文密码（SqlLogin 必填；空串允许，null → <c>PasswordRequired</c>）。</summary>
    public string? Password { get; init; }

    /// <summary>加密连接（缺省 true）。</summary>
    public bool Encrypt { get; init; } = true;

    /// <summary>信任服务器证书（仅测试环境；缺省 false）。</summary>
    public bool TrustServerCertificate { get; init; }

    /// <summary>SQLite 库文件路径（Provider=Sqlite 可空 = 缺省 <c>&lt;DataRoot&gt;\data\kds.db</c>）。</summary>
    public string? SqlitePath { get; init; }

    /// <summary>转成基础设施层探测请求（同一组字段，不改语义）。</summary>
    public DbProbeRequest ToProbeRequest() => new()
    {
        Provider = Provider,
        Server = Server,
        Database = Database,
        AuthMode = AuthMode,
        User = User,
        Password = Password,
        Encrypt = Encrypt,
        TrustServerCertificate = TrustServerCertificate,
        SqlitePath = SqlitePath,
    };
}

/// <summary>
/// <c>POST /api/Admin/Setup/TestDb</c> 响应（<c>Success(Item)</c> 信封，§11.6）。
/// </summary>
/// <param name="ErrorCode">成功恒 <c>OK</c>。</param>
/// <param name="Item">12 项检测报告（SqlServer 12 项；Sqlite 2 项）。</param>
public sealed record SetupTestDbResponse(string ErrorCode, DbProbeReport Item);
