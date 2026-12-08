import Foundation
import WebKit

/// Serves the bundled Vue 3 UI (wwwroot/) over the custom `app://workfunny.local/` scheme
/// with strict path traversal protection and proper MIME types (including ESM .mjs and .wasm for Monaco).
final class AppSchemeHandler: NSObject, WKURLSchemeHandler {
    static let scheme = "app"
    static let host = "workfunny.local"

    private let rootURL: URL
    private let resolvedRootPath: String

    init(wwwrootURL: URL) {
        self.rootURL = wwwrootURL.standardizedFileURL
        let path = self.rootURL.path
        self.resolvedRootPath = path.hasSuffix("/") ? path : path + "/"
        super.init()
    }

    func webView(_ webView: WKWebView, start urlSchemeTask: WKURLSchemeTask) {
        guard let url = urlSchemeTask.request.url else {
            respondError(task: urlSchemeTask, statusCode: 400, message: "Invalid URL")
            return
        }

        var relativePath = url.path
        if relativePath.isEmpty || relativePath == "/" {
            relativePath = "/index.html"
        }

        let trimmed = relativePath.hasPrefix("/") ? String(relativePath.dropFirst()) : relativePath
        let candidate = rootURL.appendingPathComponent(trimmed).standardizedFileURL

        guard candidate.path.hasPrefix(resolvedRootPath) else {
            respondError(task: urlSchemeTask, statusCode: 403, message: "Forbidden")
            return
        }

        var targetURL = candidate
        var isDir: ObjCBool = false
        if !FileManager.default.fileExists(atPath: targetURL.path, isDirectory: &isDir) || isDir.boolValue {
            // SPA fallback only for extensionless navigation routes
            if targetURL.pathExtension.isEmpty {
                targetURL = rootURL.appendingPathComponent("index.html").standardizedFileURL
            } else {
                respondError(task: urlSchemeTask, statusCode: 404, message: "Not Found")
                return
            }
        }

        do {
            let data = try Data(contentsOf: targetURL)
            let mimeType = Self.mimeType(for: targetURL.pathExtension.lowercased())
            let headers: [String: String] = [
                "Content-Type": mimeType,
                "Content-Length": String(data.count),
                "Cache-Control": "no-cache"
            ]
            if let response = HTTPURLResponse(
                url: url,
                statusCode: 200,
                httpVersion: "HTTP/1.1",
                headerFields: headers
            ) {
                urlSchemeTask.didReceive(response)
                urlSchemeTask.didReceive(data)
                urlSchemeTask.didFinish()
            } else {
                respondError(task: urlSchemeTask, statusCode: 500, message: "Failed to create response")
            }
        } catch {
            respondError(task: urlSchemeTask, statusCode: 500, message: error.localizedDescription)
        }
    }

    func webView(_ webView: WKWebView, stop urlSchemeTask: WKURLSchemeTask) {
        // Synchronous local disk reads complete immediately.
    }

    private func respondError(task: WKURLSchemeTask, statusCode: Int, message: String) {
        let data = Data(message.utf8)
        let url = task.request.url ?? URL(string: "\(Self.scheme)://\(Self.host)/")!
        if let response = HTTPURLResponse(
            url: url,
            statusCode: statusCode,
            httpVersion: "HTTP/1.1",
            headerFields: [
                "Content-Type": "text/plain; charset=utf-8",
                "Content-Length": String(data.count)
            ]
        ) {
            task.didReceive(response)
            task.didReceive(data)
            task.didFinish()
        }
    }

    private static func mimeType(for ext: String) -> String {
        switch ext {
        case "html", "htm": return "text/html; charset=utf-8"
        case "js", "mjs", "cjs": return "application/javascript; charset=utf-8"
        case "css": return "text/css; charset=utf-8"
        case "json", "map": return "application/json; charset=utf-8"
        case "svg": return "image/svg+xml"
        case "png": return "image/png"
        case "jpg", "jpeg": return "image/jpeg"
        case "webp": return "image/webp"
        case "gif": return "image/gif"
        case "ico": return "image/x-icon"
        case "woff": return "font/woff"
        case "woff2": return "font/woff2"
        case "ttf": return "font/ttf"
        case "wasm": return "application/wasm"
        case "txt": return "text/plain; charset=utf-8"
        default: return "application/octet-stream"
        }
    }
}
