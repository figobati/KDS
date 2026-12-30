namespace Kds.Infrastructure.Voice;

using System.Globalization;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 美团 TTS 主机级配置（<c>appsettings.json</c> 的 <c>Kds:Voice:Meituan</c> 节 + <c>KDS_VOICE_MEITUAN_SECRET</c> 环境变量）。
/// </summary>
/// <remarks>
/// <para>语音-美团 TTS 接入卡（t_ae0b8bc7）。协议照 POS <c>TTSManager.cs</c>（类 <c>MeiTuanAPISound</c>）：
/// <c>developerId</c> / <c>businessId</c> / <c>voice_name</c> / <c>baseUrl</c> 走配置，调试默认值 = TEST/DEMO 组
/// （<see cref="DefaultDeveloperId"/> <c>105309</c>）；生产组（<c>100107</c>）由部署方在 appsettings 覆盖。</para>
/// <para><b>D15（voice-call.md）</b>：密钥<b>只走环境变量</b> <see cref="SecretEnvironmentVariable"/>，
/// <b>不进 DB / 不进 appsettings / 不进日志 / 不进响应</b>。配置节里的 <c>Secret</c> 键被故意忽略（见单测
/// <c>FromConfiguration_does_not_read_secret_from_configuration_section</c>）。</para>
/// <para>缺失/空白/非法配置值一律保持缺省（不抛），配置写错不该让叫号整条链路崩。</para>
/// </remarks>
public sealed class MeituanTtsOptions
{
    /// <summary>配置节路径（<c>Kds:Voice</c> 的子节）。</summary>
    public const string SectionName = VoiceOptions.SectionName + ":Meituan";

    /// <summary>密钥环境变量名（D15：密钥不进 DB / 日志 / 响应；本机 <see cref="Environment.GetEnvironmentVariable(string)"/> 读）。</summary>
    public const string SecretEnvironmentVariable = "KDS_VOICE_MEITUAN_SECRET";

    /// <summary>调试（TEST/DEMO）developerId 缺省值（POS 源码硬编码组）。</summary>
    public const string DefaultDeveloperId = "105309";

    /// <summary>业务线 id 缺省值（POS 源码硬编码 <c>BUSINESS_ID = "29"</c>）。</summary>
    public const string DefaultBusinessId = "29";

    /// <summary>音色缺省值（POS 源码硬编码 <c>voice_name = "meifanyu"</c>）。</summary>
    public const string DefaultVoiceName = "meifanyu";

    /// <summary>接口根地址缺省值（POS 源码 <c>DOMAIN_URL</c>）。</summary>
    public const string DefaultBaseUrl = "https://api-open-cater.meituan.com";

    /// <summary>单次 HTTP 超时缺省值（秒；对应 <see cref="System.Net.Http.HttpClient.Timeout"/>）。</summary>
    public const int DefaultTimeoutSeconds = 10;

    /// <summary>developerId（调试默认 <see cref="DefaultDeveloperId"/>）。</summary>
    public string DeveloperId { get; set; } = DefaultDeveloperId;

    /// <summary>businessId（默认 <see cref="DefaultBusinessId"/>）。</summary>
    public string BusinessId { get; set; } = DefaultBusinessId;

    /// <summary>音色名（默认 <see cref="DefaultVoiceName"/>）。</summary>
    public string VoiceName { get; set; } = DefaultVoiceName;

    /// <summary>接口根地址（默认 <see cref="DefaultBaseUrl"/>；末尾斜杠由实现裁剪）。</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>HTTP 超时（秒，默认 <see cref="DefaultTimeoutSeconds"/>；&lt;=0 时提供者按缺省值生效）。</summary>
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    /// <summary>签名密钥（只从环境变量读；<see langword="null"/> = 未配置，合成时抛 <c>MeituanTtsSecretMissing</c>）。</summary>
    public string? Secret { get; set; }

    /// <summary>从宿主配置读 <c>Kds:Voice:Meituan</c> 节，密钥读环境变量。</summary>
    /// <param name="configuration">宿主配置（可为 <see langword="null"/> → 全部缺省）。</param>
    /// <param name="readEnvironmentVariable">环境变量读取器（缺省 <see cref="Environment.GetEnvironmentVariable(string)"/>；单测注入）。</param>
    /// <returns>选项实例（从不抛出）。</returns>
    public static MeituanTtsOptions FromConfiguration(
        IConfiguration? configuration,
        Func<string, string?>? readEnvironmentVariable = null)
    {
        var options = new MeituanTtsOptions();
        var section = configuration?.GetSection(SectionName);

        if (section is not null)
        {
            options.DeveloperId = ReadText(section[nameof(DeveloperId)], DefaultDeveloperId);
            options.BusinessId = ReadText(section[nameof(BusinessId)], DefaultBusinessId);
            options.VoiceName = ReadText(section[nameof(VoiceName)], DefaultVoiceName);
            options.BaseUrl = ReadText(section[nameof(BaseUrl)], DefaultBaseUrl);

            if (int.TryParse(section[nameof(TimeoutSeconds)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout))
            {
                options.TimeoutSeconds = timeout;
            }
        }

        // D15：密钥只走环境变量（配置节里的 Secret 键一律不读）
        var readEnvironment = readEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var secret = readEnvironment(SecretEnvironmentVariable);
        options.Secret = string.IsNullOrWhiteSpace(secret) ? null : secret.Trim();
        return options;
    }

    private static string ReadText(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
