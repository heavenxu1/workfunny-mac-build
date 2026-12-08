using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class CompanionBridgePopoutTests
{
    [Fact]
    public void CompanionBrowserWindow_DoesNotSetAllowsTransparency_AndEmbedsWebView2()
    {
        var repoRoot = FindRepoRoot();
        var xamlPath = Path.Combine(
            repoRoot,
            "desktop",
            "src",
            "WorkFunny.Host",
            "Views",
            "CompanionBrowserWindow.xaml");

        Assert.True(File.Exists(xamlPath), $"Expected XAML file at {xamlPath}");
        var xaml = File.ReadAllText(xamlPath);

        Assert.DoesNotContain("AllowsTransparency", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WebView2", xaml, StringComparison.Ordinal);
        Assert.Contains("CompanionWebView", xaml, StringComparison.Ordinal);

        var codeBehindPath = Path.Combine(
            repoRoot,
            "desktop",
            "src",
            "WorkFunny.Host",
            "Views",
            "CompanionBrowserWindow.xaml.cs");
        Assert.True(File.Exists(codeBehindPath), $"Expected code-behind file at {codeBehindPath}");
        var codeBehind = File.ReadAllText(codeBehindPath);
        Assert.Contains("DockBackRequested", codeBehind, StringComparison.Ordinal);
        Assert.Contains("BrowserWebView", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowsTransparency = true", codeBehind, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PopOut_And_DockBack_EnforceZeroRpcPolicy_And_ReattachAllSsrfInterceptors()
    {
        var host = LoadHostAssembly();
        var bridgeType = host.GetType("WorkFunny.Host.Services.WebView2CompanionBridge", throwOnError: true)!;
        var hostInterface = host.GetType("WorkFunny.Host.Services.ICompanionSurfaceHost", throwOnError: true)!;
        var coreInterface = host.GetType("WorkFunny.Host.Services.ICompanionCoreSurface", throwOnError: true)!;
        var navArgsType = host.GetType("WorkFunny.Host.Services.CompanionNavigationRequestArgs", throwOnError: true)!;
        var navCompletedType = host.GetType("WorkFunny.Host.Services.CompanionNavigationCompletedArgs", throwOnError: true)!;
        var webResourceArgsType = host.GetType("WorkFunny.Host.Services.CompanionWebResourceArgs", throwOnError: true)!;

        var dockedCoreState = new FakeCoreState("https://example.com/start", "Start");
        var popoutCoreState = new FakeCoreState(string.Empty, "Popout");

        var dockedHostState = new FakeHostState(() => dockedCoreState);
        var popoutHostState = new FakeHostState(() => popoutCoreState);

        var dockedHostProxy = CreateHostProxy(hostInterface, coreInterface, dockedHostState);
        var popoutHostProxy = CreateHostProxy(hostInterface, coreInterface, popoutHostState);
        Func<object> popoutFactory = () => popoutHostProxy;

        var paneEvents = new List<(string Status, string? Url, string? Detail)>();
        Action<string, string?, string?> showPaneCallback = (status, url, detail) =>
            paneEvents.Add((status, url, detail));

        Func<Func<Task>, CancellationToken, Task> uiRunner = (action, _) => action();
        Func<string, CancellationToken, Task<IPAddress[]>> publicDns = (_, _) =>
            Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });

        // Instantiate bridge via reflection using the testable constructor overload.
        var bridge = CreateBridge(
            bridgeType,
            hostInterface,
            dockedHostProxy,
            popoutFactory,
            showPaneCallback,
            uiRunner,
            publicDns);

        try
        {
            var isPoppedOutProp = bridgeType.GetProperty("IsPoppedOut", BindingFlags.Public | BindingFlags.Instance)!;
            var popOutMethod = bridgeType.GetMethod("PopOutAsync", BindingFlags.Public | BindingFlags.Instance)!;
            var dockBackMethod = bridgeType.GetMethod("DockBackAsync", BindingFlags.Public | BindingFlags.Instance)!;
            var navigateMethod = bridgeType.GetMethod("NavigateAsync", BindingFlags.Public | BindingFlags.Instance)!;

            // 1. Initial docked navigation
            dockedCoreState.OnNavigate = url =>
            {
                dockedCoreState.Source = url;
                dockedCoreState.RaiseNavigationCompleted(navCompletedType, 0, true);
            };
            await (Task)navigateMethod.Invoke(bridge, ["https://example.com/start", null, CancellationToken.None])!;

            Assert.False((bool)isPoppedOutProp.GetValue(bridge)!);
            Assert.False(dockedCoreState.IsWebMessageEnabled);
            Assert.False(dockedCoreState.AreHostObjectsAllowed);
            Assert.False(dockedCoreState.AreDevToolsEnabled);
            Assert.Equal(1, dockedCoreState.FilterAllCount);

            // 2. Pop out to independent CompanionBrowserWindow
            await (Task)popOutMethod.Invoke(bridge, [CancellationToken.None])!;

            Assert.True((bool)isPoppedOutProp.GetValue(bridge)!);
            Assert.True(popoutHostState.Shown);
            Assert.True(dockedCoreState.Disposed);
            Assert.Equal(0, dockedCoreState.TotalHandlerCount);

            // Zero-RPC policy enforced on pop-out CoreWebView2
            Assert.False(popoutCoreState.IsWebMessageEnabled);
            Assert.False(popoutCoreState.AreHostObjectsAllowed);
            Assert.False(popoutCoreState.AreDevToolsEnabled);
            Assert.Equal(1, popoutCoreState.FilterAllCount);
            Assert.Equal("https://example.com/start", popoutCoreState.LastNavigatedUrl);

            // All SSRF interceptors must be active on pop-out window
            AssertAllSsrfVectorsBlocked(popoutCoreState, navArgsType, webResourceArgsType);

            // Positive case on pop-out window: public HTTPS URL is allowed
            Assert.False(popoutCoreState.RaiseNavigationStarting(navArgsType, "https://docs.workfunny.example/guide", isRedirected: false));

            // 3. Mutate docked settings to insecure values while popped out, then dock back to MainWindow
            dockedCoreState.IsWebMessageEnabled = true;
            dockedCoreState.AreHostObjectsAllowed = true;
            dockedCoreState.AreDevToolsEnabled = true;

            await (Task)dockBackMethod.Invoke(bridge, [CancellationToken.None])!;

            Assert.False((bool)isPoppedOutProp.GetValue(bridge)!);
            Assert.True(popoutHostState.ClosedCalled);
            Assert.True(popoutCoreState.Disposed);
            Assert.Equal(0, popoutCoreState.TotalHandlerCount);
            Assert.Equal(0, popoutHostState.TotalEventHandlerCount);

            // Zero-RPC policy re-enforced on docked CoreWebView2
            Assert.False(dockedCoreState.IsWebMessageEnabled);
            Assert.False(dockedCoreState.AreHostObjectsAllowed);
            Assert.False(dockedCoreState.AreDevToolsEnabled);
            Assert.True(dockedCoreState.FilterAllCount >= 2);

            // All SSRF interceptors must be re-attached on docked window
            AssertAllSsrfVectorsBlocked(dockedCoreState, navArgsType, webResourceArgsType);

            // Positive case on docked window: public HTTPS URL is allowed
            Assert.False(dockedCoreState.RaiseNavigationStarting(navArgsType, "https://example.com/next", isRedirected: false));
        }
        finally
        {
            ((IDisposable)bridge).Dispose();
        }
    }

    [Fact]
    public async Task PopoutWindowClosed_DocksBackCleanly_And_DisposeWhilePoppedOutLeavesNoDanglingHandlers()
    {
        var host = LoadHostAssembly();
        var bridgeType = host.GetType("WorkFunny.Host.Services.WebView2CompanionBridge", throwOnError: true)!;
        var hostInterface = host.GetType("WorkFunny.Host.Services.ICompanionSurfaceHost", throwOnError: true)!;
        var coreInterface = host.GetType("WorkFunny.Host.Services.ICompanionCoreSurface", throwOnError: true)!;
        var navArgsType = host.GetType("WorkFunny.Host.Services.CompanionNavigationRequestArgs", throwOnError: true)!;
        var webResourceArgsType = host.GetType("WorkFunny.Host.Services.CompanionWebResourceArgs", throwOnError: true)!;

        var dockedCoreState = new FakeCoreState("https://example.com", "Docked");
        var popoutCore1 = new FakeCoreState(string.Empty, "Popout1");
        var popoutCore2 = new FakeCoreState(string.Empty, "Popout2");

        var dockedHostState = new FakeHostState(() => dockedCoreState);
        var popoutHosts = new Queue<FakeHostState>();
        var popoutHost1 = new FakeHostState(() => popoutCore1);
        var popoutHost2 = new FakeHostState(() => popoutCore2);
        popoutHosts.Enqueue(popoutHost1);
        popoutHosts.Enqueue(popoutHost2);

        var dockedProxy = CreateHostProxy(hostInterface, coreInterface, dockedHostState);
        Func<object> popoutFactory = () => CreateHostProxy(hostInterface, coreInterface, popoutHosts.Dequeue());

        var bridge = CreateBridge(
            bridgeType,
            hostInterface,
            dockedProxy,
            popoutFactory,
            (_, _, _) => { },
            (action, _) => action(),
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var isPoppedOutProp = bridgeType.GetProperty("IsPoppedOut", BindingFlags.Public | BindingFlags.Instance)!;
        var popOutMethod = bridgeType.GetMethod("PopOutAsync", BindingFlags.Public | BindingFlags.Instance)!;

        // Pop out #1, then simulate user closing the popout window via OS close button
        await (Task)popOutMethod.Invoke(bridge, [CancellationToken.None])!;
        Assert.True((bool)isPoppedOutProp.GetValue(bridge)!);

        popoutHost1.RaiseClosed();
        await Task.Delay(50);

        Assert.False((bool)isPoppedOutProp.GetValue(bridge)!);
        Assert.False(popoutHost1.ClosedCalled); // Already closing from Closed event; must not double-close
        Assert.Equal(0, popoutCore1.TotalHandlerCount);
        Assert.Equal(0, popoutHost1.TotalEventHandlerCount);
        Assert.False(dockedCoreState.IsWebMessageEnabled);
        Assert.False(dockedCoreState.AreHostObjectsAllowed);
        AssertAllSsrfVectorsBlocked(dockedCoreState, navArgsType, webResourceArgsType);

        // Pop out #2, then Dispose bridge directly while popped out
        await (Task)popOutMethod.Invoke(bridge, [CancellationToken.None])!;
        Assert.True((bool)isPoppedOutProp.GetValue(bridge)!);

        ((IDisposable)bridge).Dispose();

        Assert.False((bool)isPoppedOutProp.GetValue(bridge)!);
        Assert.True(popoutHost2.ClosedCalled);
        Assert.True(popoutCore2.Disposed);
        Assert.Equal(0, popoutCore2.TotalHandlerCount);
        Assert.Equal(0, popoutHost2.TotalEventHandlerCount);
    }

    private static void AssertAllSsrfVectorsBlocked(
        FakeCoreState coreState,
        Type navArgsType,
        Type webResourceArgsType)
    {
        // Direct SSRF targets
        Assert.True(coreState.RaiseNavigationStarting(navArgsType, "http://127.0.0.1/admin", isRedirected: false));
        Assert.True(coreState.RaiseNavigationStarting(navArgsType, "http://169.254.169.254/latest/meta-data/", isRedirected: false));
        Assert.True(coreState.RaiseNavigationStarting(navArgsType, "http://100.64.0.1/internal", isRedirected: false));
        Assert.True(coreState.RaiseNavigationStarting(navArgsType, "file:///C:/Windows/win.ini", isRedirected: false));

        // Redirect-to-loopback and redirect-to-about:blank
        Assert.True(coreState.RaiseNavigationStarting(navArgsType, "http://127.0.0.1/", isRedirected: true));
        Assert.True(coreState.RaiseNavigationStarting(navArgsType, "about:blank", isRedirected: true));

        // Frame (iframe) SSRF navigation
        Assert.True(coreState.RaiseFrameNavigationStarting(navArgsType, "http://127.0.0.1/secret", isRedirected: false));
        Assert.True(coreState.RaiseFrameNavigationStarting(navArgsType, "http://169.254.169.254/", isRedirected: false));
        Assert.True(coreState.RaiseFrameNavigationStarting(navArgsType, "file:///C:/secret.txt", isRedirected: false));
        Assert.True(coreState.RaiseFrameNavigationStarting(navArgsType, "about:blank", isRedirected: true));

        // WebResourceRequested SSRF (403 Forbidden)
        Assert.Equal(403, coreState.RaiseWebResourceRequested(webResourceArgsType, "http://127.0.0.1/api", isMainDocument: true));
        Assert.Equal(403, coreState.RaiseWebResourceRequested(webResourceArgsType, "http://169.254.169.254/latest", isMainDocument: false));
    }

    private static object CreateBridge(
        Type bridgeType,
        Type hostInterface,
        object dockedHostProxy,
        Func<object> popoutFactory,
        Action<string, string?, string?> showPaneCallback,
        Func<Func<Task>, CancellationToken, Task> uiRunner,
        Func<string, CancellationToken, Task<IPAddress[]>> asyncDnsResolver)
    {
        var funcType = typeof(Func<>).MakeGenericType(hostInterface);
        var adapterType = typeof(TypedFactoryAdapter<>).MakeGenericType(hostInterface);
        var adapter = Activator.CreateInstance(adapterType, popoutFactory)!;
        var invokeMethod = adapterType.GetMethod("Invoke")!;
        var hostFactoryDelegate = Delegate.CreateDelegate(funcType, adapter, invokeMethod);

        var factoryMethod = bridgeType.GetMethod("CreateForTesting", BindingFlags.Public | BindingFlags.Static)!;

        return factoryMethod.Invoke(null, [
            dockedHostProxy,
            hostFactoryDelegate,
            showPaneCallback,
            uiRunner,
            asyncDnsResolver
        ])!;
    }

    public sealed class TypedFactoryAdapter<T>(Func<object> inner)
    {
        public T Invoke() => (T)inner();
    }

    private static object CreateHostProxy(Type hostInterface, Type coreInterface, FakeHostState state)
    {
        var proxy = DispatchProxy.Create(hostInterface, typeof(FakeHostProxy));
        ((FakeHostProxy)proxy).Init(state, coreInterface);
        return proxy;
    }

    public sealed class FakeHostState(Func<FakeCoreState> coreFactory)
    {
        private readonly Func<FakeCoreState> _coreFactory = coreFactory;
        public FakeCoreState? CoreState { get; private set; }
        public object? CoreProxy { get; private set; }
        public bool Shown { get; set; }
        public bool Activated { get; set; }
        public bool ClosedCalled { get; set; }
        public List<Delegate> DockBackHandlers { get; } = [];
        public List<Delegate> ClosedHandlers { get; } = [];

        public int TotalEventHandlerCount => DockBackHandlers.Count + ClosedHandlers.Count;

        public object EnsureCore(Type coreInterface)
        {
            if (CoreProxy is null)
            {
                CoreState = _coreFactory();
                var proxy = DispatchProxy.Create(coreInterface, typeof(FakeCoreProxy));
                ((FakeCoreProxy)proxy).Init(CoreState);
                CoreProxy = proxy;
            }
            return CoreProxy;
        }

        public void RaiseClosed()
        {
            foreach (var h in ClosedHandlers.ToArray())
            {
                h.DynamicInvoke(null, EventArgs.Empty);
            }
        }
    }

    public class FakeHostProxy : DispatchProxy
    {
        private FakeHostState _state = null!;
        private Type _coreInterface = null!;

        internal void Init(FakeHostState state, Type coreInterface)
        {
            _state = state;
            _coreInterface = coreInterface;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_CurrentCore":
                    return _state.CoreProxy;
                case "EnsureCoreAsync":
                    return typeof(Task)
                        .GetMethod(nameof(Task.FromResult))!
                        .MakeGenericMethod(_coreInterface)
                        .Invoke(null, [_state.EnsureCore(_coreInterface)]);
                case "Show":
                    _state.Shown = true;
                    return null;
                case "Activate":
                    _state.Activated = true;
                    return null;
                case "Close":
                    _state.ClosedCalled = true;
                    return null;
                case "UpdateStatus":
                    return null;
                case "add_DockBackRequested":
                    _state.DockBackHandlers.Add((Delegate)args![0]!);
                    return null;
                case "remove_DockBackRequested":
                    _state.DockBackHandlers.Remove((Delegate)args![0]!);
                    return null;
                case "add_Closed":
                    _state.ClosedHandlers.Add((Delegate)args![0]!);
                    return null;
                case "remove_Closed":
                    _state.ClosedHandlers.Remove((Delegate)args![0]!);
                    return null;
                default:
                    throw new NotSupportedException($"Unexpected host method: {targetMethod?.Name}");
            }
        }
    }

    public sealed class FakeCoreState(string source, string title)
    {
        public string Source { get; set; } = source;
        public string DocumentTitle { get; set; } = title;
        // Intentionally start insecure (true) to prove the bridge explicitly enforces false on every attach!
        public bool IsWebMessageEnabled { get; set; } = true;
        public bool AreHostObjectsAllowed { get; set; } = true;
        public bool AreDevToolsEnabled { get; set; } = true;
        public bool AreDefaultContextMenusEnabled { get; set; }
        public bool IsStatusBarEnabled { get; set; }
        public int FilterAllCount { get; set; }
        public string? LastNavigatedUrl { get; set; }
        public bool Disposed { get; set; }
        public Action<string>? OnNavigate { get; set; }

        public Dictionary<string, List<Delegate>> Events { get; } = new(StringComparer.Ordinal);

        public int TotalHandlerCount => Events.Values.Sum(list => list.Count);

        public void AddHandler(string eventName, Delegate handler)
        {
            if (!Events.TryGetValue(eventName, out var list))
            {
                list = [];
                Events[eventName] = list;
            }
            list.Add(handler);
        }

        public void RemoveHandler(string eventName, Delegate handler)
        {
            if (Events.TryGetValue(eventName, out var list))
            {
                list.Remove(handler);
            }
        }

        public bool RaiseNavigationStarting(Type navArgsType, string uri, bool isRedirected, ulong navId = 1)
        {
            var args = Activator.CreateInstance(navArgsType, uri, isRedirected, navId)!;
            if (Events.TryGetValue("NavigationStarting", out var list))
            {
                foreach (var h in list.ToArray())
                {
                    h.DynamicInvoke(null, args);
                }
            }
            return (bool)navArgsType.GetProperty("Cancel")!.GetValue(args)!;
        }

        public bool RaiseFrameNavigationStarting(Type navArgsType, string uri, bool isRedirected, ulong navId = 1)
        {
            var args = Activator.CreateInstance(navArgsType, uri, isRedirected, navId)!;
            if (Events.TryGetValue("FrameNavigationStarting", out var list))
            {
                foreach (var h in list.ToArray())
                {
                    h.DynamicInvoke(null, args);
                }
            }
            return (bool)navArgsType.GetProperty("Cancel")!.GetValue(args)!;
        }

        public void RaiseNavigationCompleted(Type navCompletedType, ulong navId, bool isSuccess)
        {
            var args = Activator.CreateInstance(navCompletedType, navId, isSuccess)!;
            if (Events.TryGetValue("NavigationCompleted", out var list))
            {
                foreach (var h in list.ToArray())
                {
                    h.DynamicInvoke(null, args);
                }
            }
        }

        public int? RaiseWebResourceRequested(Type webResourceArgsType, string uri, bool isMainDocument)
        {
            var tcs = new TaskCompletionSource();
            Action complete = () => tcs.TrySetResult();
            var args = Activator.CreateInstance(webResourceArgsType, uri, isMainDocument, null, null, complete)!;
            if (Events.TryGetValue("WebResourceRequested", out var list))
            {
                foreach (var h in list.ToArray())
                {
                    h.DynamicInvoke(null, args);
                }
            }
            tcs.Task.GetAwaiter().GetResult();
            return (int?)webResourceArgsType.GetProperty("ResponseStatusCode")!.GetValue(args);
        }
    }

    public class FakeCoreProxy : DispatchProxy
    {
        private FakeCoreState _state = null!;

        internal void Init(FakeCoreState state) => _state = state;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name.StartsWith("add_", StringComparison.Ordinal))
            {
                _state.AddHandler(name[4..], (Delegate)args![0]!);
                return null;
            }
            if (name.StartsWith("remove_", StringComparison.Ordinal))
            {
                _state.RemoveHandler(name[7..], (Delegate)args![0]!);
                return null;
            }

            return name switch
            {
                "get_Source" => _state.Source,
                "get_DocumentTitle" => _state.DocumentTitle,
                "get_IsWebMessageEnabled" => _state.IsWebMessageEnabled,
                "set_IsWebMessageEnabled" => Set(() => _state.IsWebMessageEnabled = (bool)args![0]!),
                "get_AreHostObjectsAllowed" => _state.AreHostObjectsAllowed,
                "set_AreHostObjectsAllowed" => Set(() => _state.AreHostObjectsAllowed = (bool)args![0]!),
                "get_AreDevToolsEnabled" => _state.AreDevToolsEnabled,
                "set_AreDevToolsEnabled" => Set(() => _state.AreDevToolsEnabled = (bool)args![0]!),
                "get_AreDefaultContextMenusEnabled" => _state.AreDefaultContextMenusEnabled,
                "set_AreDefaultContextMenusEnabled" => Set(() => _state.AreDefaultContextMenusEnabled = (bool)args![0]!),
                "get_IsStatusBarEnabled" => _state.IsStatusBarEnabled,
                "set_IsStatusBarEnabled" => Set(() => _state.IsStatusBarEnabled = (bool)args![0]!),
                "Navigate" => Set(() =>
                {
                    var url = (string)args![0]!;
                    _state.LastNavigatedUrl = url;
                    _state.OnNavigate?.Invoke(url);
                }),
                "Stop" => null,
                "EnsureWebResourceRequestedFilterAll" => Set(() => _state.FilterAllCount++),
                "Dispose" => Set(() => _state.Disposed = true),
                _ => throw new NotSupportedException($"Unexpected core method: {name}")
            };

            static object? Set(Action action)
            {
                action();
                return null;
            }
        }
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

        Assert.True(hostDllPath is not null, "Expected WorkFunny.Host.dll to be built before running CompanionBridgePopoutTests.");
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
