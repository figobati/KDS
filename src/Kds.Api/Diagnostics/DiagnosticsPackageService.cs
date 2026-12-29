namespace Kds.Api.Diagnostics;

using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dapper;
using Kds.Api.Archive;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
using Kds.Api.Hosting;
using Kds.Api.Maintenance;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// <c>GET /api/Admin/Diagnostics/Package</c> 服务（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.3 / §10.4）：
/// 同步生成内存 ZIP（≤50MB，超限截断并在 <c>manifest.txt</c> 标 <c>TRUNCATED: size-limit</c>）。
/// </summary>
/// <remarks>
/// 内容：<c>logs/{cat}/kds-{cat}-{yyyyMMdd}[-seq].log</c>（最近 3 个自然日，单文件截前 10MB）、
/// <c>health.json</c>（与 <c>Health/SelfCheck</c> 同构）、<c>config-snapshot.json</c>（StoreConfig 全列 +
/// TerminalConfig 全列 + Station 摘要，二次脱敏）、<c>db-meta.json</c>（Db/Status 同构 + 8 表 COUNT）、
/// <c>manifest.txt</c>（版本 / OS / RuntimeProfile / Engine / Port / 导出时刻 / 终端清单 / TRUNCATED / 文件清单）。
/// 不含 <c>connection.json</c> / 密码 / PIN；打包时二次脱敏（§10.4 / C16）。
/// </remarks>
public sealed class DiagnosticsPackageService
{
    /// <summary>诊断包上限（50MB）。</summary>
    public const long MaxPackageBytes = 50L * 1024 * 1024;

    /// <summary>单日志文件截断上限（10MB）。</summary>
    public const long MaxLogFileBytes = 10L * 1024 * 1024;

    /// <summary>ZIP 头/目录等开销预留（避免预算内数据压出 >50MB）。</summary>
    private const long PackageOverheadReserveBytes = 256L * 1024;

    /// <summary>manifest 预留。</summary>
    private const long ManifestReserveBytes = 64L * 1024;

    private const int RecentLogDays = 3;

    private static readonly string[] CountedTables =
    [
        "OrderHeader", "OrderDetail", "OperationLog", "EventLog",
        "OutboxMessage", "ArchiveVolume", "DailyStoreStat", "DailyDimStat",
    ];

    private static readonly string[] LogCategories = ["app", "http", "print", "db", "crash"];

    private static readonly Regex LogFileNamePattern = new(
        @"^kds-(?<cat>app|http|print|db|crash)-(?<date>\d{8})(?:-(?<seq>\d+))?\.log$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions SnapshotJsonOptions = CreateJsonOptions();

    private readonly KdsDbContext _db;
    private readonly KdsApiOptions _apiOptions;
    private readonly TimeProvider _clock;
    private readonly VoiceSelfCheckService _voiceSelfCheck;
    private readonly ArchiveSelfCheckService _archiveSelfCheck;
    private readonly MaintenanceSelfCheckService _maintenanceSelfCheck;
    private readonly CrossDayScanService _crossDayScan;
    private readonly DbStatusService _dbStatus;
    private readonly ILogger<DiagnosticsPackageService> _logger;

    /// <summary>构造（scoped，与请求同 <see cref="KdsDbContext"/> 及 selfcheck 服务）。</summary>
    /// <param name="db">主库上下文。</param>
    /// <param name="apiOptions">宿主参数。</param>
    /// <param name="clock">Master 时钟。</param>
    /// <param name="voiceSelfCheck">Voice 自检。</param>
    /// <param name="archiveSelfCheck">Archive 自检。</param>
    /// <param name="maintenanceSelfCheck">Logs / Database 自检。</param>
    /// <param name="crossDayScan">CrossDay 自检。</param>
    /// <param name="dbStatus">Db/Status 服务。</param>
    /// <param name="logger">日志。</param>
    public DiagnosticsPackageService(
        KdsDbContext db,
        KdsApiOptions apiOptions,
        TimeProvider clock,
        VoiceSelfCheckService voiceSelfCheck,
        ArchiveSelfCheckService archiveSelfCheck,
        MaintenanceSelfCheckService maintenanceSelfCheck,
        CrossDayScanService crossDayScan,
        DbStatusService dbStatus,
        ILogger<DiagnosticsPackageService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(apiOptions);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(voiceSelfCheck);
        ArgumentNullException.ThrowIfNull(archiveSelfCheck);
        ArgumentNullException.ThrowIfNull(maintenanceSelfCheck);
        ArgumentNullException.ThrowIfNull(crossDayScan);
        ArgumentNullException.ThrowIfNull(dbStatus);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _apiOptions = apiOptions;
        _clock = clock;
        _voiceSelfCheck = voiceSelfCheck;
        _archiveSelfCheck = archiveSelfCheck;
        _maintenanceSelfCheck = maintenanceSelfCheck;
        _crossDayScan = crossDayScan;
        _dbStatus = dbStatus;
        _logger = logger;
    }

    /// <summary>同步生成诊断包（含审计行写入）。</summary>
    /// <param name="operatorName">管理端会话账号（写 <c>OperationLog.OperatorName</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>ZIP 字节 + 文件名或错误信封。</returns>
    public async Task<ApiOutcome<DiagnosticsPackageResult>> BuildAsync(
        string operatorName,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var now = _clock.GetLocalNow();
            var storeConfig = await _db.StoreConfigs
                .AsNoTracking()
                .OrderBy(config => config.Uid)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            var storeId = string.IsNullOrWhiteSpace(storeConfig?.StoreId) ? _apiOptions.StoreId : storeConfig!.StoreId;
            var terminals = await _db.TerminalConfigs
                .AsNoTracking()
                .Where(terminal => terminal.StoreId == storeId)
                .OrderBy(terminal => terminal.TerminalCode)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var stations = await _db.Stations
                .AsNoTracking()
                .Where(station => station.StoreId == storeId && !station.IsDeleted)
                .OrderBy(station => station.SortOrder)
                .ThenBy(station => station.StationCode)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var secrets = DiagnosticsRedaction.CollectKnownSecrets(storeConfig, terminals, _apiOptions.ConnectionString);

            var healthBytes = SerializeJson(await BuildHealthAsync(now, cancellationToken).ConfigureAwait(false));
            var configBytes = SerializeJson(BuildConfigSnapshot(storeConfig, terminals, stations, secrets));

            var statusOutcome = await _dbStatus.GetStatusAsync(now, cancellationToken).ConfigureAwait(false);
            if (!statusOutcome.IsSuccess)
            {
                return ApiOutcome<DiagnosticsPackageResult>.Fail(statusOutcome.Error!);
            }

            var status = statusOutcome.Value!;
            var tableCounts = await CountTablesAsync(cancellationToken).ConfigureAwait(false);
            var dbMeta = new DbMetaResponse(
                status.CheckedAt,
                status.Engine,
                status.ProviderVersion,
                status.DatabaseName,
                status.DataFilePath,
                status.FileSizeBytes,
                status.PageSizeBytes,
                status.PageCount,
                status.FreePageCount,
                status.FragmentationPercent,
                status.JournalMode,
                status.WalSizeBytes,
                status.AutoVacuum,
                status.RecoveryMode,
                status.LdfSizeBytes,
                status.LdfSpaceUsedPercent,
                status.LogReuseWaitDesc,
                status.LastBackupAt,
                status.BackupFileCount,
                tableCounts);
            var dbMetaBytes = SerializeJson(dbMeta);

            var entries = new List<PackageEntry>
            {
                new("health.json", healthBytes),
                new("config-snapshot.json", configBytes),
                new("db-meta.json", dbMetaBytes),
            };

            var budget = MaxPackageBytes - PackageOverheadReserveBytes - ManifestReserveBytes;
            var used = (long)healthBytes.Length + configBytes.Length + dbMetaBytes.Length;
            var truncatedBySize = false;
            var truncatedFiles = new List<string>();

            var logOptions = storeConfig is null
                ? KdsFileLoggerOptions.FromApiOptions(_apiOptions, _clock)
                : KdsFileLoggerOptions.FromStoreConfig(storeConfig, _apiOptions, _clock);
            foreach (var candidate in EnumerateRecentLogs(logOptions.LogsRoot, now))
            {
                var take = Math.Min(candidate.Length, MaxLogFileBytes);
                if (used + take + 1024 > budget)
                {
                    truncatedBySize = true;
                    continue;
                }

                var (data, truncatedByCap) = ReadAndRedactLog(candidate.Path, candidate.Length, secrets);
                entries.Add(new PackageEntry(candidate.EntryName, data));
                used += data.LongLength;
                if (truncatedByCap)
                {
                    truncatedFiles.Add(candidate.EntryName);
                }
            }

            var manifest = BuildManifest(now, status, terminals, entries, truncatedBySize, truncatedFiles);
            entries.Add(new PackageEntry("manifest.txt", manifest));

            var zipBytes = BuildZip(entries);
            if (zipBytes.LongLength > MaxPackageBytes)
            {
                // 预算 + 预留应保证不会到这里；兜底再裁一批日志（保核心文件）
                truncatedBySize = true;
                entries.RemoveAll(entry => entry.Name.StartsWith("logs/", StringComparison.OrdinalIgnoreCase));
                entries.RemoveAll(entry => entry.Name == "manifest.txt");
                manifest = BuildManifest(now, status, terminals, entries, truncatedBySize: true, truncatedFiles);
                entries.Add(new PackageEntry("manifest.txt", manifest));
                zipBytes = BuildZip(entries);
            }

            var result = new DiagnosticsPackageResult(
                zipBytes,
                $"kds-diag-{now:yyyyMMdd-HHmm}.zip",
                entries.Count,
                truncatedBySize,
                zipBytes.LongLength);

            await WriteAuditAsync(
                    storeConfig,
                    storeId,
                    operatorName,
                    now,
                    result.FileCount,
                    result.Bytes,
                    truncatedBySize,
                    cancellationToken)
                .ConfigureAwait(false);
            return ApiOutcome<DiagnosticsPackageResult>.Ok(result);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "生成诊断包失败");
            return ApiOutcome<DiagnosticsPackageResult>.Fail(ErrorCode.InternalError);
        }
    }

    private async Task<HealthSelfCheckResponse> BuildHealthAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var categories = new List<HealthSelfCheckCategoryDto>();

        try
        {
            var voice = await _voiceSelfCheck.CheckAsync(cancellationToken).ConfigureAwait(false);
            var items = voice.Items
                .Select(item => new HealthSelfCheckItemDto(item.Code, item.Severity, "Voice", item.Message))
                .ToArray();
            categories.Add(BuildCategory("Voice", items));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            categories.Add(BuildCategory(
                "Voice",
                [new HealthSelfCheckItemDto("VoiceSelfCheckFailed", VoiceSelfCheckSeverities.Error, "Voice", exception.Message)]));
        }

        try
        {
            var archive = await _archiveSelfCheck.CheckAsync(cancellationToken).ConfigureAwait(false);
            categories.Add(BuildCategory(ArchiveSelfCheckService.CategoryArchive, archive));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            categories.Add(BuildCategory(
                ArchiveSelfCheckService.CategoryArchive,
                [new HealthSelfCheckItemDto("ArchiveSelfCheckFailed", ArchiveSelfCheckLevels.Error, ArchiveSelfCheckService.CategoryArchive, exception.Message)]));
        }

        try
        {
            var logs = await _maintenanceSelfCheck.CheckLogsAsync(cancellationToken).ConfigureAwait(false);
            categories.Add(BuildCategory("Logs", logs));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            categories.Add(BuildCategory(
                "Logs",
                [new HealthSelfCheckItemDto("LogsSelfCheckFailed", MaintenanceSelfCheckLevels.Error, "Logs", exception.Message)]));
        }

        try
        {
            var database = await _maintenanceSelfCheck.CheckDatabaseAsync(cancellationToken).ConfigureAwait(false);
            categories.Add(BuildCategory("Database", database));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            categories.Add(BuildCategory(
                "Database",
                [new HealthSelfCheckItemDto("DatabaseSelfCheckFailed", MaintenanceSelfCheckLevels.Error, "Database", exception.Message)]));
        }

        try
        {
            var crossDay = await _crossDayScan.CheckSelfCheckAsync(cancellationToken).ConfigureAwait(false);
            categories.Add(BuildCategory("CrossDay", crossDay));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            categories.Add(BuildCategory(
                "CrossDay",
                [new HealthSelfCheckItemDto("CrossDaySelfCheckFailed", MaintenanceSelfCheckLevels.Error, "CrossDay", exception.Message)]));
        }

        return new HealthSelfCheckResponse(now, categories);
    }

    private static HealthSelfCheckCategoryDto BuildCategory(string category, IReadOnlyList<HealthSelfCheckItemDto> items)
        => new(
            category,
            items.Count(item => item.Level == "Error"),
            items.Count(item => item.Level == "Warn"),
            items);

    private static JsonNode BuildConfigSnapshot(
        StoreConfig? storeConfig,
        IReadOnlyList<TerminalConfig> terminals,
        IReadOnlyList<Station> stations,
        IReadOnlyList<string> secrets)
    {
        var snapshot = new JsonObject();
        if (storeConfig is not null)
        {
            var storeNode = JsonSerializer.SerializeToNode(storeConfig, SnapshotJsonOptions);
            snapshot["StoreConfig"] = DiagnosticsRedaction.RedactNode(storeNode, secrets);
        }
        else
        {
            snapshot["StoreConfig"] = new JsonObject();
        }

        var terminalArray = new JsonArray();
        foreach (var terminal in terminals)
        {
            var terminalNode = JsonSerializer.SerializeToNode(terminal, SnapshotJsonOptions);
            DiagnosticsRedaction.RedactNode(terminalNode, secrets);
            terminalArray.Add(terminalNode);
        }

        snapshot["TerminalConfigs"] = terminalArray;

        var stationArray = new JsonArray();
        foreach (var station in stations)
        {
            stationArray.Add(JsonSerializer.SerializeToNode(
                new StationSnapshotDto(
                    station.Uid,
                    station.StationCode,
                    station.Name,
                    station.SortOrder,
                    station.IsEnabled,
                    station.EnableVoice),
                SnapshotJsonOptions));
        }

        snapshot["Stations"] = stationArray;
        return snapshot;
    }

    private async Task<IReadOnlyDictionary<string, long>> CountTablesAsync(CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var connection = _db.Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            foreach (var table in CountedTables)
            {
                var count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                        $"SELECT COUNT(*) FROM {table}",
                        cancellationToken: cancellationToken))
                    .ConfigureAwait(false);
                counts[table] = count;
            }
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        return counts;
    }

    private static List<LogCandidate> EnumerateRecentLogs(string logsRoot, DateTimeOffset now)
    {
        var candidates = new List<LogCandidate>();
        if (string.IsNullOrWhiteSpace(logsRoot) || !Directory.Exists(logsRoot))
        {
            return candidates;
        }

        var today = DateOnly.FromDateTime(now.Date);
        var minDate = today.AddDays(-(RecentLogDays - 1));
        foreach (var category in LogCategories)
        {
            var directory = Path.Combine(logsRoot, category);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory, "*.log", SearchOption.TopDirectoryOnly);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var path in files)
            {
                var fileName = Path.GetFileName(path);
                var match = LogFileNamePattern.Match(fileName);
                if (!match.Success)
                {
                    continue;
                }

                if (!DateOnly.TryParseExact(
                        match.Groups["date"].Value,
                        "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,
                        out var date))
                {
                    continue;
                }

                if (date < minDate || date > today)
                {
                    continue;
                }

                long length;
                try
                {
                    length = new FileInfo(path).Length;
                }
                catch (IOException)
                {
                    continue;
                }

                candidates.Add(new LogCandidate(path, $"logs/{category}/{fileName}", length));
            }
        }

        // 先 skip 最大的日志文件（§10.3：超 50MB 截断先跳大文件，核心文件必在）
        return candidates
            .OrderByDescending(candidate => Math.Min(candidate.Length, MaxLogFileBytes))
            .ThenBy(candidate => candidate.EntryName, StringComparer.Ordinal)
            .ToList();
    }

    private static (byte[] Data, bool TruncatedByCap) ReadAndRedactLog(
        string path,
        long length,
        IReadOnlyList<string> secrets)
    {
        var truncatedByCap = length > MaxLogFileBytes;
        var readBytes = (int)Math.Min(length, MaxLogFileBytes);
        byte[] raw;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            raw = new byte[readBytes];
            var offset = 0;
            while (offset < readBytes)
            {
                var read = stream.Read(raw, offset, readBytes - offset);
                if (read <= 0)
                {
                    break;
                }

                offset += read;
            }

            if (offset != readBytes)
            {
                raw = raw[..offset];
            }
        }
        catch (IOException)
        {
            raw = [];
        }

        var text = Encoding.UTF8.GetString(raw);
        var redacted = DiagnosticsRedaction.RedactText(text, secrets);
        var encoded = Encoding.UTF8.GetBytes(redacted);
        if (encoded.Length > MaxLogFileBytes)
        {
            var trimmed = DiagnosticsRedaction.TruncateUtf8Bytes(redacted, (int)MaxLogFileBytes);
            encoded = Encoding.UTF8.GetBytes(trimmed);
            truncatedByCap = true;
        }

        return (encoded, truncatedByCap);
    }

    private byte[] BuildManifest(
        DateTimeOffset now,
        DbStatusResponse status,
        IReadOnlyList<TerminalConfig> terminals,
        IReadOnlyList<PackageEntry> entries,
        bool truncatedBySize,
        IReadOnlyList<string> truncatedFiles)
    {
        var builder = new StringBuilder();
        builder.Append("KdsVersion: ").AppendLine(ResolveKdsVersion());
        builder.Append("OS: ").AppendLine(RuntimeInformation.OSDescription);
        builder.Append("RuntimeProfile: ").AppendLine(ResolveRuntimeProfile());
        builder.Append("Engine: ").AppendLine(status.Engine);
        builder.Append("Port: ").AppendLine(ResolvePort().ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.Append("ExportTime: ").AppendLine(now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        builder.AppendLine("Terminals:");
        foreach (var terminal in terminals)
        {
            builder.Append("  - ")
                .Append(terminal.TerminalCode)
                .Append(" | ")
                .Append(terminal.TerminalName)
                .Append(" | ")
                .Append(terminal.TerminalType)
                .Append(" | Enabled=")
                .AppendLine(terminal.IsEnabled ? "True" : "False");
        }

        if (truncatedBySize)
        {
            builder.AppendLine("TRUNCATED: size-limit");
        }
        else if (truncatedFiles.Count > 0)
        {
            builder.AppendLine("TRUNCATED: per-file-10MB");
        }

        foreach (var file in truncatedFiles)
        {
            builder.Append("truncated:").AppendLine(file);
        }

        builder.AppendLine("Files:");
        foreach (var entry in entries)
        {
            var hash = Convert.ToHexString(SHA256.HashData(entry.Data)).ToLowerInvariant();
            builder.Append("  ")
                .Append(entry.Name)
                .Append(" | ")
                .Append(entry.Data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(" | sha256:")
                .AppendLine(hash);
        }

        return new UTF8Encoding(false).GetBytes(builder.ToString());
    }

    private static byte[] BuildZip(IReadOnlyList<PackageEntry> entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                var zipEntry = archive.CreateEntry(entry.Name, CompressionLevel.Optimal);
                using var stream = zipEntry.Open();
                stream.Write(entry.Data, 0, entry.Data.Length);
            }
        }

        return memory.ToArray();
    }

    private async Task WriteAuditAsync(
        StoreConfig? storeConfig,
        string storeId,
        string operatorName,
        DateTimeOffset now,
        int fileCount,
        long bytes,
        bool truncated,
        CancellationToken cancellationToken)
    {
        var startHour = storeConfig?.BusinessDayStartHour ?? 6;
        var writtenAt = new DateTimeOffset(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), now.Offset);
        var afterState = $"Diag:{bytes}bytes;Files:{fileCount};Truncated:{(truncated ? "true" : "false")}";
        _db.OperationLogs.Add(new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            OperatorName = string.IsNullOrWhiteSpace(operatorName) ? "Admin" : operatorName,
            Action = "DiagnosticsExport",
            Result = "Success",
            AfterState = afterState.Length <= 200 ? afterState : afterState[..200],
            BusinessDate = BusinessDay.BusinessDateOf(now, startHour),
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private string ResolveRuntimeProfile() => _apiOptions.RuntimeProfile.ToString();

    private string ResolvePort() => _apiOptions.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string ResolveKdsVersion()
    {
        var assembly = typeof(KdsApiHost).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "1.0.0";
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
        return options;
    }

    private static byte[] SerializeJson<T>(T value)
        => JsonSerializer.SerializeToUtf8Bytes(value, SnapshotJsonOptions);

    private sealed record PackageEntry(string Name, byte[] Data);

    private sealed record LogCandidate(string Path, string EntryName, long Length);
}
