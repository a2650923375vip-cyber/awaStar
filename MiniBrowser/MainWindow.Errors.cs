using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;

namespace MiniBrowser;

/// <summary>
/// 网络错误页：WebView2 导航失败时不再留一张白纸，而是渲染我们自己的错误页
/// （和 Chrome / Edge 的 neterror 一个思路），并给出错误码、重试、Windows 网络疑难解答。
/// </summary>
public sealed partial class MainWindow
{
    private const string ErrorPageBase = "https://minibrowser.local/error.html";

    /// <summary>判断某个 URL 是不是我们自己的错误页。</summary>
    private static bool IsErrorPageUrl(string? url)
        => !string.IsNullOrEmpty(url)
           && url.StartsWith(ErrorPageBase, StringComparison.OrdinalIgnoreCase);

    /// <summary>把 WebView2 的错误状态翻译成"人话 + Chromium 风格错误码"。</summary>
    private static (string Code, string Title, string Detail) DescribeWebError(string status)
    {
        switch (status)
        {
            case "Disconnection":
                return ("ERR_INTERNET_DISCONNECTED", "你似乎没有连接到网络",
                    "请检查 Wi-Fi、网线，或者确认代理软件是否已经启动。");

            case "HostNameNotResolved":
                return ("ERR_NAME_NOT_RESOLVED", "找不到服务器 IP 地址",
                    "这个域名解析不到地址：可能是网址拼错了，也可能是 DNS 被拦截。");

            case "CannotConnect":
                return ("ERR_CONNECTION_FAILED", "无法连接到该网站",
                    "服务器拒绝了连接，或者本机的网络策略挡住了这次访问。");

            case "ConnectionRefused":
                return ("ERR_CONNECTION_REFUSED", "该网站拒绝连接",
                    "对方端口没有在监听，或者被防火墙拦掉了。");

            case "ConnectionReset":
                return ("ERR_CONNECTION_RESET", "连接已被重置",
                    "连接建立后被对端或中间设备切断了，常见于被墙、被限流或代理异常。");

            case "ConnectionAborted":
                return ("ERR_CONNECTION_ABORTED", "连接被中断",
                    "网络在传输过程中断开，稍后重试往往就好了。");

            case "Timeout":
                return ("ERR_CONNECTION_TIMED_OUT", "连接超时",
                    "对方服务器在限定的时间内没有响应：可能网络很慢，也可能服务器不可达。");

            case "ServerUnreachable":
                return ("ERR_ADDRESS_UNREACHABLE", "无法访问该地址",
                    "路由不可达：检查是否连错了网络（例如 VPN / 内网）。");

            case "TooManyRedirects":
                return ("ERR_TOO_MANY_REDIRECTS", "重定向次数过多",
                    "这个站点在反复跳转，通常是 Cookie 或登录状态异常，清一下本站 Cookie 再试。");

            case "ValidAuthenticationCredentialsRequired":
                return ("ERR_INVALID_AUTH_CREDENTIALS", "需要身份验证",
                    "该资源要求账号密码，而提供的凭据不对。");

            case "ValidProxyAuthenticationRequired":
                return ("ERR_PROXY_AUTH_UNSUPPORTED", "代理需要身份验证",
                    "代理服务器要求用户名密码，请在系统或浏览器代理设置里补上。");

            case "OperationCanceled":
                return ("ERR_ABORTED", "已取消",
                    "这次导航被主动取消了（例如点了停止或又输入了新地址）。");

            default:
                break;
        }

        // 证书类错误统一收敛（WebErrorStatus 里有一串 Certificate* / ServerCertificateError）
        if (status.Contains("Certificate", StringComparison.OrdinalIgnoreCase))
        {
            return ("ERR_CERT_AUTHORITY_INVALID", "你的连接不是私密连接",
                "证书校验没通过：可能是自签名证书、证书过期，或者有人正在中间截获流量。");
        }

        return ("ERR_FAILED", "无法访问此页面",
            "网页可能暂时无法访问，或者它已永久性地移动到了新地址。");
    }

    /// <summary>
    /// 导航失败时调用：把当前标签切到错误页，并把"用户真正想去的 URL"存进 tab.ErrorUrl。
    /// </summary>
    /// <summary>
    /// 现场探查失败原因：网络是否可用 → DNS 能否解析 → TCP 能否连上。
    /// 只在 WebView2 只给了 Unknown 的时候用，用来把错误码说得更准。
    /// </summary>
    private static async System.Threading.Tasks.Task<(string Code, string Title, string Detail)> ProbeFailureAsync(string url)
    {
        const string generic = "ERR_FAILED";
        const string genericTitle = "无法访问此页面";
        const string genericDetail = "网页可能暂时无法访问，或者它已永久性地移动到了新地址。";

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return (generic, genericTitle, genericDetail);

        if (uri.Scheme is not ("http" or "https"))
            return (generic, genericTitle, genericDetail);

        if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
        {
            return ("ERR_INTERNET_DISCONNECTED", "你似乎没有连接到网络",
                "系统里没有任何可用的网络连接：检查 Wi-Fi、网线，或者确认代理软件是否已经启动。");
        }

        // 1) DNS
        System.Net.IPAddress[] addresses;
        try
        {
            var dnsTask = System.Net.Dns.GetHostAddressesAsync(uri.DnsSafeHost);
            var finished = await System.Threading.Tasks.Task.WhenAny(
                dnsTask, System.Threading.Tasks.Task.Delay(3000));
            if (!ReferenceEquals(finished, dnsTask))
            {
                return ("ERR_NAME_NOT_RESOLVED", "找不到服务器 IP 地址",
                    "DNS 查询超时：可能是 DNS 被拦截，或者网络本身已经断了。");
            }
            addresses = await dnsTask;
            if (addresses.Length == 0)
                throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
        }
        catch (Exception)
        {
            return ("ERR_NAME_NOT_RESOLVED", "找不到服务器 IP 地址",
                "这个域名解析不到地址：可能是网址拼错了，或者本机 DNS 被拦截。");
        }

        // 2) TCP
        var port = uri.IsDefaultPort ? (uri.Scheme == "https" ? 443 : 80) : uri.Port;
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            var connectTask = tcp.ConnectAsync(addresses[0], port);
            var finished = await System.Threading.Tasks.Task.WhenAny(
                connectTask, System.Threading.Tasks.Task.Delay(1000));
            if (!ReferenceEquals(finished, connectTask))
            {
                return ("ERR_CONNECTION_TIMED_OUT", "连接超时",
                    $"TCP 连接 {uri.Host}:{port} 在 1 秒内没有建立：对方服务器不可达，或者被防火墙静默丢弃。");
            }
            await connectTask;
        }
        catch (System.Net.Sockets.SocketException se)
        {
            return se.SocketErrorCode switch
            {
                System.Net.Sockets.SocketError.ConnectionRefused =>
                    ("ERR_CONNECTION_REFUSED", "该网站拒绝连接",
                        $"TCP 端口 {port} 明确拒绝了连接：服务没在监听，或者被本机防火墙拦掉了。"),
                System.Net.Sockets.SocketError.TimedOut =>
                    ("ERR_CONNECTION_TIMED_OUT", "连接超时",
                        $"TCP 连接 {uri.Host}:{port} 超时。"),
                System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkUnreachable =>
                    ("ERR_ADDRESS_UNREACHABLE", "无法访问该地址",
                        "网络不可达：检查是否连错了网络（例如 VPN / 内网）。"),
                System.Net.Sockets.SocketError.HostNotFound =>
                    ("ERR_NAME_NOT_RESOLVED", "找不到服务器 IP 地址",
                        "这个域名解析不到地址。"),
                _ => ("ERR_CONNECTION_FAILED", "无法连接到该网站",
                        $"连接 {uri.Host}:{port} 失败：{se.SocketErrorCode}。"),
            };
        }
        catch (Exception)
        {
            return ("ERR_CONNECTION_FAILED", "无法连接到该网站",
                "建立连接的过程中出错了，稍后重试。");
        }

        // 3) TCP 通了 → 问题在 TLS / HTTP 层
        return uri.Scheme == "https"
            ? ("ERR_SSL_PROTOCOL_ERROR", "此网站无法提供安全连接",
                "TCP 能连通，但 TLS 握手失败：可能是证书不被信任、加密套件不匹配，或者有中间设备在拦截。")
            : ("ERR_EMPTY_RESPONSE", "该网页无法正常运作",
                "服务器接受了连接，但没有返回任何内容。");
    }

    /// <summary>
    /// 导航失败时调用：把当前标签切到错误页，并把"用户真正想去的 URL"存进 tab.ErrorUrl。
    /// </summary>
    private async void ShowNetworkError(BrowserTab tab, CoreWebView2 core, CoreWebView2NavigationCompletedEventArgs args)
    {
        var status = args.WebErrorStatus.ToString();

        // 用户主动取消（点了停止 / 又输入了新地址）不弹错误页
        if (status == "OperationCanceled")
            return;

        // 我们自己取消了这次导航（外部协议跳转），不是网络故障
        if (tab.SuppressNavError)
        {
            tab.SuppressNavError = false;
            return;
        }

        // 已经在错误页上了，别再套一层
        var current = core.Source ?? string.Empty;
        if (IsErrorPageUrl(current))
            return;

        // 内部页（minibrowser.local 下的 newtab/settings/history/...）不该出现网络错误页
        if (current.Contains(NewTabHost, StringComparison.OrdinalIgnoreCase))
            return;

        var failedUrl = !string.IsNullOrWhiteSpace(tab.Address)
            ? tab.Address
            : current;

        if (string.IsNullOrWhiteSpace(failedUrl) || failedUrl.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return;

        // 下载会让 WebView2 主动中断这次导航（ABORTED / RESET），而且 NavigationCompleted
        // 比 DownloadStarting 还早几毫秒出现。等一小会儿再判断：如果这个地址确实在下载，
        // 就说明失败是下载引起的，不该盖错误页。
        if (status is "ConnectionAborted" or "ConnectionReset")
        {
            await Task.Delay(450);
            // 两种判据：①确实匹配到刚记录的下载；②URL 本身就是下载类资源。
            // ② 是兜底 —— GitHub Release 会 302 到 objects.githubusercontent.com，
            // 记录的最终 URL 和触发导航的 URL 对不上，只靠 ① 会漏。
            if (IsRecentlyDownloaded(failedUrl) || LooksLikeDownloadUrl(failedUrl))
            {
                Log($"[neterror] 该地址正在下载，跳过错误页: {failedUrl}");
                return;
            }

            // 下载事件已经打点（OnDownloadStarting 记的 8 秒时间窗）：
            // 这次 ABORTED 就是下载引起的，不是网络错误。
            if (tab.SuppressNetworkErrorUntil != default && DateTime.UtcNow < tab.SuppressNetworkErrorUntil)
            {
                Log($"[neterror] 下载引起的导航中断，跳过错误页: {failedUrl}");
                return;
            }
        }

        // 同一个地址已经在处理中：一次失败可能触发多个 frame 的完成事件，别渲染两遍
        if (tab.ErrorUrl is not null && string.Equals(tab.ErrorUrl, failedUrl, StringComparison.OrdinalIgnoreCase))
            return;

        var (code, title, detail) = DescribeWebError(status);

        // WebView2 有些网络失败只报 Unknown，这时现场探一次：
        // DNS 解析 → TCP 连接 → 据此给出准确原因（Chrome/Edge 的错误码也是这么来的）
        if (code == "ERR_FAILED")
        {
            try
            {
                var probed = await ProbeFailureAsync(failedUrl);
                if (probed.Code != "ERR_FAILED")
                    (code, title, detail) = probed;
            }
            catch (Exception ex)
            {
                ExtLog($"[neterror] 探测失败: {ex.Message}");
            }
        }

        tab.ErrorUrl = failedUrl;

        ExtLog($"[neterror] {status} → {code} url={failedUrl}");

        var target = ErrorPageBase
            + "?u=" + Uri.EscapeDataString(failedUrl)
            + "&c=" + Uri.EscapeDataString(code)
            + "&t=" + Uri.EscapeDataString(title)
            + "&d=" + Uri.EscapeDataString(detail)
            + "&s=" + Uri.EscapeDataString(status);

        try
        {
            core.Navigate(target);
        }
        catch (Exception ex)
        {
            ExtLog($"[neterror] 打开错误页失败: {ex.Message}");
        }
    }

    /// <summary>错误页上的「重新加载」：回到用户原本想去的地址。</summary>
    private void RetryFromErrorPage(BrowserTab? tab)
    {
        tab ??= _active;
        if (tab?.Core is null) return;

        var target = tab.ErrorUrl ?? tab.Address;
        tab.ErrorUrl = null;
        if (string.IsNullOrWhiteSpace(target)) return;

        try { tab.Core.Navigate(target); }
        catch (Exception ex) { ExtLog($"[neterror] 重试失败: {ex.Message}"); }
    }

    /// <summary>
    /// 调起 Windows 自带的网络诊断。
    /// Win10/早期 Win11 走 msdt（网络诊断包）；24H2 之后 msdt 被移除，退回「设置 → 疑难解答」。
    /// </summary>
    private void OpenNetworkTroubleshooter()
    {
        try
        {
            var msdt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msdt.exe");
            if (File.Exists(msdt))
            {
                Process.Start(new ProcessStartInfo(msdt, "-id NetworkDiagnosticsWeb") { UseShellExecute = true });
                ExtLog("[neterror] 已调起 msdt NetworkDiagnosticsWeb");
                return;
            }
        }
        catch (Exception ex)
        {
            ExtLog($"[neterror] msdt 启动失败: {ex.Message}");
        }

        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:troubleshoot") { UseShellExecute = true });
            ExtLog("[neterror] 已打开 设置 → 疑难解答");
            return;
        }
        catch (Exception ex)
        {
            ExtLog($"[neterror] 打开疑难解答失败: {ex.Message}");
        }

        try
        {
            Process.Start(new ProcessStartInfo("control.exe", "/name Microsoft.NetworkAndSharingCenter") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ExtLog($"[neterror] 打开网络和共享中心失败: {ex.Message}");
        }
    }

    /// <summary>错误页上的「复制详情」。</summary>
    private void CopyErrorDetails(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception ex)
        {
            ExtLog($"[neterror] 复制详情失败: {ex.Message}");
        }
    }

    /// <summary>URL 后缀像不像"点了就下载"的资源（导航会被 WebView2 主动中断）。</summary>
    private static bool LooksLikeDownloadUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.IsFile)
                return false;
            var ext = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
            return ext is ".exe" or ".msi" or ".msix" or ".appx" or ".zip" or ".7z" or ".rar"
                or ".apk" or ".dmg" or ".iso" or ".tar" or ".gz"
                or ".mp4" or ".mkv" or ".mp3" or ".flac" or ".wav"
                or ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".epub";
        }
        catch
        {
            return false;
        }
    }
}
