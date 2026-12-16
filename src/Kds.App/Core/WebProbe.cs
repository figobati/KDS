using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace Kds.App.Core;

/// <summary>探活结果类别。</summary>
public enum ProbeStatus
{
    /// <summary>2xx，可导航。</summary>
    Ok,

    /// <summary>404：服务在跑但页面未托管。</summary>
    PageNotHosted,

    /// <summary>其它非 2xx HTTP 状态。</summary>
    HttpError,

    /// <summary>连接失败/超时。</summary>
    Unreachable,
}

/// <summary>探活结果。</summary>
public sealed record ProbeOutcome(ProbeStatus Status, int? StatusCode, string Message);

/// <summary>GET 探活工具（等待层用；超时由传入的 HttpClient 控制）。</summary>
public static class WebProbe
{
    /// <summary>GET 指定地址并归类结果；调用方取消时抛 OperationCanceledException。</summary>
    public static async Task<ProbeOutcome> GetAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new ProbeOutcome(ProbeStatus.Ok, code, "OK");
            }

            if (code == 404)
            {
                return new ProbeOutcome(ProbeStatus.PageNotHosted, code, "页面未托管：检查 Kds:ServeStaticFiles 与 service\\prototype\\app.html");
            }

            return new ProbeOutcome(ProbeStatus.HttpError, code, $"服务返回 HTTP {code} {response.ReasonPhrase}".Trim());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new ProbeOutcome(ProbeStatus.Unreachable, null, "连接超时");
        }
        catch (HttpRequestException ex)
        {
            return new ProbeOutcome(ProbeStatus.Unreachable, null, $"无法连接服务：{ex.Message}");
        }
        catch (Exception ex)
        {
            return new ProbeOutcome(ProbeStatus.Unreachable, null, $"请求失败：{ex.Message}");
        }
    }
}

/// <summary>首载前探活重试节奏：1s × 10 次后 3s，无限重试（设计 §3.3）。</summary>
public static class WaitSchedule
{
    /// <summary>快速重试次数。</summary>
    public const int FastRetryCount = 10;

    /// <summary>快速重试间隔。</summary>
    public static readonly TimeSpan FastDelay = TimeSpan.FromSeconds(1);

    /// <summary>后续间隔。</summary>
    public static readonly TimeSpan SlowDelay = TimeSpan.FromSeconds(3);

    /// <summary>第 <paramref name="failuresSoFar"/> 次失败后到下一次重试的等待时间。</summary>
    public static TimeSpan DelayAfterFailure(int failuresSoFar) => failuresSoFar <= FastRetryCount ? FastDelay : SlowDelay;
}

/// <summary>WebView2 ProcessFailed 重建退避：60s 内超过 3 次退避 5s，否则 1s（设计 §3.3）。</summary>
public sealed class ProcessFailureBackoff
{
    private readonly Queue<DateTime> _failures = new();

    /// <summary>记录一次失败并返回本次重建前的等待时间。</summary>
    public TimeSpan RegisterFailure(DateTime utcNow)
    {
        _failures.Enqueue(utcNow);
        while (_failures.Count > 0 && utcNow - _failures.Peek() > TimeSpan.FromSeconds(60))
        {
            _failures.Dequeue();
        }

        return _failures.Count > 3 ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1);
    }
}

/// <summary>向导终端下拉条目。</summary>
public sealed record TerminalOption(Guid Uid, string TerminalCode, string TerminalName);

/// <summary><c>GET /api/Admin/terminals</c> 响应解析（<c>{ErrorCode, Total, Items[{Uid, TerminalCode, TerminalName}]}</c>）。</summary>
public static class TerminalList
{
    /// <summary>解析终端列表响应；ErrorCode 非 OK 或结构不符返回 false。</summary>
    public static bool TryParse(string json, out IReadOnlyList<TerminalOption> items, out string error)
    {
        items = Array.Empty<TerminalOption>();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "响应为空";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "响应不是 JSON 对象";
                return false;
            }

            if (!root.TryGetProperty("ErrorCode", out var errorCodeElement) || errorCodeElement.ValueKind != JsonValueKind.String)
            {
                error = "响应缺少 ErrorCode";
                return false;
            }

            var errorCode = errorCodeElement.GetString();
            if (!string.Equals(errorCode, "OK", StringComparison.Ordinal))
            {
                error = $"服务返回 ErrorCode={errorCode}";
                return false;
            }

            if (!root.TryGetProperty("Items", out var itemsElement) || itemsElement.ValueKind != JsonValueKind.Array)
            {
                error = "响应缺少 Items 数组";
                return false;
            }

            var list = new List<TerminalOption>();
            foreach (var item in itemsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = "Items 元素不是对象";
                    return false;
                }

                if (!item.TryGetProperty("Uid", out var uidElement) || uidElement.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(uidElement.GetString(), out var uid))
                {
                    error = "终端条目缺少合法 Uid";
                    return false;
                }

                var code = item.TryGetProperty("TerminalCode", out var codeElement) && codeElement.ValueKind == JsonValueKind.String
                    ? codeElement.GetString() ?? string.Empty
                    : string.Empty;
                var name = item.TryGetProperty("TerminalName", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                list.Add(new TerminalOption(uid, code, name));
            }

            items = list;
            return true;
        }
        catch (JsonException ex)
        {
            error = "JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>下拉展示文案：<c>TerminalCode · TerminalName</c>。</summary>
    public static string FormatLabel(TerminalOption option)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{option.TerminalCode} · {option.TerminalName}");
    }
}
