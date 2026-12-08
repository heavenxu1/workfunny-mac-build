using System.IO.Compression;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WorkFunny.Engine.Tests;

public sealed class UiUpdateEd25519Tests : IDisposable
{
    private static readonly byte[] TestSeedA = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
    private static readonly byte[] TestSeedB = Convert.FromHexString("4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb");

    private readonly string _tempRoot;

    public UiUpdateEd25519Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wf_ui_ed25519_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure in test teardown
        }
    }

    [Fact]
    public void VerifyEd25519_MatchesRfc8032TestVectors_AndRejectsTampering()
    {
        var hostAssembly = LoadHostAssembly();
        var uiUpdateType = hostAssembly.GetType("WorkFunny.Host.Services.UiUpdateService", throwOnError: true)!;
        var verifyDelegate = (VerifyEd25519Delegate)Delegate.CreateDelegate(
            typeof(VerifyEd25519Delegate),
            uiUpdateType.GetMethod("VerifyEd25519", BindingFlags.Public | BindingFlags.Static)!);

        // RFC 8032 Section 7.1 Test Vector 1 (empty message)
        var pk1 = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        var sig1 = Convert.FromHexString("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
        Assert.True(verifyDelegate(pk1, ReadOnlySpan<byte>.Empty, sig1));

        // RFC 8032 Section 7.1 Test Vector 2 (1-byte message 0x72)
        var pk2 = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        var msg2 = new byte[] { 0x72 };
        var sig2 = Convert.FromHexString("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
        Assert.True(verifyDelegate(pk2, msg2, sig2));

        // RFC 8032 Section 7.1 Test Vector 3 (2-byte message 0xaf82)
        var pk3 = Convert.FromHexString("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025");
        var msg3 = new byte[] { 0xaf, 0x82 };
        var sig3 = Convert.FromHexString("6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a");
        Assert.True(verifyDelegate(pk3, msg3, sig3));

        // Negative: flipped bit in signature
        var badSig = (byte[])sig2.Clone();
        badSig[0] ^= 0x01;
        Assert.False(verifyDelegate(pk2, msg2, badSig));

        // Negative: wrong public key
        Assert.False(verifyDelegate(pk1, msg2, sig2));

        // Negative: tampered message
        Assert.False(verifyDelegate(pk2, new byte[] { 0x73 }, sig2));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ValidEd25519SignedNewerBundle_AppliesAndActivates()
    {
        var (builtInRoot, cacheRoot) = CreateUiDirectories("1.0.0");
        var publicKeyHex = Convert.ToHexString(Ed25519TestSigner.GetPublicKey(TestSeedA)).ToLowerInvariant();

        var zipBytes = CreateValidUiBundleZip("1.1.0");
        var sha256Hex = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var signature = SignManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", sha256Hex, TestSeedA);
        var manifestJson = SerializeManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", sha256Hex, signature);

        using var http = CreateMockUpdateHttp(manifestJson, zipBytes);
        using var service = CreateUiUpdateService(http, builtInRoot, cacheRoot, [publicKeyHex]);

        string? readyVersion = null;
        SubscribeUpdateReady(service, v => readyVersion = v);

        await InvokeCheckForUpdatesAsync(service, "https://updates.example.test", "3.2.0");

        Assert.Equal("1.1.0", readyVersion);
        Assert.True(File.Exists(Path.Combine(cacheRoot, "active.json")));
        Assert.Equal(Path.Combine(cacheRoot, "1.1.0"), InvokeResolveInitialUiRootDir(service));
        AssertNoTempArtifacts(cacheRoot);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_MissingSignature_RejectsAndCleansUp()
    {
        var (builtInRoot, cacheRoot) = CreateUiDirectories("1.0.0");
        var publicKeyHex = Convert.ToHexString(Ed25519TestSigner.GetPublicKey(TestSeedA)).ToLowerInvariant();

        var zipBytes = CreateValidUiBundleZip("1.1.0");
        var sha256Hex = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var manifestJson = SerializeManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", sha256Hex, signature: null);

        var bundleRequested = false;
        using var http = CreateMockUpdateHttp(manifestJson, zipBytes, () => bundleRequested = true);
        using var service = CreateUiUpdateService(http, builtInRoot, cacheRoot, [publicKeyHex]);

        await InvokeCheckForUpdatesAsync(service, "https://updates.example.test", "3.2.0");

        Assert.False(bundleRequested);
        Assert.False(File.Exists(Path.Combine(cacheRoot, "active.json")));
        Assert.False(Directory.Exists(Path.Combine(cacheRoot, "1.1.0")));
        AssertNoTempArtifacts(cacheRoot);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_EmptyPinnedKeys_FailClosedEvenWithValidSignature()
    {
        var (builtInRoot, cacheRoot) = CreateUiDirectories("1.0.0");
        var zipBytes = CreateValidUiBundleZip("1.1.0");
        var sha256Hex = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var signature = SignManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", sha256Hex, TestSeedA);
        var manifestJson = SerializeManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", sha256Hex, signature);

        using var http = CreateMockUpdateHttp(manifestJson, zipBytes);
        using var service = CreateUiUpdateService(http, builtInRoot, cacheRoot, Array.Empty<string>());

        await InvokeCheckForUpdatesAsync(service, "https://updates.example.test", "3.2.0");

        Assert.False(File.Exists(Path.Combine(cacheRoot, "active.json")));
        Assert.False(Directory.Exists(Path.Combine(cacheRoot, "1.1.0")));
        AssertNoTempArtifacts(cacheRoot);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WrongPublicKeyOrForgedSignature_RejectsAndCleansUp()
    {
        var (builtInRoot, cacheRoot) = CreateUiDirectories("1.0.0");
        var pinnedPublicKeyHex = Convert.ToHexString(Ed25519TestSigner.GetPublicKey(TestSeedA)).ToLowerInvariant();

        var zipBytes = CreateValidUiBundleZip("1.1.0");
        var sha256Hex = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        // Signed with TestSeedB instead of pinned TestSeedA
        var forgedSignature = SignManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", sha256Hex, TestSeedB);
        var manifestJson = SerializeManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", sha256Hex, forgedSignature);

        using var http = CreateMockUpdateHttp(manifestJson, zipBytes);
        using var service = CreateUiUpdateService(http, builtInRoot, cacheRoot, [pinnedPublicKeyHex]);

        await InvokeCheckForUpdatesAsync(service, "https://updates.example.test", "3.2.0");

        Assert.False(File.Exists(Path.Combine(cacheRoot, "active.json")));
        Assert.False(Directory.Exists(Path.Combine(cacheRoot, "1.1.0")));
        AssertNoTempArtifacts(cacheRoot);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_TamperedBundleBytes_RejectsAndCleansUpTempZip()
    {
        var (builtInRoot, cacheRoot) = CreateUiDirectories("1.0.0");
        var publicKeyHex = Convert.ToHexString(Ed25519TestSigner.GetPublicKey(TestSeedA)).ToLowerInvariant();

        var originalZipBytes = CreateValidUiBundleZip("1.1.0");
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(originalZipBytes)).ToLowerInvariant();
        var signature = SignManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", expectedSha256, TestSeedA);
        var manifestJson = SerializeManifest("1.1.0", "3.0.0", "https://updates.example.test/ui/1.1.0.zip", expectedSha256, signature);

        var tamperedZipBytes = (byte[])originalZipBytes.Clone();
        tamperedZipBytes[^1] ^= 0xFF;

        using var http = CreateMockUpdateHttp(manifestJson, tamperedZipBytes);
        using var service = CreateUiUpdateService(http, builtInRoot, cacheRoot, [publicKeyHex]);

        await InvokeCheckForUpdatesAsync(service, "https://updates.example.test", "3.2.0");

        Assert.False(File.Exists(Path.Combine(cacheRoot, "active.json")));
        Assert.False(Directory.Exists(Path.Combine(cacheRoot, "1.1.0")));
        AssertNoTempArtifacts(cacheRoot);
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("0.9.9")]
    [InlineData("1.0.0-rc.1")]
    [InlineData("not-a-semver")]
    public async Task CheckForUpdatesAsync_VersionDowngradeOrInvalidSemVer_RejectsAndCleansUp(string candidateVersion)
    {
        var (builtInRoot, cacheRoot) = CreateUiDirectories("1.0.0");
        var publicKeyHex = Convert.ToHexString(Ed25519TestSigner.GetPublicKey(TestSeedA)).ToLowerInvariant();

        var zipBytes = CreateValidUiBundleZip(candidateVersion);
        var sha256Hex = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var signature = SignManifest(candidateVersion, "3.0.0", "https://updates.example.test/ui/bundle.zip", sha256Hex, TestSeedA);
        var manifestJson = SerializeManifest(candidateVersion, "3.0.0", "https://updates.example.test/ui/bundle.zip", sha256Hex, signature);

        using var http = CreateMockUpdateHttp(manifestJson, zipBytes);
        using var service = CreateUiUpdateService(http, builtInRoot, cacheRoot, [publicKeyHex]);

        await InvokeCheckForUpdatesAsync(service, "https://updates.example.test", "3.2.0");

        Assert.False(File.Exists(Path.Combine(cacheRoot, "active.json")));
        Assert.False(Directory.Exists(Path.Combine(cacheRoot, candidateVersion)));
        AssertNoTempArtifacts(cacheRoot);
    }

    private (string builtInRoot, string cacheRoot) CreateUiDirectories(string builtInVersion)
    {
        var builtInRoot = Path.Combine(_tempRoot, "wwwroot");
        var cacheRoot = Path.Combine(_tempRoot, "ui-cache");
        Directory.CreateDirectory(builtInRoot);
        Directory.CreateDirectory(cacheRoot);
        File.WriteAllText(Path.Combine(builtInRoot, "index.html"), "<html><body>built-in</body></html>");
        File.WriteAllText(
            Path.Combine(builtInRoot, "ui-manifest.json"),
            JsonSerializer.Serialize(new { uiVersion = builtInVersion }));
        return (builtInRoot, cacheRoot);
    }

    private static byte[] CreateValidUiBundleZip(string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("index.html");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write($"<html><body>ui-{version}</body></html>");
        }
        return ms.ToArray();
    }

    private static string SignManifest(
        string uiVersion,
        string? minHostVersion,
        string bundleUrl,
        string sha256Hex,
        byte[] seed)
    {
        var payload = Encoding.UTF8.GetBytes(string.Join(
            '\n',
            "workfunny-ui-manifest-v1",
            uiVersion.Trim(),
            minHostVersion?.Trim() ?? string.Empty,
            bundleUrl.Trim(),
            sha256Hex.Trim().ToLowerInvariant()));
        return Convert.ToBase64String(Ed25519TestSigner.Sign(seed, payload));
    }

    private static string SerializeManifest(
        string uiVersion,
        string? minHostVersion,
        string bundleUrl,
        string sha256Hex,
        string? signature)
    {
        return JsonSerializer.Serialize(new
        {
            uiVersion,
            minHostVersion,
            bundleUrl,
            sha256 = sha256Hex,
            ed25519Signature = signature
        });
    }

    private static HttpClient CreateMockUpdateHttp(string manifestJson, byte[] bundleBytes, Action? onBundleRequested = null)
    {
        return new HttpClient(new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/ui-manifest", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                });
            }

            onBundleRequested?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bundleBytes)
            });
        }));
    }

    private static void AssertNoTempArtifacts(string cacheRoot)
    {
        if (!Directory.Exists(cacheRoot))
        {
            return;
        }

        var zips = Directory.GetFiles(cacheRoot, "*.zip");
        var tmps = Directory.GetFiles(cacheRoot, "*.tmp");
        var staging = Directory.GetDirectories(cacheRoot, "*.staging");
        Assert.Empty(zips);
        Assert.Empty(tmps);
        Assert.Empty(staging);
    }

    private static IDisposable CreateUiUpdateService(
        HttpClient http,
        string builtInRoot,
        string cacheRoot,
        IEnumerable<string> pinnedKeys)
    {
        var hostAssembly = LoadHostAssembly();
        var type = hostAssembly.GetType("WorkFunny.Host.Services.UiUpdateService", throwOnError: true)!;
        var ctor = type.GetConstructor([typeof(HttpClient), typeof(string), typeof(string), typeof(IEnumerable<string>)])!;
        return (IDisposable)ctor.Invoke([http, builtInRoot, cacheRoot, pinnedKeys]);
    }

    private static void SubscribeUpdateReady(object service, Action<string> handler)
    {
        var evt = service.GetType().GetEvent("UpdateReady", BindingFlags.Public | BindingFlags.Instance)!;
        evt.AddEventHandler(service, handler);
    }

    private static string InvokeResolveInitialUiRootDir(object service)
    {
        var method = service.GetType().GetMethod("ResolveInitialUiRootDir", BindingFlags.Public | BindingFlags.Instance)!;
        return (string)method.Invoke(service, null)!;
    }

    private static Task InvokeCheckForUpdatesAsync(object service, string apiBaseUrl, string hostVersion)
    {
        var method = service.GetType().GetMethod("CheckForUpdatesAsync", BindingFlags.Public | BindingFlags.Instance)!;
        return (Task)method.Invoke(service, [apiBaseUrl, hostVersion, CancellationToken.None])!;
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

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop", "WorkFunny.Desktop.sln")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(repoRoot);
        var preferredConfig = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string[] configs = preferredConfig == "Release" ? ["Release", "Debug"] : ["Debug", "Release"];

        string? hostDllPath = null;
        foreach (var cfg in configs)
        {
            var candidate = Path.Combine(repoRoot!, "desktop", "src", "WorkFunny.Host", "bin", cfg, "net10.0-windows", "WorkFunny.Host.dll");
            if (File.Exists(candidate))
            {
                hostDllPath = candidate;
                break;
            }
        }

        Assert.True(hostDllPath is not null, "Expected WorkFunny.Host.dll to be built before running UiUpdateEd25519Tests.");
        var alc = new HostAssemblyLoadContext(hostDllPath!);
        return alc.LoadFromAssemblyPath(hostDllPath!);
    }

    private delegate bool VerifyEd25519Delegate(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature);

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

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static class Ed25519TestSigner
    {
        private static readonly BigInteger P = (BigInteger.One << 255) - 19;
        private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        private static readonly BigInteger D = Mod(-121665 * ModInv(121666));
        private static readonly BigInteger TwoD = Mod(2 * D);
        private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) >> 2, P);
        private static readonly BigInteger ExpP3Div8 = (P + 3) >> 3;
        private static readonly ExtPoint BasePoint = CreateBasePoint();

        public static byte[] GetPublicKey(byte[] seed)
        {
            var h = SHA512.HashData(seed);
            var aBytes = h[..32];
            aBytes[0] &= 248;
            aBytes[31] &= 127;
            aBytes[31] |= 64;
            var a = new BigInteger(aBytes, isUnsigned: true, isBigEndian: false);
            return EncodePoint(ScalarMult(BasePoint, a));
        }

        public static byte[] Sign(byte[] seed, byte[] message)
        {
            var h = SHA512.HashData(seed);
            var aBytes = h[..32];
            aBytes[0] &= 248;
            aBytes[31] &= 127;
            aBytes[31] |= 64;
            var a = new BigInteger(aBytes, isUnsigned: true, isBigEndian: false);
            var pk = EncodePoint(ScalarMult(BasePoint, a));

            var rInput = new byte[32 + message.Length];
            Buffer.BlockCopy(h, 32, rInput, 0, 32);
            Buffer.BlockCopy(message, 0, rInput, 32, message.Length);
            var r = new BigInteger(SHA512.HashData(rInput), isUnsigned: true, isBigEndian: false) % L;
            var rBytes = EncodePoint(ScalarMult(BasePoint, r));

            var kInput = new byte[64 + message.Length];
            Buffer.BlockCopy(rBytes, 0, kInput, 0, 32);
            Buffer.BlockCopy(pk, 0, kInput, 32, 32);
            Buffer.BlockCopy(message, 0, kInput, 64, message.Length);
            var k = new BigInteger(SHA512.HashData(kInput), isUnsigned: true, isBigEndian: false) % L;

            var s = (r + k * a) % L;
            var sBytes = s.ToByteArray(isUnsigned: true, isBigEndian: false);
            var sig = new byte[64];
            Buffer.BlockCopy(rBytes, 0, sig, 0, 32);
            Buffer.BlockCopy(sBytes, 0, sig, 32, Math.Min(32, sBytes.Length));
            return sig;
        }

        private static ExtPoint CreateBasePoint()
        {
            var by = Mod(4 * ModInv(5));
            var u = Mod(by * by - 1);
            var v = Mod(D * by * by + 1);
            var x2 = Mod(u * ModInv(v));
            var bx = BigInteger.ModPow(x2, ExpP3Div8, P);
            if (Mod(bx * bx) != x2) bx = Mod(bx * SqrtM1);
            if (!bx.IsEven) bx = P - bx;
            return new ExtPoint(bx, by, BigInteger.One, Mod(bx * by));
        }

        private static byte[] EncodePoint(in ExtPoint pt)
        {
            var zInv = ModInv(pt.Z);
            var x = Mod(pt.X * zInv);
            var y = Mod(pt.Y * zInv);
            var yBytes = y.ToByteArray(isUnsigned: true, isBigEndian: false);
            var encoded = new byte[32];
            Buffer.BlockCopy(yBytes, 0, encoded, 0, Math.Min(32, yBytes.Length));
            if (!x.IsEven) encoded[31] |= 0x80;
            return encoded;
        }

        private static ExtPoint PointAdd(in ExtPoint p1, in ExtPoint p2)
        {
            var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X));
            var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X));
            var c = Mod(p1.T * TwoD * p2.T);
            var d = Mod(p1.Z * 2 * p2.Z);
            var e = Mod(b - a);
            var f = Mod(d - c);
            var g = Mod(d + c);
            var h = Mod(b + a);
            return new ExtPoint(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        private static ExtPoint ScalarMult(in ExtPoint p, BigInteger scalar)
        {
            var result = new ExtPoint(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
            var addend = p;
            while (scalar > BigInteger.Zero)
            {
                if (!scalar.IsEven) result = PointAdd(result, addend);
                addend = PointAdd(addend, addend);
                scalar >>= 1;
            }
            return result;
        }

        private static BigInteger Mod(BigInteger value)
        {
            var r = value % P;
            return r.Sign < 0 ? r + P : r;
        }

        private static BigInteger ModInv(BigInteger value) => BigInteger.ModPow(Mod(value), P - 2, P);

        private readonly record struct ExtPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);
    }
}
