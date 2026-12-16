using System.Globalization;

namespace Kds.App.Core;

/// <summary>Master 基地址规范化与同源判定（设计 §3.5，纯逻辑）。</summary>
public static class ServerUrl
{
    /// <summary>
    /// 校验并规范化 ServerBaseUrl：仅允许绝对 http/https，禁止路径/query/fragment/userinfo，
    /// 末尾单个 <c>/</c> 允许并去掉；scheme 与主机名转小写，默认端口省略。
    /// </summary>
    public static bool TryNormalize(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "地址为空";
            return false;
        }

        var text = raw.Trim();
        if (text.Any(char.IsWhiteSpace))
        {
            error = "地址不能包含空白字符";
            return false;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            error = "不是绝对地址（需以 http:// 或 https:// 开头）";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = $"仅支持 http/https（实际为 {uri.Scheme}）";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "不允许包含用户名/密码";
            return false;
        }

        if (text.Contains('?') || text.Contains('#'))
        {
            error = "不允许包含 query 或 fragment";
            return false;
        }

        if (uri.AbsolutePath.Length > 1)
        {
            error = $"不允许包含路径（{uri.AbsolutePath}）";
            return false;
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            error = "缺少主机名";
            return false;
        }

        if (uri.AbsolutePath == "//")
        {
            error = "不允许包含路径（//）";
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.IdnHost.ToLowerInvariant();
        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        normalized = $"{scheme}://{host}{port}";
        return true;
    }

    /// <summary>已知合法的地址取规范形式；无法规范化时退回去尾部斜杠的原串（只用于容错拼接）。</summary>
    public static string EnsureNormalized(string serverBaseUrl)
    {
        if (TryNormalize(serverBaseUrl, out var normalized, out _))
        {
            return normalized;
        }

        return (serverBaseUrl ?? string.Empty).Trim().TrimEnd('/');
    }

    /// <summary>
    /// screen 导航守卫：仅允许与 ServerBaseUrl 同源（scheme + host + port）的 http/https 地址，
    /// 以及 <c>about:blank</c>。
    /// </summary>
    public static bool IsAllowedNavigation(string serverBaseUrl, string? targetUri)
    {
        if (string.IsNullOrWhiteSpace(targetUri))
        {
            return false;
        }

        if (string.Equals(targetUri.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(serverBaseUrl, UriKind.Absolute, out var baseUri))
        {
            return false;
        }

        if (!Uri.TryCreate(targetUri, UriKind.Absolute, out var target))
        {
            return false;
        }

        var scheme = target.Scheme.ToLowerInvariant();
        if (scheme != Uri.UriSchemeHttp && scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        return string.Equals(Origin(baseUri), Origin(target), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>是否为 http/https 绝对地址（admin 弹出新窗口时判断能否在本窗口导航）。</summary>
    public static bool IsHttpUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        return scheme == Uri.UriSchemeHttp || scheme == Uri.UriSchemeHttps;
    }

    private static string Origin(Uri uri) => $"{uri.Scheme.ToLowerInvariant()}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
}
