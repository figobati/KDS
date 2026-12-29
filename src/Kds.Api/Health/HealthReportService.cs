namespace Kds.Api.Health;

using System.Globalization;
using System.Text;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 统一健康检查 CSV 报告（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.4 / §13 B81–B82 / §14 卡7）：
/// <c>GET /api/Admin/Health/SelfCheck/Report?format=csv</c> 的数据准备 + 流式 CSV 写出 + 留痕 <c>OperationLog</c>。
/// </summary>
/// <remarks>
/// <para>
/// 报告数据 = <see cref="HealthSelfCheckAggregator.BuildAsync"/> 实时结果（与 <c>GET /api/Admin/Health/SelfCheck</c>、
/// 诊断包 <c>health.json</c> 同源），不落表（§12：无 <c>SelfCheckReport</c> 表）。
/// </para>
/// <para>
/// <b>留痕特例</b>：导出是 <c>GET</c>，但会写 1 行 <c>OperationLog(Action="SelfCheckReport", Result="Success",
/// AfterState="E:{e};W:{w}", Remark="format:csv")</c>（与 <c>DiagnosticsExport</c> 一致——签收动作需可追溯）。
/// 非法格式（<c>format=pdf</c> 等）在端点层已返回 400，**不写** <c>OperationLog</c>（B82）。
/// </para>
/// </remarks>
public sealed class HealthReportService
{
    /// <summary><c>OperationLog.Action</c> 值（附录 B）。</summary>
    public const string ActionName = "SelfCheckReport";

    /// <summary>报告格式 <c>csv</c>（本期唯一支持格式，§8.4 / D15）。</summary>
    public const string FormatCsv = "csv";

    /// <summary>写 <c>OperationLog.Remark</c> 的值。</summary>
    public const string RemarkFormatCsv = "format:csv";

    /// <summary>留痕行 <c>OperationLog.Result</c> 值。</summary>
    public const string ResultSuccess = "Success";

    /// <summary>CSV 列头（类别,级别,代码,说明；代码列保留给实施排查，§8.4）。</summary>
    public const string CsvHeader = "类别,级别,代码,说明";

    /// <summary>CSV 流式写出时的换行符（§8.4：UTF-8 BOM + CRLF）。</summary>
    public const string CsvLineEnding = "\r\n";

    /// <summary>每写 N 行 flush 一次（§8.4：每 100 行 flush）。</summary>
    public const int FlushEveryRows = 100;

    /// <summary>签收末行（打印后手签，§8.4）。</summary>
    public const string SignOffLine = "#签收,门店负责人：____________,日期：____________";

    private readonly KdsDbContext _db;
    private readonly KdsApiOptions _apiOptions;
    private readonly TimeProvider _clock;
    private readonly HealthSelfCheckAggregator _healthSelfCheck;
    private readonly ILogger<HealthReportService> _logger;

    /// <summary>构造（scoped，与请求同 <see cref="KdsDbContext"/> 及健康检查聚合器）。</summary>
    /// <param name="db">主库上下文（读 <c>StoreConfig.StoreName</c> + 写留痕 <c>OperationLog</c>）。</param>
    /// <param name="apiOptions">宿主参数（StoreId 兜底）。</param>
    /// <param name="clock">Master 时钟（导出时间）。</param>
    /// <param name="healthSelfCheck">统一健康检查聚合器（同源）。</param>
    /// <param name="logger">日志。</param>
    public HealthReportService(
        KdsDbContext db,
        KdsApiOptions apiOptions,
        TimeProvider clock,
        HealthSelfCheckAggregator healthSelfCheck,
        ILogger<HealthReportService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(apiOptions);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(healthSelfCheck);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _apiOptions = apiOptions;
        _clock = clock;
        _healthSelfCheck = healthSelfCheck;
        _logger = logger;
    }

    /// <summary>
    /// 准备报告内容：实时跑统一健康检查 → 统计 Error/Warn/Info/Item 计数 → 写 1 行留痕 <c>OperationLog</c>。
    /// </summary>
    /// <param name="operatorName">当前登录账号（写 <c>OperationLog.OperatorName</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>报告结果（含 8 类条目与计数，供端点写响应头与 CSV）。</returns>
    public async Task<HealthReportResult> PrepareAsync(
        string operatorName,
        CancellationToken cancellationToken = default)
    {
        var now = _clock.GetLocalNow();
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var health = await _healthSelfCheck.BuildAsync(cancellationToken).ConfigureAwait(false);
        var errors = health.Categories.Sum(category => category.Errors);
        var warnings = health.Categories.Sum(category => category.Warnings);
        var itemCount = health.Categories.Sum(category => category.Items.Count);
        var infoCount = health.Categories.Sum(category =>
            category.Items.Count(item => item.Level == Maintenance.MaintenanceSelfCheckLevels.Info));

        var exportedAt = TruncateToSeconds(now);
        var storeId = string.IsNullOrWhiteSpace(storeConfig?.StoreId) ? _apiOptions.StoreId : storeConfig!.StoreId;
        var storeName = string.IsNullOrWhiteSpace(storeConfig?.StoreName) ? storeId : storeConfig!.StoreName;
        var result = new HealthReportResult(
            health,
            $"selfcheck-report-{exportedAt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.csv",
            exportedAt,
            storeName,
            errors,
            warnings,
            infoCount,
            itemCount);

        await WriteAuditAsync(storeConfig, storeId, operatorName, now, errors, warnings, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// 把报告写成 CSV 流（§8.4）：UTF-8 BOM + CRLF；4 行 <c>#</c> 元信息 + 列头 + 8 类条目 + <c>#签收</c> 末行；
    /// 逐条写、每 100 行 flush（≤500 行内存 O(1)）。
    /// </summary>
    /// <param name="output">响应流。</param>
    /// <param name="result">报告结果。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task WriteCsvAsync(
        Stream output,
        HealthReportResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(result);

        await using var writer = new StreamWriter(
            output,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            leaveOpen: true)
        {
            NewLine = CsvLineEnding,
        };

        var written = 0;
        async Task WriteLineAsync(string line)
        {
            await writer.WriteLineAsync(line).ConfigureAwait(false);
            written++;
            if (written % FlushEveryRows == 0)
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await WriteLineAsync("#KDS 自检报告").ConfigureAwait(false);
        await WriteLineAsync(
            "#导出时间," + result.ExportedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await WriteLineAsync("#门店," + CsvEscape(result.StoreName)).ConfigureAwait(false);
        await WriteLineAsync(
            $"#汇总,Error={result.ErrorCount},Warn={result.WarnCount},Info={result.InfoCount}").ConfigureAwait(false);
        await WriteLineAsync(CsvHeader).ConfigureAwait(false);

        foreach (var category in result.Health.Categories)
        {
            foreach (var item in category.Items)
            {
                var line = string.Join(
                    ",",
                    CsvEscape(item.Category),
                    CsvEscape(item.Level),
                    CsvEscape(item.Code),
                    CsvEscape(item.Detail ?? string.Empty));
                await WriteLineAsync(line).ConfigureAwait(false);
            }
        }

        await WriteLineAsync(SignOffLine).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteAuditAsync(
        StoreConfig? storeConfig,
        string storeId,
        string operatorName,
        DateTimeOffset now,
        int errors,
        int warnings,
        CancellationToken cancellationToken)
    {
        var startHour = storeConfig?.BusinessDayStartHour ?? 6;
        var writtenAt = TruncateToSeconds(now);
        _db.OperationLogs.Add(new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            OperatorName = string.IsNullOrWhiteSpace(operatorName) ? "Admin" : operatorName,
            Action = ActionName,
            IsUndoable = false,
            Result = ResultSuccess,
            Remark = RemarkFormatCsv,
            AfterState = $"E:{errors};W:{warnings}",
            BusinessDate = BusinessDay.BusinessDateOf(writtenAt, startHour),
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogDebug(
            "健康自检报告导出留痕：Action={Action} Errors={Errors} Warnings={Warnings}",
            ActionName,
            errors,
            warnings);
    }

    /// <summary>CSV 转义：含 <c>,</c> / <c>"</c> / <c>\r</c> / <c>\n</c> 或首尾空白 → 双引号包裹 + 内部 <c>"</c> 双写。</summary>
    private static string CsvEscape(string field)
    {
        if (field.Length == 0)
        {
            return field;
        }

        var needsQuote = field.IndexOfAny([',', '"', '\r', '\n']) >= 0
            || char.IsWhiteSpace(field[0])
            || char.IsWhiteSpace(field[^1]);
        return needsQuote
            ? "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : field;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(value.Offset);
    }
}

/// <summary>健康自检 CSV 报告结果（<see cref="HealthReportService.PrepareAsync"/> 产出；端点据此写响应头与 CSV）。</summary>
/// <param name="Health">统一健康检查结果（固定 8 类）。</param>
/// <param name="FileName">下载文件名（<c>selfcheck-report-{yyyyMMdd-HHmmss}.csv</c>）。</param>
/// <param name="ExportedAt">导出时间（本地时间带时区，秒级）。</param>
/// <param name="StoreName">门店名（<c>StoreConfig.StoreName</c>；缺省回退 StoreId）。</param>
/// <param name="ErrorCount">Error 级条目总数（= <c>X-Kds-ErrorCount</c>）。</param>
/// <param name="WarnCount">Warn 级条目总数（= <c>X-Kds-WarnCount</c>）。</param>
/// <param name="InfoCount">Info 级条目总数（仅进 <c>#汇总</c>）。</param>
/// <param name="ItemCount">条目总数（= <c>X-Kds-ItemCount</c>，CSV 数据行数）。</param>
public sealed record HealthReportResult(
    HealthSelfCheckResponse Health,
    string FileName,
    DateTimeOffset ExportedAt,
    string StoreName,
    int ErrorCount,
    int WarnCount,
    int InfoCount,
    int ItemCount);
