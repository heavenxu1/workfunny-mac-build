using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WorkFunny.Contracts.Dto;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Stage 2 Windows OS Sandbox runner using Win32 restricted tokens
/// (<c>CreateRestrictedToken(DISABLE_MAX_PRIVILEGE | LUA_TOKEN)</c>), optional Low Integrity Level
/// (<c>S-1-16-4096</c>) scoped strictly to explicit workspace/temp directories, and
/// <see cref="WindowsJobObject"/> process-tree containment attached while suspended.
/// All Win32 handles are deterministically owned by <see cref="SafeHandle"/> subclasses.
/// </summary>
public sealed class WindowsSandboxRunner
{
    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAdjustDefault = 0x0080;
    private const uint MaximumAllowed = 0x02000000;

    private const uint DisableMaxPrivilege = 0x00000001;
    private const uint LuaToken = 0x00000004;

    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenIntegrityLevel = 25;

    private const uint SeGroupIntegrity = 0x00000020;
    private const uint SeGroupIntegrityEnabled = 0x00000040;

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    private const uint StartfUseShowWindow = 0x00000001;
    private const uint StartfUseStdHandles = 0x00000100;
    private const short SwHide = 0;

    private const uint HandleFlagInherit = 0x00000001;
    private const uint DuplicateSameAccess = 0x00000002;
    private const uint WaitObject0 = 0x00000000;
    private const uint StillActive = 259;

    private const uint SddlRevision1 = 1;
    private const int SeFileObject = 1;
    private const uint LabelSecurityInformation = 0x00000010;
    private const uint ErrorSuccess = 0;

    private const string LowIntegritySid = "S-1-16-4096";
    private const string LowIntegritySaclSddl = "S:(ML;OICI;NW;;;LW)";

    private readonly bool _forceFallbackForTest;

    public WindowsSandboxRunner()
        : this(forceFallbackForTest: false)
    {
    }

    internal WindowsSandboxRunner(bool forceFallbackForTest)
    {
        _forceFallbackForTest = forceFallbackForTest;
    }

    public async Task<CommandResult> RunAsync(
        ProcessStartInfo psi,
        string? workspaceRoot,
        SandboxExecutionOptions? options = null,
        Action<string>? onProgress = null,
        int timeoutSeconds = 60,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(psi);

        using var handle = StartSandboxedProcess(psi, workspaceRoot, options);

        var captured = await CommandTool.ExecuteAndDrainPipesAsync(
            standardOutput: handle.StandardOutput,
            standardError: handle.StandardError,
            waitForExitAsync: handle.WaitForExitAsync,
            getExitCode: () => handle.TryGetExitCode(out var code) ? code : -1,
            killTree: handle.KillTree,
            reclaimPostExitDescendants: handle.KillTree,
            onProgress: onProgress,
            timeoutSeconds: timeoutSeconds,
            ct: ct).ConfigureAwait(false);

        return new CommandResult(
            captured.ExitCode,
            captured.Output,
            captured.TimedOut,
            captured.Truncated,
            handle.Diagnostic);
    }

    public SandboxedProcessHandle StartSandboxedProcess(
        ProcessStartInfo psi,
        string? workspaceRoot,
        SandboxExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(psi);

        var opts = options ?? new SandboxExecutionOptions();
        var proxyInjected = opts.EnableEgressProxy && !string.IsNullOrWhiteSpace(opts.ProxyUrl);
        psi.Environment.TryGetValue("TEMP", out var tempDir);

        var jobObject = new WindowsJobObject(
            jobMemoryLimitBytes: opts.JobMemoryLimitBytes > 0 ? opts.JobMemoryLimitBytes : WindowsJobObject.DefaultJobMemoryLimitBytes,
            activeProcessLimit: opts.ActiveProcessLimit > 0 ? opts.ActiveProcessLimit : WindowsJobObject.DefaultActiveProcessLimit);

        if (!OperatingSystem.IsWindows())
        {
            return StartFallbackProcess(
                psi,
                jobObject,
                lowIntegrityScope: null,
                sandboxRequested: opts.EnableRestrictedToken,
                proxyInjected: proxyInjected,
                tempDir: tempDir,
                fallbackReason: "OS sandbox restricted token is only supported on Windows.",
                nativeErrorCode: null);
        }

        if (!opts.EnableRestrictedToken || _forceFallbackForTest)
        {
            return StartFallbackProcess(
                psi,
                jobObject,
                lowIntegrityScope: null,
                sandboxRequested: opts.EnableRestrictedToken,
                proxyInjected: proxyInjected,
                tempDir: tempDir,
                fallbackReason: _forceFallbackForTest
                    ? "Sandbox fallback triggered for diagnostic verification."
                    : "Restricted token disabled by caller options.",
                nativeErrorCode: null);
        }

        LowIntegrityLabelScope? lowIntegrityScope = null;
        var lowIntegrityApplied = false;
        string? lowIntegrityWarning = null;
        int? lowIntegrityErrorCode = null;

        try
        {
            using var primaryToken = CreateRestrictedPrimaryToken(
                opts.EnableLowIntegrity,
                out var tokenErr,
                out var tokenErrMessage);

            if (primaryToken is null)
            {
                return StartFallbackProcess(
                    psi,
                    jobObject,
                    lowIntegrityScope: null,
                    sandboxRequested: true,
                    proxyInjected: proxyInjected,
                    tempDir: tempDir,
                    fallbackReason: tokenErrMessage ?? "Failed to create restricted token.",
                    nativeErrorCode: tokenErr);
            }

            if (opts.EnableLowIntegrity)
            {
                lowIntegrityScope = TryApplyLowIntegrityLabels(
                    workspaceRoot,
                    tempDir,
                    out lowIntegrityApplied,
                    out lowIntegrityWarning,
                    out lowIntegrityErrorCode);
            }

            var created = TryCreateSuspendedProcessAsUser(
                primaryToken,
                psi,
                out var pid,
                out var processHandle,
                out var threadHandle,
                out var stdoutReader,
                out var stderrReader,
                out var createErr,
                out var createErrMessage);

            if (!created || processHandle is null || threadHandle is null || stdoutReader is null || stderrReader is null)
            {
                processHandle?.Dispose();
                threadHandle?.Dispose();
                stdoutReader?.Dispose();
                stderrReader?.Dispose();
                lowIntegrityScope?.Dispose();
                lowIntegrityScope = null;

                return StartFallbackProcess(
                    psi,
                    jobObject,
                    lowIntegrityScope: null,
                    sandboxRequested: true,
                    proxyInjected: proxyInjected,
                    tempDir: tempDir,
                    fallbackReason: createErrMessage ?? "CreateProcessAsUserW failed.",
                    nativeErrorCode: createErr);
            }

            try
            {
                var jobAttached = false;
                try
                {
                    using var procForJob = Process.GetProcessById(pid);
                    jobAttached = jobObject.AssignProcess(procForJob);
                }
                catch
                {
                    jobAttached = false;
                }

                if (ResumeThread(threadHandle) == uint.MaxValue)
                {
                    var resumeErr = Marshal.GetLastWin32Error();
                    try { TerminateProcess(processHandle, 1); } catch { }
                    throw new Win32Exception(resumeErr, "ResumeThread failed after CreateProcessAsUserW.");
                }

                threadHandle.Dispose();

                var diag = new SandboxExecutionDiagnostic(
                    SandboxRequested: true,
                    TokenRestricted: true,
                    LowIntegrityApplied: lowIntegrityApplied,
                    JobObjectAttached: jobAttached,
                    EgressProxyInjected: proxyInjected,
                    TempDirectory: tempDir,
                    FallbackReason: lowIntegrityWarning,
                    NativeErrorCode: lowIntegrityErrorCode);

                return new SandboxedProcessHandle(
                    pid,
                    processHandle,
                    fallbackProcess: null,
                    stdoutReader,
                    stderrReader,
                    jobObject,
                    lowIntegrityScope,
                    diag);
            }
            catch
            {
                try { TerminateProcess(processHandle, 1); } catch { }
                processHandle.Dispose();
                threadHandle.Dispose();
                stdoutReader.Dispose();
                stderrReader.Dispose();
                lowIntegrityScope?.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            lowIntegrityScope?.Dispose();
            var nativeErr = ex is Win32Exception w32 ? w32.NativeErrorCode : (int?)null;
            return StartFallbackProcess(
                psi,
                jobObject,
                lowIntegrityScope: null,
                sandboxRequested: true,
                proxyInjected: proxyInjected,
                tempDir: tempDir,
                fallbackReason: ex.Message,
                nativeErrorCode: nativeErr);
        }
    }

    private static SandboxedProcessHandle StartFallbackProcess(
        ProcessStartInfo psi,
        WindowsJobObject jobObject,
        LowIntegrityLabelScope? lowIntegrityScope,
        bool sandboxRequested,
        bool proxyInjected,
        string? tempDir,
        string? fallbackReason,
        int? nativeErrorCode)
    {
        SupervisedProcessHandle? supervised = null;
        StreamReader? stdoutReader = null;
        StreamReader? stderrReader = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Attach Job Object atomically before user code runs so short-lived children never escape.
                supervised = jobObject.StartProcess(psi, ownsJob: false);
                var outEncoding = psi.StandardOutputEncoding ?? Encoding.UTF8;
                var errEncoding = psi.StandardErrorEncoding ?? Encoding.UTF8;
                stdoutReader = new StreamReader(supervised.StandardOutput ?? Stream.Null, outEncoding, detectEncodingFromByteOrderMarks: true);
                stderrReader = new StreamReader(supervised.StandardError ?? Stream.Null, errEncoding, detectEncodingFromByteOrderMarks: true);

                var windowsDiag = new SandboxExecutionDiagnostic(
                    SandboxRequested: sandboxRequested,
                    TokenRestricted: false,
                    LowIntegrityApplied: false,
                    JobObjectAttached: supervised.AssignedToJob,
                    EgressProxyInjected: proxyInjected,
                    TempDirectory: tempDir,
                    FallbackReason: fallbackReason,
                    NativeErrorCode: nativeErrorCode);

                return new SandboxedProcessHandle(
                    supervised,
                    stdoutReader,
                    stderrReader,
                    jobObject,
                    lowIntegrityScope,
                    windowsDiag,
                    ownsJob: true);
            }

            var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start shell process.");

            var jobAttached = jobObject.AssignProcess(proc);
            var pid = 0;
            try
            {
                pid = proc.Id;
            }
            catch (InvalidOperationException)
            {
            }

            var diag = new SandboxExecutionDiagnostic(
                SandboxRequested: sandboxRequested,
                TokenRestricted: false,
                LowIntegrityApplied: false,
                JobObjectAttached: jobAttached,
                EgressProxyInjected: proxyInjected,
                TempDirectory: tempDir,
                FallbackReason: fallbackReason,
                NativeErrorCode: nativeErrorCode);

            return new SandboxedProcessHandle(
                pid,
                processHandle: null,
                fallbackProcess: proc,
                proc.StandardOutput,
                proc.StandardError,
                jobObject,
                lowIntegrityScope,
                diag);
        }
        catch
        {
            try { stdoutReader?.Dispose(); } catch { }
            try { stderrReader?.Dispose(); } catch { }
            try { supervised?.KillTree(); } catch { }
            try { supervised?.Dispose(); } catch { }
            jobObject.Dispose();
            lowIntegrityScope?.Dispose();
            throw;
        }
    }

    private static SafeWin32Handle? CreateRestrictedPrimaryToken(
        bool enableLowIntegrity,
        out int? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        if (!OpenProcessToken(
                GetCurrentProcess(),
                TokenDuplicate | TokenQuery | TokenAssignPrimary | TokenAdjustDefault,
                out var currentToken))
        {
            errorCode = Marshal.GetLastWin32Error();
            errorMessage = $"OpenProcessToken failed with Win32 error {errorCode}.";
            currentToken.Dispose();
            return null;
        }

        using (currentToken)
        {
            if (!CreateRestrictedToken(
                    currentToken,
                    DisableMaxPrivilege | LuaToken,
                    0,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    out var restrictedToken))
            {
                errorCode = Marshal.GetLastWin32Error();
                errorMessage = $"CreateRestrictedToken failed with Win32 error {errorCode}.";
                restrictedToken.Dispose();
                return null;
            }

            using (restrictedToken)
            {
                if (!DuplicateTokenEx(
                        restrictedToken,
                        MaximumAllowed,
                        IntPtr.Zero,
                        SecurityImpersonation,
                        TokenPrimary,
                        out var primaryToken))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    errorMessage = $"DuplicateTokenEx failed with Win32 error {errorCode}.";
                    primaryToken.Dispose();
                    return null;
                }

                if (enableLowIntegrity)
                {
                    if (!TryApplyLowIntegrityToToken(primaryToken, out var ilErr, out var ilMsg))
                    {
                        primaryToken.Dispose();
                        errorCode = ilErr;
                        errorMessage = ilMsg;
                        return null;
                    }
                }

                return primaryToken;
            }
        }
    }

    private static bool TryApplyLowIntegrityToToken(
        SafeWin32Handle primaryToken,
        out int? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        if (!ConvertStringSidToSidW(LowIntegritySid, out var lowSid))
        {
            errorCode = Marshal.GetLastWin32Error();
            errorMessage = $"ConvertStringSidToSidW(S-1-16-4096) failed with Win32 error {errorCode}.";
            lowSid.Dispose();
            return false;
        }

        using (lowSid)
        {
            var addedRef = false;
            var labelPtr = IntPtr.Zero;
            try
            {
                lowSid.DangerousAddRef(ref addedRef);
                var label = new TokenMandatoryLabel
                {
                    Label = new SidAndAttributes
                    {
                        Sid = lowSid.DangerousGetHandle(),
                        Attributes = SeGroupIntegrity | SeGroupIntegrityEnabled
                    }
                };

                var size = Marshal.SizeOf<TokenMandatoryLabel>();
                labelPtr = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(label, labelPtr, fDeleteOld: false);

                if (!SetTokenInformation(primaryToken, TokenIntegrityLevel, labelPtr, (uint)size))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    errorMessage = $"SetTokenInformation(TokenIntegrityLevel) failed with Win32 error {errorCode}.";
                    return false;
                }

                return true;
            }
            finally
            {
                if (labelPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(labelPtr);
                }
                if (addedRef)
                {
                    lowSid.DangerousRelease();
                }
            }
        }
    }

    internal static bool IsSafeForLowIntegrityLabel(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(directoryPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(full) || !Directory.Exists(full))
        {
            return false;
        }

        var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tempBase = NormalizeDirPath(Path.GetTempPath());
        var isStrictlyUnderTempBase = !string.IsNullOrEmpty(tempBase)
            && IsStrictSubdirectory(tempBase, full);

        if (string.Equals(full, tempBase, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var userProfile = NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!string.IsNullOrEmpty(userProfile))
        {
            if (string.Equals(full, userProfile, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var sshDir = Path.Combine(userProfile, ".ssh");
            if (IsSameOrSubdirectory(sshDir, full))
            {
                return false;
            }
        }

        var blockedRoots = new[]
        {
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
            NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.System))
        };

        foreach (var blocked in blockedRoots)
        {
            if (!string.IsNullOrEmpty(blocked) && IsSameOrSubdirectory(blocked, full))
            {
                return false;
            }
        }

        var localAppData = NormalizeDirPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (!string.IsNullOrEmpty(localAppData) && IsSameOrSubdirectory(localAppData, full) && !isStrictlyUnderTempBase)
        {
            return false;
        }

        return true;
    }

    private static LowIntegrityLabelScope? TryApplyLowIntegrityLabels(
        string? workspaceRoot,
        string? tempDir,
        out bool applied,
        out string? warning,
        out int? errorCode)
    {
        applied = false;
        warning = null;
        errorCode = null;

        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                LowIntegritySaclSddl,
                SddlRevision1,
                out var lowSd,
                out _))
        {
            errorCode = Marshal.GetLastWin32Error();
            warning = $"ConvertStringSecurityDescriptorToSecurityDescriptorW failed with Win32 error {errorCode}.";
            lowSd.Dispose();
            return null;
        }

        using (lowSd)
        {
            if (!GetSecurityDescriptorSacl(lowSd, out var saclPresent, out var lowSaclPtr, out _) || !saclPresent)
            {
                errorCode = Marshal.GetLastWin32Error();
                warning = "Failed to extract Low-IL SACL from SDDL descriptor.";
                return null;
            }

            var candidates = new List<string>(2);
            if (IsSafeForLowIntegrityLabel(workspaceRoot))
            {
                candidates.Add(NormalizeDirPath(workspaceRoot)!);
            }

            if (IsSafeForLowIntegrityLabel(tempDir))
            {
                var normalizedTemp = NormalizeDirPath(tempDir)!;
                if (!candidates.Contains(normalizedTemp, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(normalizedTemp);
                }
            }

            if (candidates.Count == 0)
            {
                warning = "No eligible workspace or isolated temp directory was available for Low-IL labeling.";
                return null;
            }

            var scope = new LowIntegrityLabelScope();
            foreach (var dir in candidates)
            {
                var getStatus = GetNamedSecurityInfoW(
                    dir,
                    SeFileObject,
                    LabelSecurityInformation,
                    out _,
                    out _,
                    out _,
                    out var oldSacl,
                    out var oldSd);

                if (getStatus != ErrorSuccess)
                {
                    oldSd.Dispose();
                    warning = $"GetNamedSecurityInfoW('{dir}') failed with Win32 error {getStatus}.";
                    errorCode = unchecked((int)getStatus);
                    continue;
                }

                var setStatus = SetNamedSecurityInfoW(
                    dir,
                    SeFileObject,
                    LabelSecurityInformation,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    lowSaclPtr);

                if (setStatus != ErrorSuccess)
                {
                    oldSd.Dispose();
                    warning = $"SetNamedSecurityInfoW('{dir}') failed with Win32 error {setStatus}.";
                    errorCode = unchecked((int)setStatus);
                    continue;
                }

                scope.Track(dir, oldSd, oldSacl);
                applied = true;
            }

            if (!applied)
            {
                scope.Dispose();
                return null;
            }

            return scope;
        }
    }

    private static bool TryCreateSuspendedProcessAsUser(
        SafeWin32Handle primaryToken,
        ProcessStartInfo psi,
        out int pid,
        out SafeWin32Handle? processHandle,
        out SafeWin32Handle? threadHandle,
        out StreamReader? stdoutReader,
        out StreamReader? stderrReader,
        out int? errorCode,
        out string? errorMessage)
    {
        pid = 0;
        processHandle = null;
        threadHandle = null;
        stdoutReader = null;
        stderrReader = null;
        errorCode = null;
        errorMessage = null;

        var sa = new SecurityAttributes
        {
            nLength = Marshal.SizeOf<SecurityAttributes>(),
            lpSecurityDescriptor = IntPtr.Zero,
            bInheritHandle = 1
        };

        SafeFileHandle? stdinRead = null;
        SafeFileHandle? stdinWrite = null;
        SafeFileHandle? stdoutRead = null;
        SafeFileHandle? stdoutWrite = null;
        SafeFileHandle? stderrRead = null;
        SafeFileHandle? stderrWrite = null;

        var cmdLinePtr = IntPtr.Zero;
        var envPtr = IntPtr.Zero;
        var desktopPtr = IntPtr.Zero;
        var stdinReadRef = false;
        var stdoutWriteRef = false;
        var stderrWriteRef = false;

        try
        {
            if (!CreatePipe(out stdinRead, out stdinWrite, ref sa, 0) ||
                !CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0) ||
                !CreatePipe(out stderrRead, out stderrWrite, ref sa, 0))
            {
                errorCode = Marshal.GetLastWin32Error();
                errorMessage = $"CreatePipe failed with Win32 error {errorCode}.";
                return false;
            }

            if (!SetHandleInformation(stdinWrite, HandleFlagInherit, 0) ||
                !SetHandleInformation(stdoutRead, HandleFlagInherit, 0) ||
                !SetHandleInformation(stderrRead, HandleFlagInherit, 0))
            {
                errorCode = Marshal.GetLastWin32Error();
                errorMessage = $"SetHandleInformation failed with Win32 error {errorCode}.";
                return false;
            }

            stdinRead.DangerousAddRef(ref stdinReadRef);
            stdoutWrite.DangerousAddRef(ref stdoutWriteRef);
            stderrWrite.DangerousAddRef(ref stderrWriteRef);

            // Use an empty desktop name so headless Low-IL children do not fail user32 initialization
            // against the parent's Medium-IL interactive WinSta0\Default desktop (0xC0000142).
            desktopPtr = Marshal.StringToHGlobalUni(string.Empty);

            var startupInfo = new StartupInfoW
            {
                cb = Marshal.SizeOf<StartupInfoW>(),
                lpDesktop = desktopPtr,
                dwFlags = StartfUseStdHandles | StartfUseShowWindow,
                wShowWindow = SwHide,
                hStdInput = stdinRead.DangerousGetHandle(),
                hStdOutput = stdoutWrite.DangerousGetHandle(),
                hStdError = stderrWrite.DangerousGetHandle()
            };

            var commandLine = BuildCommandLine(psi);
            cmdLinePtr = Marshal.StringToHGlobalUni(commandLine);
            envPtr = BuildUnicodeEnvironmentBlock(psi.Environment);

            var workingDir = string.IsNullOrWhiteSpace(psi.WorkingDirectory) ? null : psi.WorkingDirectory;
            var creationFlags = CreateNoWindow | CreateUnicodeEnvironment | CreateSuspended;

            if (!CreateProcessAsUserW(
                    primaryToken,
                    null,
                    cmdLinePtr,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: true,
                    creationFlags,
                    envPtr,
                    workingDir,
                    ref startupInfo,
                    out var procInfo))
            {
                errorCode = Marshal.GetLastWin32Error();
                errorMessage = $"CreateProcessAsUserW failed with Win32 error {errorCode}.";
                return false;
            }

            // Immediately wrap raw Win32 process/thread handles in SafeHandle before any managed allocations that could throw.
            processHandle = new SafeWin32Handle(procInfo.hProcess);
            threadHandle = new SafeWin32Handle(procInfo.hThread);
            pid = unchecked((int)procInfo.dwProcessId);

            // Close child-side pipe ends in parent so EOF propagates cleanly on child exit.
            if (stdinReadRef) { stdinRead.DangerousRelease(); stdinReadRef = false; }
            if (stdoutWriteRef) { stdoutWrite.DangerousRelease(); stdoutWriteRef = false; }
            if (stderrWriteRef) { stderrWrite.DangerousRelease(); stderrWriteRef = false; }

            stdinRead.Dispose();
            stdinWrite.Dispose();
            stdoutWrite.Dispose();
            stderrWrite.Dispose();
            stdinRead = null;
            stdinWrite = null;
            stdoutWrite = null;
            stderrWrite = null;

            var outEncoding = psi.StandardOutputEncoding ?? Encoding.UTF8;
            var errEncoding = psi.StandardErrorEncoding ?? Encoding.UTF8;

            var outStream = new FileStream(stdoutRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            stdoutRead = null; // owned by FileStream
            stdoutReader = new StreamReader(outStream, outEncoding, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);

            var errStream = new FileStream(stderrRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            stderrRead = null; // owned by FileStream
            stderrReader = new StreamReader(errStream, errEncoding, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);

            return true;
        }
        finally
        {
            if (stdinReadRef && stdinRead is not null) stdinRead.DangerousRelease();
            if (stdoutWriteRef && stdoutWrite is not null) stdoutWrite.DangerousRelease();
            if (stderrWriteRef && stderrWrite is not null) stderrWrite.DangerousRelease();

            if (cmdLinePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(cmdLinePtr);
            }
            if (envPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(envPtr);
            }
            if (desktopPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(desktopPtr);
            }

            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            stdoutRead?.Dispose();
            stdoutWrite?.Dispose();
            stderrRead?.Dispose();
            stderrWrite?.Dispose();
        }
    }

    private static string BuildCommandLine(ProcessStartInfo psi)
    {
        var sb = new StringBuilder();
        var executable = ResolveExecutable(psi.FileName);
        AppendCommandLineArgument(sb, executable);

        if (psi.ArgumentList.Count > 0)
        {
            foreach (var arg in psi.ArgumentList)
            {
                sb.Append(' ');
                AppendCommandLineArgument(sb, arg);
            }
        }
        else if (!string.IsNullOrWhiteSpace(psi.Arguments))
        {
            sb.Append(' ').Append(psi.Arguments);
        }

        return sb.ToString();
    }

    private static string ResolveExecutable(string fileName)
    {
        if (string.Equals(fileName, "powershell.exe", StringComparison.OrdinalIgnoreCase))
        {
            var systemPowerShell = Path.Combine(
                Environment.SystemDirectory,
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            if (File.Exists(systemPowerShell))
            {
                return systemPowerShell;
            }
        }

        return fileName;
    }

    private static void AppendCommandLineArgument(StringBuilder sb, string argument)
    {
        if (string.IsNullOrEmpty(argument))
        {
            sb.Append("\"\"");
            return;
        }

        var needsQuotes = false;
        foreach (var ch in argument)
        {
            if (char.IsWhiteSpace(ch) || ch == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            sb.Append(argument);
            return;
        }

        sb.Append('"');
        var idx = 0;
        while (idx < argument.Length)
        {
            var backslashes = 0;
            while (idx < argument.Length && argument[idx] == '\\')
            {
                backslashes++;
                idx++;
            }

            if (idx == argument.Length)
            {
                sb.Append('\\', backslashes * 2);
                break;
            }

            if (argument[idx] == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(argument[idx]);
            }

            idx++;
        }
        sb.Append('"');
    }

    private static IntPtr BuildUnicodeEnvironmentBlock(IDictionary<string, string?> env)
    {
        var entries = env
            .Where(kv => !string.IsNullOrEmpty(kv.Key) && kv.Value is not null)
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();
        foreach (var kv in entries)
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');

        var chars = sb.ToString().ToCharArray();
        var ptr = Marshal.AllocHGlobal(chars.Length * sizeof(char));
        Marshal.Copy(chars, 0, ptr, chars.Length);
        return ptr;
    }

    private static string? NormalizeDirPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSameOrSubdirectory(string baseDir, string candidate)
    {
        if (string.Equals(baseDir, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsStrictSubdirectory(baseDir, candidate);
    }

    private static bool IsStrictSubdirectory(string baseDir, string candidate)
    {
        var prefix = baseDir.EndsWith(Path.DirectorySeparatorChar)
            ? baseDir
            : baseDir + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class SafeWin32Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeWin32Handle()
            : base(ownsHandle: true)
        {
        }

        public SafeWin32Handle(IntPtr preexistingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(preexistingHandle);
        }

        protected override bool ReleaseHandle()
            => !OperatingSystem.IsWindows() || CloseHandle(handle);
    }

    internal sealed class SafeLocalAllocHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeLocalAllocHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle()
            => !OperatingSystem.IsWindows() || LocalFree(handle) == IntPtr.Zero;
    }

    internal sealed class LowIntegrityLabelScope : IDisposable
    {
        private readonly List<(string Path, SafeLocalAllocHandle OriginalSd, IntPtr OriginalSacl)> _entries = [];
        private int _disposed;

        internal void Track(string path, SafeLocalAllocHandle originalSd, IntPtr originalSacl)
            => _entries.Add((path, originalSd, originalSacl));

        public int TrackedDirectoryCount => _entries.Count;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var (path, sd, sacl) = _entries[i];
                try
                {
                    if (OperatingSystem.IsWindows() && Directory.Exists(path))
                    {
                        _ = SetNamedSecurityInfoW(
                            path,
                            SeFileObject,
                            LabelSecurityInformation,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            sacl);
                    }
                }
                catch
                {
                    // Best-effort label restoration.
                }
                finally
                {
                    sd.Dispose();
                }
            }

            _entries.Clear();
        }
    }

    public sealed class SandboxedProcessHandle : IDisposable
    {
        private readonly SafeWin32Handle? _processHandle;
        private readonly Process? _fallbackProcess;
        private readonly SupervisedProcessHandle? _supervisedHandle;
        private readonly WindowsJobObject _jobObject;
        private readonly LowIntegrityLabelScope? _lowIntegrityScope;
        private readonly bool _ownsJob;
        private int _disposed;

        internal SandboxedProcessHandle(
            int pid,
            SafeWin32Handle? processHandle,
            Process? fallbackProcess,
            StreamReader standardOutput,
            StreamReader standardError,
            WindowsJobObject jobObject,
            LowIntegrityLabelScope? lowIntegrityScope,
            SandboxExecutionDiagnostic diagnostic)
        {
            Pid = pid;
            _processHandle = processHandle;
            _fallbackProcess = fallbackProcess;
            StandardOutput = standardOutput;
            StandardError = standardError;
            _jobObject = jobObject;
            _lowIntegrityScope = lowIntegrityScope;
            _ownsJob = true;
            Diagnostic = diagnostic;
        }

        internal SandboxedProcessHandle(
            SupervisedProcessHandle supervisedHandle,
            StreamReader standardOutput,
            StreamReader standardError,
            WindowsJobObject jobObject,
            LowIntegrityLabelScope? lowIntegrityScope,
            SandboxExecutionDiagnostic diagnostic,
            bool ownsJob = true)
        {
            _supervisedHandle = supervisedHandle ?? throw new ArgumentNullException(nameof(supervisedHandle));
            Pid = supervisedHandle.ProcessId;
            StandardOutput = standardOutput ?? throw new ArgumentNullException(nameof(standardOutput));
            StandardError = standardError ?? throw new ArgumentNullException(nameof(standardError));
            _jobObject = jobObject ?? throw new ArgumentNullException(nameof(jobObject));
            _lowIntegrityScope = lowIntegrityScope;
            _ownsJob = ownsJob;
            Diagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
        }

        public int Pid { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }
        public SandboxExecutionDiagnostic Diagnostic { get; }

        public bool HasExited
        {
            get
            {
                if (_supervisedHandle is not null)
                {
                    return _supervisedHandle.HasExited;
                }

                if (_fallbackProcess is not null)
                {
                    return _fallbackProcess.HasExited;
                }

                if (_processHandle is null || _processHandle.IsInvalid || _processHandle.IsClosed)
                {
                    return true;
                }

                return WaitForSingleObject(_processHandle, 0) == WaitObject0;
            }
        }

        public bool TryGetExitCode(out int exitCode)
        {
            if (_supervisedHandle is not null)
            {
                return _supervisedHandle.TryGetExitCode(out exitCode);
            }

            if (_fallbackProcess is not null)
            {
                if (_fallbackProcess.HasExited)
                {
                    exitCode = _fallbackProcess.ExitCode;
                    return true;
                }

                exitCode = -1;
                return false;
            }

            if (_processHandle is not null &&
                !_processHandle.IsInvalid &&
                !_processHandle.IsClosed &&
                GetExitCodeProcess(_processHandle, out var rawCode) &&
                rawCode != StillActive)
            {
                exitCode = unchecked((int)rawCode);
                return true;
            }

            exitCode = -1;
            return false;
        }

        public async Task WaitForExitAsync(CancellationToken ct = default)
        {
            if (_supervisedHandle is not null)
            {
                await _supervisedHandle.WaitForExitAsync(ct).ConfigureAwait(false);
                return;
            }

            if (_fallbackProcess is not null)
            {
                await _fallbackProcess.WaitForExitAsync(ct).ConfigureAwait(false);
                return;
            }

            if (_processHandle is null || _processHandle.IsInvalid || _processHandle.IsClosed)
            {
                return;
            }

            if (WaitForSingleObject(_processHandle, 0) == WaitObject0)
            {
                return;
            }

            if (!DuplicateHandle(
                    GetCurrentProcess(),
                    _processHandle,
                    GetCurrentProcess(),
                    out var dupWaitHandle,
                    0,
                    bInheritHandle: false,
                    DuplicateSameAccess))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateHandle failed while waiting for sandboxed process.");
            }

            using var waitHandle = new ProcessWaitHandle(dupWaitHandle);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            RegisteredWaitHandle? reg = null;
            using var ctr = ct.Register(() => tcs.TrySetCanceled(ct));
            reg = ThreadPool.RegisterWaitForSingleObject(
                waitHandle,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                tcs,
                Timeout.Infinite,
                executeOnlyOnce: true);

            try
            {
                await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                reg.Unregister(null);
            }
        }

        public void KillTree()
        {
            if (_ownsJob)
            {
                try
                {
                    _jobObject.Dispose();
                }
                catch
                {
                }
            }

            if (_supervisedHandle is not null)
            {
                try
                {
                    _supervisedHandle.KillTree();
                }
                catch
                {
                }
                return;
            }

            if (_fallbackProcess is not null)
            {
                try
                {
                    if (!_fallbackProcess.HasExited)
                    {
                        _fallbackProcess.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
                return;
            }

            if (_processHandle is not null && !_processHandle.IsInvalid && !_processHandle.IsClosed)
            {
                try
                {
                    if (WaitForSingleObject(_processHandle, 0) != WaitObject0)
                    {
                        TerminateProcess(_processHandle, 1);
                    }
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try { StandardOutput.Dispose(); } catch { }
            try { StandardError.Dispose(); } catch { }
            try { _supervisedHandle?.Dispose(); } catch { }
            if (_ownsJob)
            {
                try { _jobObject.Dispose(); } catch { }
            }
            try { _processHandle?.Dispose(); } catch { }
            try { _fallbackProcess?.Dispose(); } catch { }
            try { _lowIntegrityScope?.Dispose(); } catch { }
        }

        private sealed class ProcessWaitHandle : WaitHandle
        {
            public ProcessWaitHandle(SafeWaitHandle handle)
            {
                SafeWaitHandle = handle;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenMandatoryLabel
    {
        public SidAndAttributes Label;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(
        out SafeFileHandle hReadPipe,
        out SafeFileHandle hWritePipe,
        ref SecurityAttributes lpPipeAttributes,
        uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(
        SafeHandle hObject,
        uint dwMask,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        SafeHandle hSourceHandle,
        IntPtr hTargetProcessHandle,
        out SafeWaitHandle lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWin32Handle hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeHandle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeHandle hProcess, uint uExitCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out SafeWin32Handle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(
        SafeWin32Handle existingTokenHandle,
        uint flags,
        uint disableSidCount,
        IntPtr sidsToDisable,
        uint deletePrivilegeCount,
        IntPtr privilegesToDelete,
        uint restrictedSidCount,
        IntPtr sidsToRestrict,
        out SafeWin32Handle newTokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        SafeWin32Handle hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out SafeWin32Handle phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(
        SafeWin32Handle tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSidToSidW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSidToSidW(
        string stringSid,
        out SafeLocalAllocHandle sid);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out SafeLocalAllocHandle securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorSacl(
        SafeLocalAllocHandle pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclPresent,
        out IntPtr pSacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclDefaulted);

    [DllImport("advapi32.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out SafeLocalAllocHandle ppSecurityDescriptor);

    [DllImport("advapi32.dll", EntryPoint = "SetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(
        SafeWin32Handle hToken,
        string? lpApplicationName,
        IntPtr lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoW lpStartupInfo,
        out ProcessInformation lpProcessInformation);
}
