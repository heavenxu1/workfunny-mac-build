using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;
using WorkFunny.Engine.Updates;
using WorkFunny.Engine.Voice;

namespace WorkFunny.Engine.Tests;

public sealed class ScreenCaptureTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_screencap_test_{Guid.NewGuid():N}");

    public ScreenCaptureTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void MixedDpiCoordinateMath_MapsDipsAndPhysicalPixelsAccurately()
    {
        var host = LoadHostAssembly();
        var serviceType = host.GetType("WorkFunny.Host.Services.ScreenCaptureService", throwOnError: true)!;
        var physRectType = host.GetType("WorkFunny.Host.Services.PhysicalPixelRect", throwOnError: true)!;
        var dipRectType = host.GetType("WorkFunny.Host.Services.DipRect", throwOnError: true)!;

        // Monitor 1: 100% (96 DPI) at (0, 0), 1920x1080
        // Monitor 2: 200% (192 DPI) at (1920, 0), 3840x2160
        // Monitor 3: 150% (144 DPI) at (-2560, 0), 2560x1440
        var mon2Bounds = Activator.CreateInstance(physRectType, 1920, 0, 3840, 2160)!;
        var mon3Bounds = Activator.CreateInstance(physRectType, -2560, 0, 2560, 1440)!;

        var physToWinDips = serviceType.GetMethod("PhysicalToWindowDips", BindingFlags.Public | BindingFlags.Static)!;
        var localDipsToPhys = serviceType.GetMethod("LocalDipsToPhysicalRect", BindingFlags.Public | BindingFlags.Static)!;
        var physToLocalDips = serviceType.GetMethod("PhysicalToLocalDips", BindingFlags.Public | BindingFlags.Static)!;

        // 200% monitor: 3840x2160 physical -> 1920x1080 DIPs
        var mon2WinDips = physToWinDips.Invoke(null, [mon2Bounds, 192u, 192u])!;
        Assert.Equal(960.0, (double)dipRectType.GetProperty("Left")!.GetValue(mon2WinDips)!);
        Assert.Equal(1920.0, (double)dipRectType.GetProperty("Width")!.GetValue(mon2WinDips)!);
        Assert.Equal(1080.0, (double)dipRectType.GetProperty("Height")!.GetValue(mon2WinDips)!);

        // Selection on 200% monitor: local DIP (100, 50, 200, 150) -> physical (1920 + 200, 100, 400, 300)
        var selMon2Dips = Activator.CreateInstance(dipRectType, 100.0, 50.0, 200.0, 150.0)!;
        var selMon2Phys = localDipsToPhys.Invoke(null, [selMon2Dips, mon2Bounds, 192u, 192u])!;
        Assert.Equal(2120, (int)physRectType.GetProperty("X")!.GetValue(selMon2Phys)!);
        Assert.Equal(100, (int)physRectType.GetProperty("Y")!.GetValue(selMon2Phys)!);
        Assert.Equal(400, (int)physRectType.GetProperty("Width")!.GetValue(selMon2Phys)!);
        Assert.Equal(300, (int)physRectType.GetProperty("Height")!.GetValue(selMon2Phys)!);

        // Round-trip back to local DIPs
        var roundTripDips = physToLocalDips.Invoke(null, [selMon2Phys, mon2Bounds, 192u, 192u])!;
        Assert.Equal(100.0, (double)dipRectType.GetProperty("Left")!.GetValue(roundTripDips)!);
        Assert.Equal(50.0, (double)dipRectType.GetProperty("Top")!.GetValue(roundTripDips)!);
        Assert.Equal(200.0, (double)dipRectType.GetProperty("Width")!.GetValue(roundTripDips)!);
        Assert.Equal(150.0, (double)dipRectType.GetProperty("Height")!.GetValue(roundTripDips)!);

        // 150% monitor with negative X origin (-2560): local DIP (200, 100, 400, 200) -> physical (-2560 + 300, 150, 600, 300)
        var selMon3Dips = Activator.CreateInstance(dipRectType, 200.0, 100.0, 400.0, 200.0)!;
        var selMon3Phys = localDipsToPhys.Invoke(null, [selMon3Dips, mon3Bounds, 144u, 144u])!;
        Assert.Equal(-2260, (int)physRectType.GetProperty("X")!.GetValue(selMon3Phys)!);
        Assert.Equal(150, (int)physRectType.GetProperty("Y")!.GetValue(selMon3Phys)!);
        Assert.Equal(600, (int)physRectType.GetProperty("Width")!.GetValue(selMon3Phys)!);
        Assert.Equal(300, (int)physRectType.GetProperty("Height")!.GetValue(selMon3Phys)!);

        // Clamping: selection extending past monitor right edge is clamped to monitor bounds
        var overflowDips = Activator.CreateInstance(dipRectType, 1800.0, 1000.0, 500.0, 500.0)!;
        var clampedPhys = localDipsToPhys.Invoke(null, [overflowDips, mon2Bounds, 192u, 192u])!;
        Assert.Equal(1920 + 3600, (int)physRectType.GetProperty("X")!.GetValue(clampedPhys)!);
        Assert.Equal(240, (int)physRectType.GetProperty("Width")!.GetValue(clampedPhys)!);
        Assert.Equal(160, (int)physRectType.GetProperty("Height")!.GetValue(clampedPhys)!);

        // Negative counter-example: empty DIP rect yields empty physical rect
        var emptyDips = Activator.CreateInstance(dipRectType, 10.0, 10.0, 0.0, 50.0)!;
        var emptyPhys = localDipsToPhys.Invoke(null, [emptyDips, mon2Bounds, 192u, 192u])!;
        Assert.True((bool)physRectType.GetProperty("IsEmpty")!.GetValue(emptyPhys)!);
    }

    [Fact]
    public void EnsureSecureCaptureDirectory_EnforcesCurrentUserOnlyNtfsAcl()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var host = LoadHostAssembly();
        var serviceType = host.GetType("WorkFunny.Host.Services.ScreenCaptureService", throwOnError: true)!;
        var captureDir = Path.Combine(_tempDir, "secure-captures");
        var service = Activator.CreateInstance(serviceType, captureDir)!;

        var ensureMethod = serviceType.GetMethod("EnsureSecureCaptureDirectory", BindingFlags.Public | BindingFlags.Instance)!;
        var actualDir = (string)ensureMethod.Invoke(service, [null])!;

        Assert.True(Directory.Exists(actualDir));

        var security = new DirectoryInfo(actualDir).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();

        var currentUserSid = WindowsIdentity.GetCurrent().User!;
        Assert.Single(rules);
        Assert.Equal(currentUserSid, rules[0].IdentityReference);
        Assert.Equal(AccessControlType.Allow, rules[0].AccessControlType);
        Assert.True((rules[0].FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);

        // Ensure Everyone (S-1-1-0) and Builtin Users (S-1-5-32-545) have no rules
        var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        foreach (var rule in rules)
        {
            Assert.False(rule.IdentityReference.Equals(everyoneSid));
            Assert.False(rule.IdentityReference.Equals(usersSid));
        }
    }

    [Fact]
    public void CleanupExpiredCaptures_DeletesExpiredPreservesFreshAndHandlesMissingOrLocked()
    {
        var host = LoadHostAssembly();
        var serviceType = host.GetType("WorkFunny.Host.Services.ScreenCaptureService", throwOnError: true)!;
        var cleanupResultType = host.GetType("WorkFunny.Host.Services.ScreenCaptureCleanupResult", throwOnError: true)!;
        var cleanupMethod = serviceType.GetMethod("CleanupExpiredCaptures", BindingFlags.Public | BindingFlags.Instance)!;

        // Negative 1: missing directory does not throw and returns (0, 0, 0)
        var missingDir = Path.Combine(_tempDir, "does-not-exist");
        var serviceMissing = Activator.CreateInstance(serviceType, missingDir)!;
        var missingRes = cleanupMethod.Invoke(serviceMissing, [TimeSpan.FromHours(1), null, null])!;
        Assert.Equal(0, (int)cleanupResultType.GetProperty("DeletedCount")!.GetValue(missingRes)!);
        Assert.Equal(0, (int)cleanupResultType.GetProperty("PreservedCount")!.GetValue(missingRes)!);
        Assert.Equal(0, (int)cleanupResultType.GetProperty("FailedCount")!.GetValue(missingRes)!);

        // Negative 2: negative TTL throws ArgumentOutOfRangeException
        var ex = Assert.Throws<TargetInvocationException>(() =>
            cleanupMethod.Invoke(serviceMissing, [TimeSpan.FromSeconds(-1), null, null]));
        Assert.IsType<ArgumentOutOfRangeException>(ex.InnerException);

        // Positive + locked file test
        var captureDir = Path.Combine(_tempDir, "ttl-captures");
        Directory.CreateDirectory(captureDir);
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        var expiredFile = Path.Combine(captureDir, "old.png");
        var freshFile = Path.Combine(captureDir, "fresh.png");
        var lockedExpiredFile = Path.Combine(captureDir, "locked.png");

        File.WriteAllBytes(expiredFile, [1, 2, 3]);
        File.WriteAllBytes(freshFile, [4, 5, 6]);
        File.WriteAllBytes(lockedExpiredFile, [7, 8, 9]);

        File.SetLastWriteTimeUtc(expiredFile, now.UtcDateTime.AddHours(-2));
        File.SetLastWriteTimeUtc(freshFile, now.UtcDateTime.AddMinutes(-10));
        File.SetLastWriteTimeUtc(lockedExpiredFile, now.UtcDateTime.AddHours(-3));

        var service = Activator.CreateInstance(serviceType, captureDir)!;
        using var lockStream = new FileStream(lockedExpiredFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var res = cleanupMethod.Invoke(service, [TimeSpan.FromHours(1), null, now])!;
        Assert.Equal(1, (int)cleanupResultType.GetProperty("DeletedCount")!.GetValue(res)!);
        Assert.Equal(1, (int)cleanupResultType.GetProperty("PreservedCount")!.GetValue(res)!);
        Assert.Equal(1, (int)cleanupResultType.GetProperty("FailedCount")!.GetValue(res)!);

        Assert.False(File.Exists(expiredFile));
        Assert.True(File.Exists(freshFile));
        Assert.True(File.Exists(lockedExpiredFile));
    }

    [Fact]
    public void WindowDisplayAffinity_And_OffscreenCropAndPngEncoding_WorkCorrectly()
    {
        var host = LoadHostAssembly();
        var serviceType = host.GetType("WorkFunny.Host.Services.ScreenCaptureService", throwOnError: true)!;
        var physRectType = host.GetType("WorkFunny.Host.Services.PhysicalPixelRect", throwOnError: true)!;

        // Verify WDA_EXCLUDEFROMCAPTURE constant
        var wdaField = serviceType.GetField("WdaExcludeFromCapture", BindingFlags.Public | BindingFlags.Static)!;
        Assert.Equal(0x00000011u, (uint)wdaField.GetValue(null)!);

        // Negative: zero HWND fails closed without throwing
        var trySetAffinity = serviceType.GetMethod("TrySetWindowExcludeFromCapture", BindingFlags.Public | BindingFlags.Static)!;
        object?[] affinityArgs = [IntPtr.Zero, 0];
        var ok = (bool)trySetAffinity.Invoke(null, affinityArgs)!;
        Assert.False(ok);
        Assert.NotEqual(0, (int)affinityArgs[1]!);

        // Positive: create 4x4 BGRA bitmap, crop 2x2 region at (1, 1), encode as PNG
        var src = new byte[4 * 4 * 4];
        // Set pixel (1, 1) to Blue=(10,20,30,255) in BGRA -> (B=10, G=20, R=30, A=255)
        var p11 = (1 * 4 + 1) * 4;
        src[p11] = 10;
        src[p11 + 1] = 20;
        src[p11 + 2] = 30;
        src[p11 + 3] = 255;

        var cropMethod = serviceType.GetMethod("CropBgraBuffer", BindingFlags.Public | BindingFlags.Static)!;
        var cropRect = Activator.CreateInstance(physRectType, 1, 1, 2, 2)!;
        var cropped = (byte[])cropMethod.Invoke(null, [src, 4, 4, cropRect])!;

        Assert.Equal(2 * 2 * 4, cropped.Length);
        Assert.Equal((byte)10, cropped[0]);
        Assert.Equal((byte)20, cropped[1]);
        Assert.Equal((byte)30, cropped[2]);

        var encodeMethod = serviceType.GetMethod("EncodeBgraToPng", BindingFlags.Public | BindingFlags.Static)!;
        var pngBytes = (byte[])encodeMethod.Invoke(null, [cropped, 2, 2, true])!;

        // Validate PNG signature & IHDR dimensions (2x2)
        Assert.True(pngBytes.Length > 32);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, pngBytes[..8]);
        Assert.Equal("IHDR"u8.ToArray(), pngBytes[12..16]);
        Assert.Equal(2, BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(16, 4)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(20, 4)));
        Assert.Equal("IEND"u8.ToArray(), pngBytes[^8..^4]);

        // Negative: disjoint crop throws ArgumentException
        var disjointRect = Activator.CreateInstance(physRectType, 10, 10, 2, 2)!;
        var cropEx = Assert.Throws<TargetInvocationException>(() =>
            cropMethod.Invoke(null, [src, 4, 4, disjointRect]));
        Assert.IsType<ArgumentException>(cropEx.InnerException);
    }

    [Fact]
    public void HostCapture_CapabilityRegistry_AllowsMainAndQuickAsk_AndDeniesCompanion()
    {
        Assert.True(RpcCapabilityRegistry.TryGet("host.capture", out var descriptor));
        Assert.NotNull(descriptor);
        Assert.Equal(RpcCapabilityClass.HostControl, descriptor!.CapabilityClass);
        Assert.Equal(NativeConfirmationRule.Never, descriptor.ConfirmationRule);

        var mainEval = RpcCapabilityRegistry.EvaluateAccess(RpcExecutionContext.Main(), "host.capture");
        Assert.True(mainEval.IsRegistered);
        Assert.True(mainEval.IsTrustLevelAllowed);
        Assert.False(mainEval.RequiresNativeConfirmation);
        Assert.Null(mainEval.DenialReason);

        var quickAskEval = RpcCapabilityRegistry.EvaluateAccess(RpcExecutionContext.QuickAsk(), "host.capture");
        Assert.True(quickAskEval.IsRegistered);
        Assert.True(quickAskEval.IsTrustLevelAllowed);
        Assert.False(quickAskEval.RequiresNativeConfirmation);
        Assert.Null(quickAskEval.DenialReason);

        var companionEval = RpcCapabilityRegistry.EvaluateAccess(RpcExecutionContext.Companion(), "host.capture");
        Assert.True(companionEval.IsRegistered);
        Assert.False(companionEval.IsTrustLevelAllowed);
        Assert.False(string.IsNullOrWhiteSpace(companionEval.DenialReason));
    }

    [Fact]
    public async Task HostRpcRouter_HostCapture_RoutesSuccess_Cancellation_AndDeniesCompanion()
    {
        var host = LoadHostAssembly();
        var routerType = host.GetType("WorkFunny.Host.Services.HostRpcRouter", throwOnError: true)!;
        var uiUpdateType = host.GetType("WorkFunny.Host.Services.UiUpdateService", throwOnError: true)!;
        var appUpdateType = host.GetType("WorkFunny.Host.Services.AppUpdateService", throwOnError: true)!;
        var voiceCaptureType = host.GetType("WorkFunny.Host.Services.VoiceCaptureService", throwOnError: true)!;
        var captureResultType = host.GetType("WorkFunny.Host.Services.ScreenCaptureResult", throwOnError: true)!;
        var physRectType = host.GetType("WorkFunny.Host.Services.PhysicalPixelRect", throwOnError: true)!;

        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHttpHandler());
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "capture-router.db"));
        using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var logger = new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs"));
        var dispatcher = new RpcDispatcher(store, cloud, chat, http, logger: logger, requireExplicitExecutionContext: true);

        using var uiUpdate = (IDisposable)Activator.CreateInstance(uiUpdateType, [http])!;
        var appUpdateCtor = appUpdateType.GetConstructor([typeof(HttpClient), typeof(string), typeof(AuthenticodePinningVerifier)])!;
        using var appUpdate = (IDisposable)appUpdateCtor.Invoke([http, Path.Combine(_tempDir, "updates"), null]);
        var modelDownloader = new ModelDownloadService(http, Path.Combine(_tempDir, "models"));
        var voiceEngine = new VoiceEngine(modelDownloader);
        using var voiceCapture = (IDisposable)Activator.CreateInstance(voiceCaptureType, [voiceEngine, modelDownloader])!;

        var captureFilePath = Path.Combine(_tempDir, "capture-test.png");
        File.WriteAllBytes(captureFilePath, [137, 80, 78, 71]);

        object? nextCaptureResult = null;
        Func<CancellationToken, Task<object?>> captureImpl = _ => Task.FromResult(nextCaptureResult);
        var captureDelegate = (Delegate)typeof(ScreenCaptureTests)
            .GetMethod(nameof(CreateCaptureDelegate), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(captureResultType)
            .Invoke(null, [captureImpl])!;

        var router = Activator.CreateInstance(routerType, [
            store,
            chat,
            dispatcher,
            uiUpdate,
            appUpdate,
            voiceCapture,
            FailClosedElevationConfirmService.Instance,
            null,
            null,
            null,
            null,
            logger,
            null,
            null,
            captureDelegate
        ])!;

        var routeMethod = routerType.GetMethod("RouteAsync", [typeof(RpcRequest), typeof(RpcExecutionContext), typeof(CancellationToken)])!;
        Task<RpcResponse> InvokeRouteAsync(object targetRouter, RpcRequest req, RpcExecutionContext ctx)
            => (Task<RpcResponse>)routeMethod.Invoke(targetRouter, [req, ctx, CancellationToken.None])!;

        // 1. Positive: valid capture returns metadata + connection-bound grantToken for MainWebView & QuickAskWebView
        var bounds = Activator.CreateInstance(physRectType, 100, 200, 640, 480)!;
        var capturedAt = new DateTimeOffset(2026, 12, 5, 12, 30, 0, TimeSpan.Zero);
        nextCaptureResult = Activator.CreateInstance(
            captureResultType,
            captureFilePath,
            640,
            480,
            bounds,
            @"\\.\DISPLAY1",
            144u,
            "sRGB (DWM SDR tone-mapped BitBlt)",
            capturedAt)!;

        var quickAskRes = await InvokeRouteAsync(
            router,
            new RpcRequest("req", "cap-qa-1", "host.capture"),
            RpcExecutionContext.QuickAsk("qa-conn-1"));

        Assert.True(quickAskRes.Ok);
        var qaJson = JsonSerializer.SerializeToElement(quickAskRes.Data, RpcJsonOptions.Default);
        Assert.False(qaJson.GetProperty("cancelled").GetBoolean());
        var returnedPath = qaJson.GetProperty("filePath").GetString();
        var grantToken = qaJson.GetProperty("grantToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(returnedPath));
        Assert.False(string.IsNullOrWhiteSpace(grantToken));
        Assert.Equal(640, qaJson.GetProperty("width").GetInt32());
        Assert.Equal(480, qaJson.GetProperty("height").GetInt32());
        Assert.Equal(144u, qaJson.GetProperty("monitorDpi").GetUInt32());

        // Grant token is bound to qa-conn-1 and rejected for another connection
        chat.GrantTokens.ValidateAndResolveAccess(returnedPath, null, grantToken, "qa-conn-1", isWrite: false, out var validatedPath);
        Assert.Equal(returnedPath, validatedPath);
        Assert.Throws<UnauthorizedAccessException>(() =>
            chat.GrantTokens.ValidateAndResolveAccess(returnedPath, null, grantToken, "other-conn", isWrite: false, out _));

        // 2. Positive: user cancellation (handler returns null) returns { cancelled: true }
        nextCaptureResult = null;
        var cancelRes = await InvokeRouteAsync(
            router,
            new RpcRequest("req", "cap-cancel-1", "host.capture"),
            RpcExecutionContext.Main("main-conn-1"));

        Assert.True(cancelRes.Ok);
        var cancelJson = JsonSerializer.SerializeToElement(cancelRes.Data, RpcJsonOptions.Default);
        Assert.True(cancelJson.GetProperty("cancelled").GetBoolean());

        // 3. Negative: CompanionWebView is denied
        var companionRes = await InvokeRouteAsync(
            router,
            new RpcRequest("req", "cap-comp-1", "host.capture"),
            RpcExecutionContext.Companion("comp-conn-1"));

        Assert.False(companionRes.Ok);
        Assert.Equal("PERMISSION_DENIED", companionRes.Error?.Code);

        // 4. Negative: 14-arg constructor without capture handler returns INVALID_STATE
        var unconfiguredRouter = Activator.CreateInstance(routerType, [
            store,
            chat,
            dispatcher,
            uiUpdate,
            appUpdate,
            voiceCapture,
            FailClosedElevationConfirmService.Instance,
            null,
            null,
            null,
            null,
            logger,
            null,
            null
        ])!;
        var unconfiguredRes = await InvokeRouteAsync(
            unconfiguredRouter,
            new RpcRequest("req", "cap-unconf-1", "host.capture"),
            RpcExecutionContext.Main("main-conn-1"));

        Assert.False(unconfiguredRes.Ok);
        Assert.Equal("INVALID_STATE", unconfiguredRes.Error?.Code);
    }

    private static Delegate CreateCaptureDelegate<TResult>(Func<CancellationToken, Task<object?>> impl)
        => new Func<CancellationToken, Task<TResult?>>(async ct => (TResult?)await impl(ct).ConfigureAwait(false));

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static Assembly LoadHostAssembly()
    {
        var alreadyLoaded = AppDomain.CurrentDomain
            .GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "WorkFunny.Host", StringComparison.Ordinal));
        if (alreadyLoaded is not null)
        {
            return alreadyLoaded;
        }

        var repoRoot = FindRepoRoot();
        var preferredConfig = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string[] configs = preferredConfig == "Release" ? ["Release", "Debug"] : ["Debug", "Release"];

        string? hostDllPath = null;
        foreach (var cfg in configs)
        {
            var candidate = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "bin", cfg, "net10.0-windows", "WorkFunny.Host.dll");
            if (File.Exists(candidate))
            {
                hostDllPath = candidate;
                break;
            }
        }

        Assert.True(hostDllPath is not null, "Expected WorkFunny.Host.dll to be built before running ScreenCaptureTests.");
        var alc = new HostAssemblyLoadContext(hostDllPath!);
        return alc.LoadFromAssemblyPath(hostDllPath!);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop", "WorkFunny.Desktop.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate WorkFunny repository root.");
    }

    private sealed class HostAssemblyLoadContext(string hostDllPath) : AssemblyLoadContext(isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(hostDllPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (Default.Assemblies.Any(a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is not null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
