import Darwin
import Foundation

/// Lightweight file logger writing macOS Host diagnostics to ~/Library/Logs/WorkFunny/mac-host.log.
final class MacHostLogger {
    static let shared = MacHostLogger()

    let logsDirectory: URL
    private let logFileURL: URL
    private let queue = DispatchQueue(label: "com.workfunny.mac.logger")
    private let dateFormatter: ISO8601DateFormatter

    private init() {
        let home = FileManager.default.homeDirectoryForCurrentUser
        self.logsDirectory = home.appendingPathComponent("Library/Logs/WorkFunny", isDirectory: true)
        self.logFileURL = logsDirectory.appendingPathComponent("mac-host.log")
        self.dateFormatter = ISO8601DateFormatter()
        try? FileManager.default.createDirectory(at: logsDirectory, withIntermediateDirectories: true)
    }

    func log(_ level: String, _ message: String) {
        let line = "[\(dateFormatter.string(from: Date()))] [\(level)] \(message)\n"
        queue.async { [logFileURL] in
            guard let data = line.data(using: .utf8) else { return }
            if FileManager.default.fileExists(atPath: logFileURL.path) {
                if let handle = try? FileHandle(forWritingTo: logFileURL) {
                    _ = try? handle.seekToEnd()
                    try? handle.write(contentsOf: data)
                    try? handle.close()
                }
            } else {
                try? data.write(to: logFileURL, options: .atomic)
            }
        }
    }
}

/// Manages the bundled .NET 10 WorkFunny.Engine.Daemon sidecar over full-duplex NDJSON stdin/stdout.
final class EngineDaemonClient {
    var onRpcResponse: ((_ connectionId: String, _ payloadJSON: String) -> Void)?
    var onEngineEvent: ((_ payloadJSON: String) -> Void)?
    var onHostRequest: ((_ id: String, _ action: String, _ params: [String: Any]) -> Void)?
    var onHostNotify: ((_ action: String, _ params: [String: Any]) -> Void)?
    var onReady: ((_ version: String, _ logsDir: String) -> Void)?
    var onDaemonTerminated: ((_ status: Int32) -> Void)?

    private var process: Process?
    private var stdinPipe: Pipe?
    private var stdoutPipe: Pipe?
    private var stderrPipe: Pipe?
    private let writeQueue = DispatchQueue(label: "com.workfunny.mac.daemon.write")
    private let lifecycleLock = NSLock()
    private var stdoutBuffer = Data()
    private var isStopping = false

    func start(daemonExecutableURL: URL) throws {
        let proc = Process()
        proc.executableURL = daemonExecutableURL
        proc.currentDirectoryURL = daemonExecutableURL.deletingLastPathComponent()

        let parentPid = ProcessInfo.processInfo.processIdentifier
        proc.arguments = ["--parent-pid", String(parentPid)]

        var env = ProcessInfo.processInfo.environment
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        env["DOTNET_EnableDiagnostics"] = "0"
        env["WORKFUNNY_LOGS_DIR"] = MacHostLogger.shared.logsDirectory.path
        proc.environment = env

        let inPipe = Pipe()
        let outPipe = Pipe()
        let errPipe = Pipe()
        proc.standardInput = inPipe
        proc.standardOutput = outPipe
        proc.standardError = errPipe

        outPipe.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let chunk = handle.availableData
            if chunk.isEmpty {
                handle.readabilityHandler = nil
                return
            }
            self?.consumeStdout(chunk)
        }

        errPipe.fileHandleForReading.readabilityHandler = { handle in
            let chunk = handle.availableData
            if chunk.isEmpty {
                handle.readabilityHandler = nil
                return
            }
            if let text = String(data: chunk, encoding: .utf8), !text.isEmpty {
                MacHostLogger.shared.log("DAEMON_STDERR", text.trimmingCharacters(in: .whitespacesAndNewlines))
            }
        }

        proc.terminationHandler = { [weak self] terminated in
            guard let self else { return }
            MacHostLogger.shared.log("INFO", "Engine daemon exited with status \(terminated.terminationStatus)")
            self.lifecycleLock.lock()
            let stopping = self.isStopping
            self.lifecycleLock.unlock()
            if !stopping {
                DispatchQueue.main.async {
                    self.onDaemonTerminated?(terminated.terminationStatus)
                }
            }
        }

        try proc.run()
        lifecycleLock.lock()
        let stopping = isStopping
        if !stopping {
            self.process = proc
            self.stdinPipe = inPipe
            self.stdoutPipe = outPipe
            self.stderrPipe = errPipe
        }
        lifecycleLock.unlock()
        if stopping {
            terminateDaemonIfRunning(proc)
        }
        MacHostLogger.shared.log("INFO", "Started engine daemon pid=\(proc.processIdentifier) parentPid=\(parentPid) at \(daemonExecutableURL.path)")
    }

    func sendRpcFromWebView(connectionId: String, trustLevel: String, payloadObject: Any) {
        let frame: [String: Any] = [
            "kind": "rpc",
            "connectionId": connectionId,
            "trustLevel": trustLevel,
            "payload": payloadObject
        ]
        sendJSON(frame)
    }

    func sendHostResponse(id: String, ok: Bool, data: [String: Any]? = nil, error: String? = nil) {
        var frame: [String: Any] = [
            "kind": "hostRes",
            "id": id,
            "ok": ok
        ]
        if let data {
            frame["data"] = data
        }
        if let error {
            frame["error"] = error
        }
        sendJSON(frame)
    }

    func stop() {
        lifecycleLock.lock()
        if isStopping {
            lifecycleLock.unlock()
            return
        }
        isStopping = true
        let proc = process
        lifecycleLock.unlock()

        if let proc {
            terminateDaemonIfRunning(proc)
        }

        lifecycleLock.lock()
        if let proc, let current = process, current === proc {
            process = nil
            stdinPipe = nil
        }
        lifecycleLock.unlock()

        stdoutPipe?.fileHandleForReading.readabilityHandler = nil
        stderrPipe?.fileHandleForReading.readabilityHandler = nil
        stdoutPipe = nil
        stderrPipe = nil
    }

    /// Shutdown only while Foundation still reports the child running, so a reused PID is never signalled.
    private func terminateDaemonIfRunning(_ proc: Process) {
        guard proc.isRunning else { return }

        sendJSONSync(["kind": "shutdown"])
        writeQueue.sync {
            try? self.stdinPipe?.fileHandleForWriting.close()
        }
        waitUntilStopped(proc, seconds: 1.5)
        if proc.isRunning {
            proc.terminate()
            waitUntilStopped(proc, seconds: 1.5)
        }
        if proc.isRunning {
            _ = Darwin.kill(proc.processIdentifier, Darwin.SIGKILL)
        }
        proc.waitUntilExit()
    }

    private func waitUntilStopped(_ proc: Process, seconds: TimeInterval) {
        let deadline = Date().addingTimeInterval(seconds)
        while proc.isRunning && Date() < deadline {
            Thread.sleep(forTimeInterval: 0.05)
        }
    }

    private func sendJSON(_ object: [String: Any]) {
        guard let data = encodeFrame(object) else { return }
        writeQueue.async { [weak self] in
            guard let handle = self?.stdinPipe?.fileHandleForWriting else { return }
            try? handle.write(contentsOf: data)
        }
    }

    private func sendJSONSync(_ object: [String: Any]) {
        guard let data = encodeFrame(object) else { return }
        writeQueue.sync { [weak self] in
            guard let handle = self?.stdinPipe?.fileHandleForWriting else { return }
            try? handle.write(contentsOf: data)
        }
    }

    private func encodeFrame(_ object: [String: Any]) -> Data? {
        guard JSONSerialization.isValidJSONObject(object),
              var data = try? JSONSerialization.data(withJSONObject: object, options: []) else {
            MacHostLogger.shared.log("WARN", "Dropped invalid JSON frame for daemon")
            return nil
        }
        data.append(0x0A)
        return data
    }

    private func consumeStdout(_ chunk: Data) {
        stdoutBuffer.append(chunk)
        while let newlineIndex = stdoutBuffer.firstIndex(of: 0x0A) {
            let lineData = stdoutBuffer.subdata(in: stdoutBuffer.startIndex..<newlineIndex)
            stdoutBuffer.removeSubrange(stdoutBuffer.startIndex...newlineIndex)
            guard !lineData.isEmpty else { continue }
            handleLine(lineData)
        }
    }

    private func handleLine(_ lineData: Data) {
        guard let obj = try? JSONSerialization.jsonObject(with: lineData, options: []) as? [String: Any],
              let kind = obj["kind"] as? String else {
            return
        }

        switch kind {
        case "ready":
            let version = obj["version"] as? String ?? "unknown"
            let logsDir = obj["logsDir"] as? String ?? ""
            DispatchQueue.main.async { [weak self] in
                self?.onReady?(version, logsDir)
            }

        case "rpcRes":
            let connectionId = obj["connectionId"] as? String ?? "main"
            if let payload = obj["payload"],
               let payloadData = try? JSONSerialization.data(withJSONObject: payload, options: []),
               let payloadJSON = String(data: payloadData, encoding: .utf8) {
                DispatchQueue.main.async { [weak self] in
                    self?.onRpcResponse?(connectionId, payloadJSON)
                }
            }

        case "evt":
            if let payload = obj["payload"],
               let payloadData = try? JSONSerialization.data(withJSONObject: payload, options: []),
               let payloadJSON = String(data: payloadData, encoding: .utf8) {
                DispatchQueue.main.async { [weak self] in
                    self?.onEngineEvent?(payloadJSON)
                }
            }

        case "hostReq":
            let id = obj["id"] as? String ?? ""
            let action = obj["action"] as? String ?? ""
            let params = obj["params"] as? [String: Any] ?? [:]
            DispatchQueue.main.async { [weak self] in
                self?.onHostRequest?(id, action, params)
            }

        case "hostNotify":
            let action = obj["action"] as? String ?? ""
            let params = obj["params"] as? [String: Any] ?? [:]
            DispatchQueue.main.async { [weak self] in
                self?.onHostNotify?(action, params)
            }

        default:
            break
        }
    }
}
