namespace Kds.DbSetup.Services;

using System.Windows;
using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;

/// <summary>生产适配口：12 项检测走卡9 <see cref="DbProbeService"/>（共享层唯一实现，UI 不重写检测逻辑）。</summary>
public sealed class DbProbeRunner(DbProbeService service) : IDbProbeRunner
{
    /// <inheritdoc />
    public Task<DbProbeReport> ProbeAsync(
        DbProbeRequest request, DbProbeOptions options, CancellationToken cancellationToken = default) =>
        service.ProbeAsync(request, options, cancellationToken);
}

/// <summary>生产适配口：建库/迁移/种子与一键动作走卡10 <see cref="DbBootstrapService"/>。</summary>
public sealed class DbBootstrapRunner(DbBootstrapService service) : IDbBootstrapRunner
{
    /// <inheritdoc />
    public Task<BootstrapResult> RunAsync(BootstrapRequest request, CancellationToken cancellationToken = default) =>
        service.RunAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<BootstrapActionRecord> EnableRcsiAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default) =>
        service.EnableRcsiAsync(request, options, cancellationToken);

    /// <inheritdoc />
    public Task<BootstrapActionRecord> SetSimpleAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default) =>
        service.SetSimpleAsync(request, options, cancellationToken);
}

/// <summary>生产适配口：写 <c>connection.json</c> 走卡8 <see cref="ConnectionFileStore.Write"/>（原子替换 + ACL）。</summary>
public sealed class ConnectionFileWriter : IConnectionFileWriter
{
    /// <inheritdoc />
    public void Write(string path, ConnectionFile file, bool applyAcl = true) =>
        ConnectionFileStore.Write(path, file, applyAcl);
}

/// <summary>生产确认框（S4 执行前的营业影响提示）。</summary>
public sealed class MessageBoxPrompt : IUserPrompt
{
    /// <inheritdoc />
    public bool Confirm(string message) =>
        MessageBox.Show(message, "KDS 数据库设置", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
}
