namespace Kds.Api.Config;

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Kds.Api.Configuration;
using Kds.Api.Diagnostics;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 配置快照导出结果（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §9.2 / §13 B121）。
/// </summary>
/// <param name="FileName">下载文件名（<c>ConfigSnapshot-{StoreId}-{yyyyMMdd-HHmmss}.json</c>）。</param>
/// <param name="Content">UTF-8（无 BOM）JSON 字节。</param>
/// <param name="StoreId">快照内 <c>StoreId</c>。</param>
/// <param name="ExportedAt">导出时刻（秒级带时区）。</param>
public sealed record ConfigSnapshotExport(string FileName, byte[] Content, string StoreId, DateTimeOffset ExportedAt);

/// <summary>
/// 配置快照导出服务（设计 §9.2：导出本期做；**导入本期不做**，Q9）。
/// <para>
/// 只读导出（<c>GET /api/Admin/Config/Snapshot/Export</c>；不写 <c>OperationLog</c>）：
/// 输出 <c>SnapshotVersion</c> / <c>StoreId</c> / <c>ExportedAt</c> + 配置表全量
/// （<c>StoreConfig</c> / <c>Stations</c> / <c>TerminalConfigs</c> / <c>TerminalPanes</c> / <c>PrintRules</c> /
/// <c>PrintTemplates</c> / <c>Workflows</c> / <c>DishTypes</c> / <c>DishItems</c> / <c>DiningTables</c> / <c>ScreenLangPacks</c>）。
/// </para>
/// <para>
/// <b>敏感处理</b>（§9.2）：导出前**显式删列**（不靠正则）——<c>TerminalConfig.DeviceKey</c> 与
/// <c>StoreConfig.HqStoreToken</c> 整键移除（键名不存在）；<c>HqEndpoint</c> userinfo 剥离；随后用
/// <see cref="DiagnosticsRedaction.RedactNode"/> 按敏感键名规则兜底再扫一遍（命中 <c>***</c>）。
/// 不导出订单 / 明细 / 日志 / 打印任务 / 账号 / 会话 / 语音模板；不导出 <c>connection.json</c> / 连接串 / 密码。
/// </para>
/// </summary>
public sealed class ConfigSnapshotService
{
    /// <summary>快照版本（§9.2 固定 <c>1.0</c>）。</summary>
    public const string SnapshotVersion = "1.0";

    /// <summary>时间输出格式（ISO 8601 带时区、秒级）。</summary>
    public const string Iso8601SecondsFormat = "yyyy-MM-ddTHH:mm:sszzz";

    /// <summary>导出文件名时间戳格式（<c>yyyyMMdd-HHmmss</c>）。</summary>
    public const string FileTimestampFormat = "yyyyMMdd-HHmmss";

    private static readonly JsonSerializerOptions SnapshotJsonOptions = CreateJsonOptions();

    private readonly KdsDbContext _db;
    private readonly KdsApiOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<ConfigSnapshotService> _logger;

    /// <summary>构造（scoped，与请求同 <see cref="KdsDbContext"/>）。</summary>
    /// <param name="db">主库上下文（只读查询）。</param>
    /// <param name="options">宿主参数（<c>StoreId</c> 兜底与连接串已知秘密）。</param>
    /// <param name="clock">Master 时钟（导出时间）。</param>
    /// <param name="logger">日志。</param>
    public ConfigSnapshotService(
        KdsDbContext db,
        KdsApiOptions options,
        TimeProvider clock,
        ILogger<ConfigSnapshotService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _options = options;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>导出配置快照（只读、无副作用、不写 <c>OperationLog</c>）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>文件名 + UTF-8（无 BOM）JSON 字节 + 门店标识 + 导出时刻。</returns>
    public async Task<ConfigSnapshotExport> ExportAsync(CancellationToken cancellationToken = default)
    {
        // 只读数据源：逐表 1 次批量读（禁 N+1）；不查订单 / 日志 / 打印任务 / 账号 / 会话 / 语音模板。
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var stations = await _db.Stations
            .AsNoTracking()
            .OrderBy(station => station.SortOrder)
            .ThenBy(station => station.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var terminals = await _db.TerminalConfigs
            .AsNoTracking()
            .OrderBy(terminal => terminal.TerminalCode)
            .ThenBy(terminal => terminal.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var panes = await _db.TerminalPanes
            .AsNoTracking()
            .OrderBy(pane => pane.TerminalId)
            .ThenBy(pane => pane.PaneIndex)
            .ThenBy(pane => pane.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var printRules = await _db.PrintRules
            .AsNoTracking()
            .OrderBy(rule => rule.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var printTemplates = await _db.PrintTemplates
            .AsNoTracking()
            .OrderBy(template => template.TemplateKind)
            .ThenBy(template => template.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var workflows = await _db.Workflows
            .AsNoTracking()
            .OrderBy(workflow => workflow.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dishTypes = await _db.DishTypes
            .AsNoTracking()
            .OrderBy(type => type.SortOrder)
            .ThenBy(type => type.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dishItems = await _db.DishItems
            .AsNoTracking()
            .OrderBy(item => item.ItemCode)
            .ThenBy(item => item.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var diningTables = await _db.DiningTables
            .AsNoTracking()
            .OrderBy(table => table.SortOrder)
            .ThenBy(table => table.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var screenLangPacks = await _db.ScreenLangPacks
            .AsNoTracking()
            .OrderBy(pack => pack.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var exportedAt = TruncateToSeconds(_clock.GetLocalNow());
        var storeId = string.IsNullOrWhiteSpace(storeConfig?.StoreId) ? _options.StoreId : storeConfig!.StoreId;

        var snapshot = new JsonObject
        {
            ["SnapshotVersion"] = SnapshotVersion,
            ["StoreId"] = storeId,
            ["ExportedAt"] = exportedAt.ToString(Iso8601SecondsFormat, CultureInfo.InvariantCulture),
            ["StoreConfig"] = BuildStoreConfigNode(storeConfig),
            ["Stations"] = ToJsonArray(stations),
            ["TerminalConfigs"] = ToJsonArray(terminals, node => node.Remove("DeviceKey")),
            ["TerminalPanes"] = ToJsonArray(panes),
            ["PrintRules"] = ToJsonArray(printRules),
            ["PrintTemplates"] = ToJsonArray(printTemplates),
            ["Workflows"] = ToJsonArray(workflows),
            ["DishTypes"] = ToJsonArray(dishTypes),
            ["DishItems"] = ToJsonArray(dishItems),
            ["DiningTables"] = ToJsonArray(diningTables),
            ["ScreenLangPacks"] = ToJsonArray(screenLangPacks),
        };

        // 敏感兜底（§9.2）：按 DiagnosticsRedaction 键名规则再扫一遍（命中 → "***"）；
        // 已知秘密值（HqStoreToken / DeviceKey / HqEndpoint userinfo / 连接串口令）精确替换。
        var secrets = DiagnosticsRedaction.CollectKnownSecrets(storeConfig, terminals, _options.ConnectionString);
        DiagnosticsRedaction.RedactNode(snapshot, secrets);

        var content = JsonSerializer.SerializeToUtf8Bytes(snapshot, SnapshotJsonOptions);
        var fileName = $"ConfigSnapshot-{storeId}-{exportedAt.ToString(FileTimestampFormat, CultureInfo.InvariantCulture)}.json";

        _logger.LogInformation(
            "配置快照导出：StoreId={StoreId} ExportedAt={ExportedAt} Bytes={Bytes}",
            storeId,
            exportedAt.ToString(Iso8601SecondsFormat, CultureInfo.InvariantCulture),
            content.Length);

        return new ConfigSnapshotExport(fileName, content, storeId, exportedAt);
    }

    private static JsonNode BuildStoreConfigNode(StoreConfig? storeConfig)
    {
        if (storeConfig is null)
        {
            return new JsonObject();
        }

        var node = JsonSerializer.SerializeToNode(storeConfig, SnapshotJsonOptions)?.AsObject() ?? new JsonObject();

        // 显式删列（§9.2）：HqStoreToken 整键移除（不靠正则），其余敏感键名交由 RedactNode 兜底置 ***。
        node.Remove(nameof(StoreConfig.HqStoreToken));
        return node;
    }

    private static JsonArray ToJsonArray<T>(IReadOnlyList<T> rows, Action<JsonObject>? transform = null)
    {
        var array = new JsonArray();
        foreach (var row in rows)
        {
            var node = JsonSerializer.SerializeToNode(row, SnapshotJsonOptions)?.AsObject();
            if (node is null)
            {
                continue;
            }

            transform?.Invoke(node);
            array.Add(node);
        }

        return array;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = null,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new Iso8601SecondsDateTimeOffsetConverter());
        return options;
    }

    /// <summary>DateTimeOffset → ISO 8601 带时区秒级字符串（<c>yyyy-MM-ddTHH:mm:sszzz</c>，§9.2）。</summary>
    private sealed class Iso8601SecondsDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => DateTimeOffset.Parse(reader.GetString() ?? string.Empty, CultureInfo.InvariantCulture);

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString(Iso8601SecondsFormat, CultureInfo.InvariantCulture));
    }
}
