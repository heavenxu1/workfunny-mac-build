using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Wraps a Win32 Job Object to enforce process-tree cleanup on close, optional active process limits,
/// optional memory ceilings, and atomic child process attachment via <c>PROC_THREAD_ATTRIBUTE_JOB_LIST</c>
/// (with <c>CREATE_SUSPENDED</c> fallback). Safely acts as a no-op on non-Windows OSes.
/// Uses <see cref="SafeHandleZeroOrMinusOneIsInvalid"/> to eliminate finalizer/Dispose TOCTOU races.
/// </summary>
public sealed class WindowsJobObject : IDisposable
{
    public const uint JobObjectLimitActiveProcess = 0x00000008;
    public const uint JobObjectLimitJobMemory = 0x00000200;
    public const uint JobObjectLimitDieOnUnhandledException = 0x00000400;
    public const uint JobObjectLimitKillOnJobClose = 0x00002000;

    public const int DefaultActiveProcessLimit = 64;
    public const long DefaultJobMemoryLimitBytes = 2L * 1024 * 1024 * 1024;

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInsufficientBuffer = 122;

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;

    private const uint StartfUseShowWindow = 0x00000001;
    private const uint StartfUseStdHandles = 0x00000100;
    private const short SwHide = 0;

    private const uint HandleFlagInherit = 0x00000001;
    private const uint DuplicateSameAccess = 0x00000002;
    private const uint WaitObject0 = 0x00000000;
    private const uint StillActive = 259;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    // PROC_THREAD_ATTRIBUTE_HANDLE_LIST = (2 | 0x00020000)
    private static readonly IntPtr ProcThreadAttributeHandleList = new(0x00020002);
    // PROC_THREAD_ATTRIBUTE_JOB_LIST = (13 | 0x00020000)
    private static readonly IntPtr ProcThreadAttributeJobList = new(0x0002000D);

    private readonly SafeJobHandle? _jobHandle;
    private int _disposed;

    public WindowsJobObject(
        long jobMemoryLimitBytes = DefaultJobMemoryLimitBytes,
        int activeProcessLimit = DefaultActiveProcessLimit)
    {
        if (jobMemoryLimitBytes < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(jobMemoryLimitBytes),
                "Job memory limit bytes cannot be negative.");
        }

        if (activeProcessLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(activeProcessLimit),
                "Active process limit must be at least 1.");
        }

        JobMemoryLimitBytes = jobMemoryLimitBytes;
        ActiveProcessLimit = activeProcessLimit;

        var flags = JobObjectLimitKillOnJobClose
            | JobObjectLimitActiveProcess
            | JobObjectLimitDieOnUnhandledException;

        if (jobMemoryLimitBytes > 0)
        {
            flags |= JobObjectLimitJobMemory;
        }

        LimitFlags = flags;
        _jobHandle = InitializeKernelJobObject(flags, activeProcessLimit, jobMemoryLimitBytes);
    }

    public WindowsJobObject(JobObjectLimitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.JobMemoryLimitBytes is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Job memory limit bytes cannot be negative.");
        }

        if (options.ActiveProcessLimit is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Active process limit cannot be negative.");
        }

        JobMemoryLimitBytes = options.JobMemoryLimitBytes is > 0 ? options.JobMemoryLimitBytes.Value : 0;
        ActiveProcessLimit = options.ActiveProcessLimit is > 0 ? options.ActiveProcessLimit.Value : 0;

        uint flags = 0;
        if (options.KillOnJobClose)
        {
            flags |= JobObjectLimitKillOnJobClose;
        }

        if (options.DieOnUnhandledException)
        {
            flags |= JobObjectLimitDieOnUnhandledException;
        }

        if (ActiveProcessLimit > 0)
        {
            flags |= JobObjectLimitActiveProcess;
        }

        if (JobMemoryLimitBytes > 0)
        {
            flags |= JobObjectLimitJobMemory;
        }

        LimitFlags = flags;
        _jobHandle = InitializeKernelJobObject(flags, ActiveProcessLimit, JobMemoryLimitBytes);
    }

    public uint LimitFlags { get; }

    public int ActiveProcessLimit { get; }

    public long JobMemoryLimitBytes { get; }

    public int LastAssignErrorCode { get; private set; }

    public bool IsActive => OperatingSystem.IsWindows()
        && Volatile.Read(ref _disposed) == 0
        && _jobHandle is { IsInvalid: false, IsClosed: false };

    /// <summary>
    /// Attaches a running child process to this Job Object.
    /// Returns false cleanly on non-Windows or if the process has already exited or nested job attachment is restricted.
    /// </summary>
    public bool AssignProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var jobHandle = _jobHandle;
        if (jobHandle is null || jobHandle.IsInvalid)
        {
            return false;
        }

        var addedRef = false;
        try
        {
            jobHandle.DangerousAddRef(ref addedRef);
            if (Volatile.Read(ref _disposed) != 0 || jobHandle.IsClosed)
            {
                return false;
            }

            if (process.HasExited)
            {
                return false;
            }

            var processHandle = process.Handle;
            if (processHandle == IntPtr.Zero)
            {
                return false;
            }

            if (AssignProcessToJobObject(jobHandle, processHandle))
            {
                LastAssignErrorCode = 0;
                return true;
            }

            var err = Marshal.GetLastWin32Error();
            LastAssignErrorCode = err;

            if (err == ErrorAccessDenied || err == ErrorInvalidParameter || process.HasExited)
            {
                return false;
            }

            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // Process exited or handle no longer available.
            return false;
        }
        catch (Win32Exception ex)
        {
            LastAssignErrorCode = ex.NativeErrorCode;
            return false;
        }
        finally
        {
            if (addedRef)
            {
                jobHandle.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Starts a child process atomically attached to this Job Object via <c>PROC_THREAD_ATTRIBUTE_JOB_LIST</c>
    /// (falling back to <c>CREATE_SUSPENDED</c> + <c>AssignProcessToJobObject</c> + <c>ResumeThread</c> if needed).
    /// </summary>
    public SupervisedProcessHandle StartProcess(ProcessStartInfo psi, bool ownsJob = false)
        => StartProcessInternal(psi, ownsJob, resolvedFileName: null, resolvedArguments: null);

    /// <summary>
    /// Attempts to start a child process attached to this Job Object without throwing Win32/IO launch failures.
    /// </summary>
    public bool TryStartProcessInJob(
        ProcessStartInfo psi,
        out SupervisedProcessHandle? handle,
        bool ownsJob = false)
    {
        ArgumentNullException.ThrowIfNull(psi);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        try
        {
            handle = StartProcessInternal(psi, ownsJob, resolvedFileName: null, resolvedArguments: null);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            handle = null;
            return false;
        }
    }

    internal SupervisedProcessHandle StartProcessInternal(
        ProcessStartInfo psi,
        bool ownsJob,
        string? resolvedFileName,
        IReadOnlyList<string>? resolvedArguments)
    {
        ArgumentNullException.ThrowIfNull(psi);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var effectiveFileName = resolvedFileName ?? psi.FileName;
        var effectiveArgs = resolvedArguments ?? (psi.ArgumentList.Count > 0
            ? psi.ArgumentList.ToArray()
            : Array.Empty<string>());

        if (!OperatingSystem.IsWindows())
        {
            var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start process '{psi.FileName}'.");

            return new WindowsSupervisedProcessHandle(
                proc.Id,
                assignedToJob: false,
                effectiveFileName,
                effectiveArgs,
                processHandle: null,
                fallbackProcess: proc,
                psi.RedirectStandardInput ? proc.StandardInput.BaseStream : null,
                psi.RedirectStandardOutput ? proc.StandardOutput.BaseStream : null,
                psi.RedirectStandardError ? proc.StandardError.BaseStream : null,
                this,
                ownsJob);
        }

        var jobHandle = _jobHandle;
        if (jobHandle is null || jobHandle.IsInvalid)
        {
            throw new InvalidOperationException("Windows Job Object handle is not active.");
        }

        // Attempt 1: Atomic PROC_THREAD_ATTRIBUTE_JOB_LIST attachment via CreateProcessW + STARTUPINFOEXW.
        if (TryCreateProcessWithWin32(
                psi,
                jobHandle,
                useJobListAttribute: true,
                out var handle,
                out var win32Error,
                out var assignedToJob,
                effectiveFileName,
                effectiveArgs,
                ownsJob))
        {
            LastAssignErrorCode = assignedToJob ? 0 : LastAssignErrorCode;
            return handle!;
        }

        if (win32Error is ErrorFileNotFound or ErrorPathNotFound)
        {
            throw new Win32Exception(win32Error, $"Executable '{psi.FileName}' was not found.");
        }

        // Attempt 2: CREATE_SUSPENDED + AssignProcessToJobObject + ResumeThread fallback.
        if (TryCreateProcessWithWin32(
                psi,
                jobHandle,
                useJobListAttribute: false,
                out handle,
                out win32Error,
                out assignedToJob,
                effectiveFileName,
                effectiveArgs,
                ownsJob))
        {
            return handle!;
        }

        throw new Win32Exception(win32Error, $"CreateProcessW failed for '{psi.FileName}' with Win32 error {win32Error}.");
    }

    private bool TryCreateProcessWithWin32(
        ProcessStartInfo psi,
        SafeJobHandle jobHandle,
        bool useJobListAttribute,
        out SupervisedProcessHandle? handle,
        out int win32Error,
        out bool assignedToJob,
        string resolvedFileName,
        IReadOnlyList<string> resolvedArguments,
        bool ownsJob)
    {
        handle = null;
        win32Error = 0;
        assignedToJob = false;

        var redirectAny = psi.RedirectStandardInput || psi.RedirectStandardOutput || psi.RedirectStandardError;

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
        var attrListPtr = IntPtr.Zero;
        var attrListInitialized = false;
        var jobHandleArrayPtr = IntPtr.Zero;
        var handleListArrayPtr = IntPtr.Zero;

        var stdinReadRef = false;
        var stdoutWriteRef = false;
        var stderrWriteRef = false;
        var jobHandleRef = false;

        try
        {
            if (redirectAny)
            {
                if (psi.RedirectStandardInput)
                {
                    if (!CreatePipe(out stdinRead, out stdinWrite, ref sa, 0) ||
                        !SetHandleInformation(stdinWrite, HandleFlagInherit, 0))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }
                else
                {
                    stdinRead = CreateFileW(
                        "NUL",
                        GenericRead,
                        FileShareRead | FileShareWrite,
                        ref sa,
                        OpenExisting,
                        0,
                        IntPtr.Zero);
                    if (stdinRead.IsInvalid)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }

                if (psi.RedirectStandardOutput)
                {
                    if (!CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0) ||
                        !SetHandleInformation(stdoutRead, HandleFlagInherit, 0))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }
                else
                {
                    stdoutWrite = CreateFileW(
                        "NUL",
                        GenericWrite,
                        FileShareRead | FileShareWrite,
                        ref sa,
                        OpenExisting,
                        0,
                        IntPtr.Zero);
                    if (stdoutWrite.IsInvalid)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }

                if (psi.RedirectStandardError)
                {
                    if (!CreatePipe(out stderrRead, out stderrWrite, ref sa, 0) ||
                        !SetHandleInformation(stderrRead, HandleFlagInherit, 0))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }
                else
                {
                    stderrWrite = CreateFileW(
                        "NUL",
                        GenericWrite,
                        FileShareRead | FileShareWrite,
                        ref sa,
                        OpenExisting,
                        0,
                        IntPtr.Zero);
                    if (stderrWrite.IsInvalid)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }

                stdinRead.DangerousAddRef(ref stdinReadRef);
                stdoutWrite.DangerousAddRef(ref stdoutWriteRef);
                stderrWrite.DangerousAddRef(ref stderrWriteRef);
            }

            var startupInfoEx = new StartupInfoExW
            {
                StartupInfo = new StartupInfoW
                {
                    cb = Marshal.SizeOf<StartupInfoExW>(),
                    dwFlags = (psi.CreateNoWindow ? StartfUseShowWindow : 0) |
                              (redirectAny ? StartfUseStdHandles : 0),
                    wShowWindow = psi.CreateNoWindow ? SwHide : (short)0,
                    hStdInput = redirectAny ? stdinRead!.DangerousGetHandle() : IntPtr.Zero,
                    hStdOutput = redirectAny ? stdoutWrite!.DangerousGetHandle() : IntPtr.Zero,
                    hStdError = redirectAny ? stderrWrite!.DangerousGetHandle() : IntPtr.Zero
                }
            };

            var attrCount = (useJobListAttribute ? 1 : 0) + (redirectAny ? 1 : 0);
            if (attrCount > 0)
            {
                nuint attrListSize = 0;
                InitializeProcThreadAttributeList(IntPtr.Zero, attrCount, 0, ref attrListSize);
                if (attrListSize == 0)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                attrListPtr = Marshal.AllocHGlobal((nint)attrListSize);
                if (!InitializeProcThreadAttributeList(attrListPtr, attrCount, 0, ref attrListSize))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                attrListInitialized = true;

                if (useJobListAttribute)
                {
                    jobHandle.DangerousAddRef(ref jobHandleRef);
                    if (Volatile.Read(ref _disposed) != 0 || jobHandle.IsClosed)
                    {
                        throw new ObjectDisposedException(nameof(WindowsJobObject));
                    }

                    jobHandleArrayPtr = Marshal.AllocHGlobal(IntPtr.Size);
                    Marshal.WriteIntPtr(jobHandleArrayPtr, jobHandle.DangerousGetHandle());
                    if (!UpdateProcThreadAttribute(
                            attrListPtr,
                            0,
                            ProcThreadAttributeJobList,
                            jobHandleArrayPtr,
                            (nuint)IntPtr.Size,
                            IntPtr.Zero,
                            IntPtr.Zero))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }

                if (redirectAny)
                {
                    var distinctHandles = new List<IntPtr>(3);
                    AddDistinctHandle(distinctHandles, startupInfoEx.StartupInfo.hStdInput);
                    AddDistinctHandle(distinctHandles, startupInfoEx.StartupInfo.hStdOutput);
                    AddDistinctHandle(distinctHandles, startupInfoEx.StartupInfo.hStdError);

                    var cbHandleList = distinctHandles.Count * IntPtr.Size;
                    handleListArrayPtr = Marshal.AllocHGlobal(cbHandleList);
                    for (var i = 0; i < distinctHandles.Count; i++)
                    {
                        Marshal.WriteIntPtr(handleListArrayPtr, i * IntPtr.Size, distinctHandles[i]);
                    }

                    if (!UpdateProcThreadAttribute(
                            attrListPtr,
                            0,
                            ProcThreadAttributeHandleList,
                            handleListArrayPtr,
                            (nuint)cbHandleList,
                            IntPtr.Zero,
                            IntPtr.Zero))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }

                startupInfoEx.lpAttributeList = attrListPtr;
            }

            var commandLine = BuildCommandLine(psi);
            cmdLinePtr = Marshal.StringToHGlobalUni(commandLine);
            envPtr = BuildUnicodeEnvironmentBlock(psi.Environment);
            var workingDir = string.IsNullOrWhiteSpace(psi.WorkingDirectory) ? null : psi.WorkingDirectory;

            var creationFlags = CreateUnicodeEnvironment | ExtendedStartupInfoPresent;
            if (psi.CreateNoWindow)
            {
                creationFlags |= CreateNoWindow;
            }

            if (!useJobListAttribute)
            {
                creationFlags |= CreateSuspended;
            }

            if (!CreateProcessW(
                    null,
                    cmdLinePtr,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: redirectAny,
                    creationFlags,
                    envPtr,
                    workingDir,
                    ref startupInfoEx,
                    out var procInfo))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            // Wrap Win32 process/thread handles immediately before any managed allocations that could throw.
            var processHandle = new SafeWin32Handle(procInfo.hProcess);
            var threadHandle = new SafeWin32Handle(procInfo.hThread);
            var pid = unchecked((int)procInfo.dwProcessId);
            FileStream? stdinStream = null;
            FileStream? stdoutStream = null;
            FileStream? stderrStream = null;

            try
            {
                if (useJobListAttribute)
                {
                    assignedToJob = true;
                }
                else
                {
                    assignedToJob = AssignProcessHandle(jobHandle, processHandle, out var assignErr);
                    if (!assignedToJob)
                    {
                        LastAssignErrorCode = assignErr;
                    }

                    if (ResumeThread(threadHandle) == uint.MaxValue)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        try { TerminateProcess(processHandle, 1); } catch { }
                        processHandle.Dispose();
                        threadHandle.Dispose();
                        return false;
                    }
                }

                threadHandle.Dispose();

                // Close child-side handles in parent so pipe EOF propagates cleanly when child exits.
                if (stdinReadRef) { stdinRead!.DangerousRelease(); stdinReadRef = false; }
                if (stdoutWriteRef) { stdoutWrite!.DangerousRelease(); stdoutWriteRef = false; }
                if (stderrWriteRef) { stderrWrite!.DangerousRelease(); stderrWriteRef = false; }
                stdinRead?.Dispose(); stdinRead = null;
                stdoutWrite?.Dispose(); stdoutWrite = null;
                stderrWrite?.Dispose(); stderrWrite = null;

                if (stdinWrite is not null)
                {
                    stdinStream = new FileStream(stdinWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
                    stdinWrite = null;
                }

                if (stdoutRead is not null)
                {
                    stdoutStream = new FileStream(stdoutRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
                    stdoutRead = null;
                }

                if (stderrRead is not null)
                {
                    stderrStream = new FileStream(stderrRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
                    stderrRead = null;
                }

                handle = new WindowsSupervisedProcessHandle(
                    pid,
                    assignedToJob,
                    resolvedFileName,
                    resolvedArguments,
                    processHandle,
                    fallbackProcess: null,
                    stdinStream,
                    stdoutStream,
                    stderrStream,
                    this,
                    ownsJob);

                return true;
            }
            catch
            {
                try { stdinStream?.Dispose(); } catch { }
                try { stdoutStream?.Dispose(); } catch { }
                try { stderrStream?.Dispose(); } catch { }
                try { TerminateProcess(processHandle, 1); } catch { }
                processHandle.Dispose();
                threadHandle.Dispose();
                throw;
            }
        }
        finally
        {
            if (jobHandleRef) jobHandle.DangerousRelease();
            if (stdinReadRef && stdinRead is not null) stdinRead.DangerousRelease();
            if (stdoutWriteRef && stdoutWrite is not null) stdoutWrite.DangerousRelease();
            if (stderrWriteRef && stderrWrite is not null) stderrWrite.DangerousRelease();

            if (attrListInitialized && attrListPtr != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrListPtr);
            }

            if (attrListPtr != IntPtr.Zero) Marshal.FreeHGlobal(attrListPtr);
            if (jobHandleArrayPtr != IntPtr.Zero) Marshal.FreeHGlobal(jobHandleArrayPtr);
            if (handleListArrayPtr != IntPtr.Zero) Marshal.FreeHGlobal(handleListArrayPtr);
            if (cmdLinePtr != IntPtr.Zero) Marshal.FreeHGlobal(cmdLinePtr);
            if (envPtr != IntPtr.Zero) Marshal.FreeHGlobal(envPtr);

            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            stdoutRead?.Dispose();
            stdoutWrite?.Dispose();
            stderrRead?.Dispose();
            stderrWrite?.Dispose();
        }
    }

    internal bool TryAssignProcessHandle(IntPtr processHandle, out int errorCode)
    {
        errorCode = 0;
        if (!OperatingSystem.IsWindows() || processHandle == IntPtr.Zero || processHandle == new IntPtr(-1))
        {
            return false;
        }

        var jobHandle = _jobHandle;
        if (jobHandle is null || jobHandle.IsInvalid)
        {
            return false;
        }

        var jobRef = false;
        try
        {
            jobHandle.DangerousAddRef(ref jobRef);
            if (Volatile.Read(ref _disposed) != 0 || jobHandle.IsClosed)
            {
                return false;
            }

            if (AssignProcessToJobObject(jobHandle, processHandle))
            {
                LastAssignErrorCode = 0;
                return true;
            }

            errorCode = Marshal.GetLastWin32Error();
            LastAssignErrorCode = errorCode;
            return false;
        }
        finally
        {
            if (jobRef) jobHandle.DangerousRelease();
        }
    }

    private bool AssignProcessHandle(SafeJobHandle jobHandle, SafeWin32Handle processHandle, out int errorCode)
    {
        errorCode = 0;
        var jobRef = false;
        var procRef = false;
        try
        {
            jobHandle.DangerousAddRef(ref jobRef);
            processHandle.DangerousAddRef(ref procRef);

            if (Volatile.Read(ref _disposed) != 0 || jobHandle.IsClosed || processHandle.IsClosed)
            {
                return false;
            }

            if (AssignProcessToJobObject(jobHandle, processHandle.DangerousGetHandle()))
            {
                LastAssignErrorCode = 0;
                return true;
            }

            errorCode = Marshal.GetLastWin32Error();
            return false;
        }
        finally
        {
            if (procRef) processHandle.DangerousRelease();
            if (jobRef) jobHandle.DangerousRelease();
        }
    }

    private static SafeJobHandle? InitializeKernelJobObject(uint flags, int activeProcessLimit, long jobMemoryLimitBytes)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var rawHandle = CreateJobObjectW(IntPtr.Zero, null);
        if (rawHandle == IntPtr.Zero || rawHandle == new IntPtr(-1))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create Windows Job Object.");
        }

        var jobHandle = new SafeJobHandle(rawHandle);
        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = flags,
                ActiveProcessLimit = activeProcessLimit > 0 ? (uint)activeProcessLimit : 0
            },
            JobMemoryLimit = jobMemoryLimitBytes > 0
                ? (nuint)Math.Min((ulong)jobMemoryLimitBytes, nuint.MaxValue)
                : 0
        };

        var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
            if (!SetInformationJobObject(jobHandle, JobObjectExtendedLimitInformationClass, ptr, (uint)size))
            {
                var err = Marshal.GetLastWin32Error();
                jobHandle.Dispose();
                throw new Win32Exception(err, "Failed to configure Windows Job Object limits.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        return jobHandle;
    }

    private static void AddDistinctHandle(List<IntPtr> list, IntPtr handle)
    {
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return;
        }

        if (!list.Contains(handle))
        {
            list.Add(handle);
        }
    }

    private static string BuildCommandLine(ProcessStartInfo psi)
    {
        var sb = new StringBuilder();
        AppendCommandLineArgument(sb, psi.FileName);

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

        if (entries.Count == 0)
        {
            sb.Append('\0');
        }

        sb.Append('\0');

        var chars = sb.ToString().ToCharArray();
        var ptr = Marshal.AllocHGlobal(chars.Length * sizeof(char));
        Marshal.Copy(chars, 0, ptr, chars.Length);
        return ptr;
    }

    /// <summary>
    /// Queries the live kernel Job Object limits for diagnostics and verification.
    /// </summary>
    public bool TryQueryLimits(out uint limitFlags, out int activeProcessLimit, out long jobMemoryLimitBytes)
    {
        limitFlags = 0;
        activeProcessLimit = 0;
        jobMemoryLimitBytes = 0;

        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var jobHandle = _jobHandle;
        if (jobHandle is null || jobHandle.IsInvalid)
        {
            return false;
        }

        var addedRef = false;
        var ptr = IntPtr.Zero;
        try
        {
            jobHandle.DangerousAddRef(ref addedRef);
            if (Volatile.Read(ref _disposed) != 0 || jobHandle.IsClosed)
            {
                return false;
            }

            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            ptr = Marshal.AllocHGlobal(size);
            if (!QueryInformationJobObject(
                    jobHandle,
                    JobObjectExtendedLimitInformationClass,
                    ptr,
                    (uint)size,
                    out _))
            {
                return false;
            }

            var info = Marshal.PtrToStructure<JobObjectExtendedLimitInformation>(ptr);
            limitFlags = info.BasicLimitInformation.LimitFlags;
            activeProcessLimit = unchecked((int)info.BasicLimitInformation.ActiveProcessLimit);
            jobMemoryLimitBytes = unchecked((long)info.JobMemoryLimit);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ptr);
            }
            if (addedRef)
            {
                jobHandle.DangerousRelease();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _jobHandle?.Dispose();
    }

    private sealed class WindowsSupervisedProcessHandle : SupervisedProcessHandle
    {
        private readonly SafeWin32Handle? _processHandle;
        private readonly Process? _fallbackProcess;
        private readonly WindowsJobObject _jobObject;
        private readonly bool _ownsJob;
        private int _disposed;

        public WindowsSupervisedProcessHandle(
            int processId,
            bool assignedToJob,
            string resolvedFileName,
            IReadOnlyList<string> resolvedArguments,
            SafeWin32Handle? processHandle,
            Process? fallbackProcess,
            Stream? standardInput,
            Stream? standardOutput,
            Stream? standardError,
            WindowsJobObject jobObject,
            bool ownsJob)
        {
            ProcessId = processId;
            AssignedToJob = assignedToJob;
            ResolvedFileName = resolvedFileName;
            ResolvedArguments = resolvedArguments;
            _processHandle = processHandle;
            _fallbackProcess = fallbackProcess;
            StandardInput = standardInput;
            StandardOutput = standardOutput;
            StandardError = standardError;
            _jobObject = jobObject;
            _ownsJob = ownsJob;
        }

        public override int ProcessId { get; }
        public override bool AssignedToJob { get; }
        public override string ResolvedFileName { get; }
        public override IReadOnlyList<string> ResolvedArguments { get; }
        public override Stream? StandardInput { get; }
        public override Stream? StandardOutput { get; }
        public override Stream? StandardError { get; }

        public override bool HasExited
        {
            get
            {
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

        public override bool TryGetExitCode(out int exitCode)
        {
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

        public override async Task WaitForExitAsync(CancellationToken ct = default)
        {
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
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateHandle failed while waiting for supervised process.");
            }

            using var waitHandle = new ProcessWaitHandle(dupWaitHandle);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var ctr = ct.Register(() => tcs.TrySetCanceled(ct));
            var reg = ThreadPool.RegisterWaitForSingleObject(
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

        public override void KillTree()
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

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try { StandardInput?.Dispose(); } catch { }
            try { StandardOutput?.Dispose(); } catch { }
            try { StandardError?.Dispose(); } catch { }

            if (_ownsJob)
            {
                try { _jobObject.Dispose(); } catch { }
            }

            try { _processHandle?.Dispose(); } catch { }
            try { _fallbackProcess?.Dispose(); } catch { }
        }

        private sealed class ProcessWaitHandle : WaitHandle
        {
            public ProcessWaitHandle(SafeWaitHandle handle)
            {
                SafeWaitHandle = handle;
            }
        }
    }

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle()
            : base(ownsHandle: true)
        {
        }

        public SafeJobHandle(IntPtr preexistingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(preexistingHandle);
        }

        protected override bool ReleaseHandle()
            => !OperatingSystem.IsWindows() || CloseHandle(handle);
    }

    private sealed class SafeWin32Handle : SafeHandleZeroOrMinusOneIsInvalid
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

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInfoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInfoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength,
        out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(
        out SafeFileHandle hReadPipe,
        out SafeFileHandle hWritePipe,
        ref SecurityAttributes lpPipeAttributes,
        uint nSize);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        ref SecurityAttributes lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList,
        int dwAttributeCount,
        uint dwFlags,
        ref nuint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        IntPtr Attribute,
        IntPtr lpValue,
        nuint cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        IntPtr lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoExW lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWin32Handle hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeWin32Handle hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWin32Handle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeWin32Handle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        SafeWin32Handle hSourceHandle,
        IntPtr hTargetProcessHandle,
        out SafeWaitHandle lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}

/// <summary>
/// Windows <see cref="IProcessSupervisor"/> implementation backed by <see cref="WindowsJobObject"/>
/// and <see cref="CmdShimResolver"/>.
/// </summary>
public sealed class WindowsProcessSupervisor : IProcessSupervisor
{
    public SupervisedProcessHandle Start(ProcessLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var resolved = spec.ResolveCmdShim
            ? CmdShimResolver.Resolve(spec.FileName, spec.Arguments)
            : new CmdShimResolution(spec.FileName, spec.Arguments, WasResolved: false);

        var psi = new ProcessStartInfo
        {
            FileName = resolved.FileName,
            UseShellExecute = false,
            RedirectStandardInput = spec.RedirectStandardInput,
            RedirectStandardOutput = spec.RedirectStandardOutput,
            RedirectStandardError = spec.RedirectStandardError,
            CreateNoWindow = spec.CreateNoWindow,
            WorkingDirectory = spec.WorkingDirectory ?? string.Empty
        };

        if (spec.RedirectStandardOutput)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
        }

        if (spec.RedirectStandardError)
        {
            psi.StandardErrorEncoding = Encoding.UTF8;
        }

        foreach (var arg in resolved.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (spec.FullEnvironment is not null)
        {
            psi.Environment.Clear();
            foreach (var kv in spec.FullEnvironment)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                {
                    psi.Environment[kv.Key] = kv.Value;
                }
            }
        }

        if (spec.EnvironmentOverrides is not null)
        {
            foreach (var kv in spec.EnvironmentOverrides)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    continue;
                }

                if (kv.Value is null)
                {
                    psi.Environment.Remove(kv.Key);
                }
                else
                {
                    psi.Environment[kv.Key] = kv.Value;
                }
            }
        }

        var job = new WindowsJobObject(spec.LimitOptions);
        try
        {
            return job.StartProcessInternal(
                psi,
                ownsJob: true,
                resolvedFileName: resolved.FileName,
                resolvedArguments: resolved.Arguments);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }
}
