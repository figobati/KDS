using Microsoft.Web.WebView2.Core;

namespace Kds.App.Core;

/// <summary>WebView2 Runtime 可用性检测与安装指引（设计 §3.3 退出码 3 / E21）。</summary>
public static class WebView2Runtime
{
    /// <summary>检测 WebView2 Runtime 是否可用；不可用时给出原因。</summary>
    public static bool IsAvailable(out string? version, out string? reason)
    {
        try
        {
            version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (string.IsNullOrWhiteSpace(version))
            {
                reason = "未检测到 WebView2 Runtime 版本";
                version = null;
                return false;
            }

            reason = null;
            return true;
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            version = null;
            reason = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            version = null;
            reason = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>错误框文案：说明需安装 WebView2 Runtime 并给出离线安装包位置。</summary>
    public static string BuildInstallGuidance(string? reason)
    {
        return "本机未安装（或初始化失败）Microsoft Edge WebView2 Runtime，KDS 作业屏/管理端无法启动。\n\n" +
               "处理方式：\n" +
               "1) 运行部署介质中的 tools\\MicrosoftEdgeWebView2RuntimeInstallerX64.exe 安装 Runtime（离线可用）；\n" +
               "2) 或联网安装 Evergreen Runtime 后重新启动 Kds.App.exe。\n\n" +
               "技术详情：" + (reason ?? "未知");
    }
}
