using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using PodSwitch.Core;

namespace PodSwitch.App.Platform;

internal static class PeerReleaseReason
{
    public const string Busy = "busy";
    public const string NoTarget = "no_target";
    public const string Bluetooth = "bluetooth";
    public const string Timeout = "timeout";
}

/// <summary>Direct HTTP client for the private Tailscale peer API; system proxies are bypassed.</summary>
internal sealed class PeerSwitchClient : IPeerSwitching
{
    private static readonly HttpClient Client = new(
        new HttpClientHandler { UseProxy = false })
    {
        // The peer can take up to 12 seconds to confirm Bluetooth release.
        Timeout = TimeSpan.FromSeconds(15)
    };

    public Task<PeerCheckResult> ReleasePeerAsync(string host, int port, CancellationToken cancellationToken = default)
        => RequestAsync(host, port, "/api/release", HttpMethod.Post, cancellationToken);

    public async Task<bool> CheckPeerAsync(string host, int port, CancellationToken cancellationToken = default)
        => (await DiagnoseAsync(host, port, cancellationToken).ConfigureAwait(false)).Success;

    public Task<PeerCheckResult> DiagnoseAsync(string host, int port, CancellationToken cancellationToken = default)
        => RequestAsync(host, port, "/health", HttpMethod.Get, cancellationToken);

    private static async Task<PeerCheckResult> RequestAsync(
        string host, int port, string path, HttpMethod method, CancellationToken cancellationToken)
    {
        const string invalidResponse = "另一台电脑回了无法识别的内容。请检查两端的 PodSwitch 版本和端口，再测试连接。";
        const string connectionFailed = "连不上另一台电脑的 PodSwitch。请确认两台电脑的 Tailscale 在线，并打开另一台电脑上的 PodSwitch，再点「Test connection」。";
        var cleanHost = host.Trim();
        if (Uri.CheckHostName(cleanHost) == UriHostNameType.Unknown || port is < 1 or > 65535)
            return new(false, "本机的对端地址或端口无效。请在 PodSwitch「Cross-device settings…」检查 Peer MagicDNS 和端口。");

        try
        {
            var url = new UriBuilder("http", cleanHost, port, path).Uri;
            using var request = new HttpRequestMessage(method, url);
            using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return new(false, "另一台电脑没有认出这台电脑。请在另一台电脑的 PodSwitch「Cross-device settings…」里，把 Peer MagicDNS 填成本机的完整 Tailscale 设备名。");
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return new(false, "对端仍使用旧版 Token 认证，请更新两台电脑的 PodSwitch。");
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(false, "联系到了另一台电脑，但它没有提供所需的 PodSwitch 接口。请核对端口并更新两端 PodSwitch。");
            if (response.StatusCode == HttpStatusCode.Conflict && method == HttpMethod.Post)
                return new(false, await DescribeReleaseFailureAsync(response, cancellationToken).ConfigureAwait(false));
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var detail = method == HttpMethod.Get
                    ? await DescribeResponseAsync(response, cancellationToken).ConfigureAwait(false)
                    : string.Empty;
                return new(false, $"对方服务返回异常（HTTP {(int)response.StatusCode}）。请检查另一台电脑的 PodSwitch，再测试连接。{detail}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var success = json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("success", out var value) && value.ValueKind == JsonValueKind.True;
            return success
                ? new(true, method == HttpMethod.Get ? "连接成功：对端 Tailscale 身份验证通过。" : string.Empty)
                : new(false, invalidResponse);
        }
        catch (JsonException)
        {
            return new(false, invalidResponse);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            return new(false, "找不到另一台电脑的 Tailscale 地址。请检查两台电脑都已连接 Tailscale，并核对本机填写的 Peer MagicDNS。");
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            return new(false, "无法连接另一台电脑的 PodSwitch。确认那台电脑的 Tailscale 在线后，重开那台电脑上的 PodSwitch，并核对两端的端口。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "等待另一台电脑回应超时。请确认两台电脑的 Tailscale 在线，再点本机的「Test connection」。如果仍失败，重开另一台电脑上的 PodSwitch。");
        }
        catch (HttpRequestException)
        {
            return new(false, connectionFailed);
        }
    }

    private static async Task<string> DescribeReleaseFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? reason = null;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("reason", out var value) && value.ValueKind == JsonValueKind.String)
                reason = value.GetString();
        }
        catch (JsonException) { }

        return reason switch
        {
            PeerReleaseReason.Busy => "另一台电脑正在处理上一次耳机断开请求。等几秒，再点「Switch to this device」。",
            PeerReleaseReason.NoTarget => "另一台电脑还没选到已配对的目标耳机。请在那台电脑的系统蓝牙中配对，再从 PodSwitch 菜单选择它。",
            PeerReleaseReason.Bluetooth => "已联系到另一台电脑，但它没能确认耳机已断开。请在那台电脑的蓝牙设置里断开耳机，再重试。",
            PeerReleaseReason.Timeout => "另一台电脑处理耳机断开超时。请在那台电脑的蓝牙设置里确认耳机是否已断开，再重试。",
            _ => "已联系到另一台电脑，但它没有说明为何未确认断开。等几秒后重试，或在那台电脑的蓝牙设置里断开耳机。"
        };
    }

    private static async Task<string> DescribeResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var details = new List<string>();
        if (response.Headers.Server.Count > 0)
            details.Add($"Server: {string.Join(", ", response.Headers.Server)}");
        if (response.Headers.Via.Count > 0)
            details.Add($"Via: {string.Join(", ", response.Headers.Via)}");

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(body))
            details.Add($"响应：{body[..Math.Min(body.Length, 220)]}");

        return details.Count == 0 ? string.Empty : "\n" + string.Join("；", details);
    }
}
