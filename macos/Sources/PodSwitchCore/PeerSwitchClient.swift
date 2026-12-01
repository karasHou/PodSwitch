import Foundation

public enum PeerReleaseFailure: String, Sendable {
    case busy
    case noTarget = "no_target"
    case bluetooth
    case timeout

    var message: String {
        switch self {
        case .busy:
            return "另一台电脑正在处理上一次耳机断开请求。等几秒，再点「Switch to this device」。"
        case .noTarget:
            return "另一台电脑还没选到已配对的目标耳机。请在那台电脑的系统蓝牙中配对，再从 PodSwitch 菜单选择它。"
        case .bluetooth:
            return "已联系到另一台电脑，但它没能确认耳机已断开。请在那台电脑的蓝牙设置里断开耳机，再重试。"
        case .timeout:
            return "另一台电脑处理耳机断开超时。请在那台电脑的蓝牙设置里确认耳机是否已断开，再重试。"
        }
    }
}

public enum PeerCheckResult: Equatable, Sendable {
    case success
    case forbidden
    case unauthorizedLegacy
    case notFound
    case releaseFailed(PeerReleaseFailure?)
    case serverError(Int, String)
    case invalidAddress
    case nameNotResolved
    case cannotConnect
    case connectionFailed
    case timedOut
    case invalidResponse

    public var message: String {
        switch self {
        case .success:
            return "连接成功：对端 Tailscale 身份验证通过。"
        case .forbidden:
            return "另一台电脑没有认出这台电脑。请在另一台电脑的 PodSwitch「Cross-device settings…」里，把 Peer MagicDNS 填成本机的完整 Tailscale 设备名。"
        case .unauthorizedLegacy:
            return "对端仍使用旧版 Token 认证，请更新两台电脑的 PodSwitch。"
        case .notFound:
            return "联系到了另一台电脑，但它没有提供所需的 PodSwitch 接口。请核对端口并更新两端 PodSwitch。"
        case .releaseFailed(let failure):
            return failure?.message ?? "已联系到另一台电脑，但它没有说明为何未确认断开。等几秒后重试，或在那台电脑的蓝牙设置里断开耳机。"
        case .serverError(let status, let detail):
            return "对方服务返回异常（HTTP \(status)）。请检查另一台电脑的 PodSwitch，再测试连接。\(detail)"
        case .invalidAddress:
            return "本机的对端地址或端口无效。请在 PodSwitch「Cross-device settings…」检查 Peer MagicDNS 和端口。"
        case .nameNotResolved:
            return "找不到另一台电脑的 Tailscale 地址。请检查两台电脑都已连接 Tailscale，并核对本机填写的 Peer MagicDNS。"
        case .cannotConnect:
            return "无法连接另一台电脑的 PodSwitch。确认那台电脑的 Tailscale 在线后，重开那台电脑上的 PodSwitch，并核对两端的端口。"
        case .connectionFailed:
            return "连不上另一台电脑的 PodSwitch。请确认两台电脑的 Tailscale 在线，并打开另一台电脑上的 PodSwitch，再点「Test connection」。"
        case .timedOut:
            return "等待另一台电脑回应超时。请确认两台电脑的 Tailscale 在线，再点本机的「Test connection」。如果仍失败，重开另一台电脑上的 PodSwitch。"
        case .invalidResponse:
            return "另一台电脑回了无法识别的内容。请检查两端的 PodSwitch 版本和端口，再测试连接。"
        }
    }

    public var isSuccess: Bool {
        if case .success = self { return true }
        return false
    }
}

/// Dedicated session for the private Tailscale peer API.
/// An empty proxy dictionary prevents system HTTP/SOCKS/PAC proxies from intercepting Tailnet traffic.
public struct PeerSwitchClient: PeerSwitching {
    private struct Response: Decodable {
        let success: Bool
        let reason: String?
    }

    private static let session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.connectionProxyDictionary = [:]
        configuration.timeoutIntervalForRequest = 20
        configuration.timeoutIntervalForResource = 25
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        return URLSession(configuration: configuration)
    }()

    public init() {}

    public func releasePeer(host: String, port: UInt16) async -> PeerCheckResult {
        await request(host: host, port: port, path: "/api/release", method: "POST")
    }

    public func checkPeer(host: String, port: UInt16) async -> Bool {
        let result = await diagnose(host: host, port: port)
        return result.isSuccess
    }

    public func diagnose(host: String, port: UInt16) async -> PeerCheckResult {
        await request(host: host, port: port, path: "/health", method: "GET")
    }

    private func request(host: String, port: UInt16, path: String, method: String) async -> PeerCheckResult {
        let cleanHost = host.trimmingCharacters(in: .whitespacesAndNewlines)
        var components = URLComponents()
        components.scheme = "http"
        components.host = cleanHost
        components.port = Int(port)
        components.path = path
        guard !cleanHost.isEmpty, port > 0, let url = components.url else { return .invalidAddress }

        // The peer may wait up to 12 seconds for Bluetooth to disconnect.
        var request = URLRequest(url: url, timeoutInterval: method == "POST" ? 20 : 8)
        request.httpMethod = method
        request.setValue("no-cache", forHTTPHeaderField: "Cache-Control")

        do {
            let (data, response) = try await Self.session.data(for: request)
            guard let http = response as? HTTPURLResponse else { return .invalidResponse }
            switch http.statusCode {
            case 200:
                guard let payload = try? JSONDecoder().decode(Response.self, from: data),
                      payload.success else { return .invalidResponse }
                return .success
            case 401:
                return .unauthorizedLegacy
            case 403:
                return .forbidden
            case 404:
                return .notFound
            case 409 where method == "POST":
                let payload = try? JSONDecoder().decode(Response.self, from: data)
                let reason = payload?.reason.flatMap(PeerReleaseFailure.init(rawValue:))
                return .releaseFailed(reason)
            default:
                return .serverError(http.statusCode, method == "GET" ? Self.responseDetails(http, data: data) : "")
            }
        } catch let error as URLError {
            switch error.code {
            case .timedOut: return .timedOut
            case .cannotFindHost, .dnsLookupFailed: return .nameNotResolved
            case .cannotConnectToHost: return .cannotConnect
            case .badURL, .unsupportedURL: return .invalidAddress
            default: return .connectionFailed
            }
        } catch {
            return .connectionFailed
        }
    }

    private static func responseDetails(_ response: HTTPURLResponse, data: Data) -> String {
        var details: [String] = []
        if let server = response.value(forHTTPHeaderField: "Server"), !server.isEmpty {
            details.append("Server: \(server)")
        }
        if let via = response.value(forHTTPHeaderField: "Via"), !via.isEmpty {
            details.append("Via: \(via)")
        }
        if let body = String(data: data, encoding: .utf8)?
            .trimmingCharacters(in: .whitespacesAndNewlines), !body.isEmpty {
            details.append("响应：\(String(body.prefix(220)))")
        }
        return details.isEmpty ? "" : "\n" + details.joined(separator: "；")
    }
}
