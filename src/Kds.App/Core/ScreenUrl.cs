using System.Globalization;
using System.Text;

namespace Kds.App.Core;

/// <summary>壳 ↔ 页面 URL 契约（设计 §3.5，纯逻辑）。</summary>
public static class ScreenUrl
{
    /// <summary>轮询毫秒下限。</summary>
    public const int MinPollMilliseconds = 1500;

    /// <summary>轮询毫秒上限。</summary>
    public const int MaxPollMilliseconds = 60000;

    /// <summary>
    /// screen 地址：<c>&lt;ServerBaseUrl&gt;/app.html</c> + 按固定顺序拼接的非空参数
    /// <c>terminal</c>、<c>deviceKey</c>、<c>operator</c>、<c>poll</c>（全部 Uri.EscapeDataString；不传 api）。
    /// </summary>
    public static string BuildScreenUrl(string serverBaseUrl, string? terminalId, string? deviceKey, string? operatorName, int? pollMilliseconds)
    {
        var builder = new StringBuilder(ServerUrl.EnsureNormalized(serverBaseUrl));
        builder.Append("/app.html");

        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(terminalId))
        {
            parts.Add("terminal=" + Uri.EscapeDataString(terminalId));
        }

        if (!string.IsNullOrWhiteSpace(deviceKey))
        {
            parts.Add("deviceKey=" + Uri.EscapeDataString(deviceKey));
        }

        if (!string.IsNullOrWhiteSpace(operatorName))
        {
            parts.Add("operator=" + Uri.EscapeDataString(operatorName));
        }

        if (pollMilliseconds.HasValue)
        {
            parts.Add("poll=" + ClampPoll(pollMilliseconds.Value).ToString(CultureInfo.InvariantCulture));
        }

        if (parts.Count > 0)
        {
            builder.Append('?').Append(string.Join("&", parts));
        }

        return builder.ToString();
    }

    /// <summary>admin 地址：<c>&lt;ServerBaseUrl&gt;/admin.html</c>，不带参数。</summary>
    public static string BuildAdminUrl(string serverBaseUrl) => ServerUrl.EnsureNormalized(serverBaseUrl) + "/admin.html";

    /// <summary>screen 探活地址：<c>&lt;ServerBaseUrl&gt;/app.html</c>（不带 query）。</summary>
    public static string BuildScreenProbeUrl(string serverBaseUrl) => ServerUrl.EnsureNormalized(serverBaseUrl) + "/app.html";

    /// <summary>admin 探活地址：<c>&lt;ServerBaseUrl&gt;/admin.html</c>。</summary>
    public static string BuildAdminProbeUrl(string serverBaseUrl) => ServerUrl.EnsureNormalized(serverBaseUrl) + "/admin.html";

    /// <summary>把 poll 夹取到 1500..60000。</summary>
    public static int ClampPoll(int milliseconds) => Math.Clamp(milliseconds, MinPollMilliseconds, MaxPollMilliseconds);

    /// <summary>日志/错误框脱敏：把 URL 中 <c>deviceKey</c> 的值替换为 <c>***</c>（其余参数保留）。</summary>
    public static string Redact(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }

        var queryStart = url.IndexOf('?');
        if (queryStart < 0)
        {
            return url;
        }

        var prefix = url[..(queryStart + 1)];
        var query = url[(queryStart + 1)..];
        var fragment = string.Empty;
        var hash = query.IndexOf('#');
        if (hash >= 0)
        {
            fragment = query[hash..];
            query = query[..hash];
        }

        var parts = query.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var eq = part.IndexOf('=');
            var key = eq >= 0 ? part[..eq] : part;
            if (string.Equals(key, "deviceKey", StringComparison.OrdinalIgnoreCase))
            {
                parts[i] = key + "=***";
            }
        }

        return prefix + string.Join("&", parts) + fragment;
    }
}
