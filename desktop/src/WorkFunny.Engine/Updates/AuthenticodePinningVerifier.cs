using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace WorkFunny.Engine.Updates;

/// <summary>
/// Result of verifying a Windows PE installer's Authenticode signature and pinned publisher certificate.
/// </summary>
public sealed record AuthenticodeVerificationResult(
    bool IsValid,
    string? SignerThumbprint,
    string? SignerSubject,
    string? ErrorReason);

internal sealed record AuthenticodeSignerInfo(
    string Sha256Thumbprint,
    string Sha1Thumbprint,
    string SpkiSha256Hex,
    string SpkiSha256Base64,
    string Subject);

/// <summary>
/// Pure .NET 10 fail-closed Windows Authenticode signature verifier with publisher certificate pinning.
/// Uses WinVerifyTrust (WINTRUST_ACTION_GENERIC_VERIFY_V2) and extracts the verified leaf signer certificate
/// from WinTrust state data to enforce SHA-256 / SHA-1 / SPKI-SHA-256 pinning.
/// </summary>
public sealed class AuthenticodePinningVerifier
{
    private const string SpkiPrefix = "spki-sha256:";

    /// <summary>
    /// Default WorkFunny publisher certificate SHA-256 thumbprint / SPKI pin allowlist.
    /// Intentionally empty until the official production code-signing certificate is provisioned;
    /// verifier remains strictly fail-closed when empty.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultPinnedThumbprints = Array.Empty<string>();

    private readonly IReadOnlyList<string> _normalizedPins;

    public AuthenticodePinningVerifier()
        : this(DefaultPinnedThumbprints)
    {
    }

    public AuthenticodePinningVerifier(IEnumerable<string> pinnedThumbprints)
    {
        ArgumentNullException.ThrowIfNull(pinnedThumbprints);

        var pins = new List<string>();
        foreach (var raw in pinnedThumbprints)
        {
            var normalized = NormalizePin(raw);
            if (!string.IsNullOrEmpty(normalized))
            {
                pins.Add(normalized);
            }
        }

        _normalizedPins = pins;
    }

    public IReadOnlyList<string> PinnedThumbprints => _normalizedPins;

    /// <summary>
    /// Returns a strict Authenticode pinning verifier when <see cref="DefaultPinnedThumbprints"/>
    /// is configured, or <c>null</c> when no publisher certificate pin is provisioned yet
    /// (falling back to HTTPS + SHA-512 integrity verification in the host updater).
    /// </summary>
    public static Func<string, AuthenticodeVerificationResult>? CreateHostVerifier()
        => DefaultPinnedThumbprints.Count > 0 ? new AuthenticodePinningVerifier(DefaultPinnedThumbprints).Verify : null;

    /// <summary>
    /// Verifies that <paramref name="filePath"/> exists, carries a valid embedded Windows Authenticode signature,
    /// and is signed by a leaf publisher certificate matching the configured pin allowlist.
    /// </summary>
    public AuthenticodeVerificationResult Verify(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new AuthenticodeVerificationResult(
                false,
                null,
                null,
                "Windows Authenticode verification is only supported on Windows.");
        }

        if (_normalizedPins.Count == 0)
        {
            return new AuthenticodeVerificationResult(
                false,
                null,
                null,
                "No pinned publisher certificate thumbprints are configured (fail-closed).");
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new AuthenticodeVerificationResult(
                false,
                null,
                null,
                $"Installer executable was not found: '{filePath}'.");
        }

        var (winTrustStatus, signer, extractError) = VerifyWinTrustAndExtractSigner(filePath);
        if (winTrustStatus != 0)
        {
            return new AuthenticodeVerificationResult(
                false,
                null,
                null,
                DescribeWinTrustError(winTrustStatus));
        }

        if (signer is null)
        {
            return new AuthenticodeVerificationResult(
                false,
                null,
                null,
                extractError ?? "Unable to extract verified Authenticode signer certificate.");
        }

        if (!MatchesAnyPin(signer))
        {
            return new AuthenticodeVerificationResult(
                false,
                signer.Sha256Thumbprint,
                signer.Subject,
                $"Publisher certificate '{signer.Subject}' (SHA-256: {signer.Sha256Thumbprint}) does not match any pinned publisher certificate.");
        }

        return new AuthenticodeVerificationResult(
            true,
            signer.Sha256Thumbprint,
            signer.Subject,
            null);
    }

    /// <summary>
    /// Verifies <paramref name="filePath"/> and throws <see cref="InvalidOperationException"/> on failure.
    /// </summary>
    public AuthenticodeVerificationResult VerifyOrThrow(string filePath)
    {
        var result = Verify(filePath);
        if (!result.IsValid)
        {
            throw new InvalidOperationException(
                result.ErrorReason ?? "Authenticode signature and publisher certificate pinning verification failed.");
        }

        return result;
    }

    internal static AuthenticodeSignerInfo? TryExtractVerifiedSignerInfo(string filePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        var (status, signer, _) = VerifyWinTrustAndExtractSigner(filePath);
        return status == 0 ? signer : null;
    }

    private bool MatchesAnyPin(AuthenticodeSignerInfo signer)
    {
        foreach (var pin in _normalizedPins)
        {
            if (pin.StartsWith(SpkiPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = pin[SpkiPrefix.Length..];
                if (string.Equals(value, signer.SpkiSha256Hex, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, signer.SpkiSha256Base64, StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            if (string.Equals(pin, signer.Sha256Thumbprint, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pin, signer.Sha1Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith(SpkiPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var body = trimmed[SpkiPrefix.Length..].Trim().Replace(":", string.Empty).Replace(" ", string.Empty);
            return string.IsNullOrEmpty(body) ? string.Empty : SpkiPrefix + body;
        }

        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..];
        }
        else if (trimmed.StartsWith("sha1:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[5..];
        }

        return trimmed
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
    }

    [SupportedOSPlatform("windows")]
    private static (int Status, AuthenticodeSignerInfo? Signer, string? Error) VerifyWinTrustAndExtractSigner(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var filePathPtr = Marshal.StringToCoTaskMemUni(fullPath);
        var fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        var data = new WINTRUST_DATA();

        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                pPolicyCallbackData = IntPtr.Zero,
                pSIPClientData = IntPtr.Zero,
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = fileInfoPtr,
                dwStateAction = WTD_STATEACTION_VERIFY,
                hWVTStateData = IntPtr.Zero,
                pwszURLReference = IntPtr.Zero,
                // Cache-only + no online revocation wait so offline/sandboxed tests never hang on CRL fetches.
                dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE,
                dwUIContext = WTD_UICONTEXT_EXECUTE,
                pSignatureSettings = IntPtr.Zero
            };

            var status = WinVerifyTrust(INVALID_HANDLE_VALUE, WINTRUST_ACTION_GENERIC_VERIFY_V2, ref data);
            if (status != 0)
            {
                return (status, null, null);
            }

            var signer = ExtractSignerFromStateData(data.hWVTStateData, out var extractError);
            return (0, signer, extractError);
        }
        finally
        {
            if (data.hWVTStateData != IntPtr.Zero)
            {
                data.dwStateAction = WTD_STATEACTION_CLOSE;
                _ = WinVerifyTrust(INVALID_HANDLE_VALUE, WINTRUST_ACTION_GENERIC_VERIFY_V2, ref data);
            }

            Marshal.FreeCoTaskMem(fileInfoPtr);
            Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    [SupportedOSPlatform("windows")]
    private static AuthenticodeSignerInfo? ExtractSignerFromStateData(IntPtr stateData, out string? error)
    {
        error = null;
        if (stateData == IntPtr.Zero)
        {
            error = "WinVerifyTrust did not return a state handle.";
            return null;
        }

        var provData = WTHelperProvDataFromStateData(stateData);
        if (provData == IntPtr.Zero)
        {
            error = "WTHelperProvDataFromStateData returned null.";
            return null;
        }

        var provSigner = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
        if (provSigner == IntPtr.Zero)
        {
            error = "WTHelperGetProvSignerFromChain returned null.";
            return null;
        }

        var provCert = WTHelperGetProvCertFromChain(provSigner, 0);
        if (provCert == IntPtr.Zero)
        {
            error = "WTHelperGetProvCertFromChain returned null.";
            return null;
        }

        var certChainItem = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(provCert);
        if (certChainItem.pCert == IntPtr.Zero)
        {
            error = "CRYPT_PROVIDER_CERT.pCert was null.";
            return null;
        }

        var certContext = Marshal.PtrToStructure<CERT_CONTEXT>(certChainItem.pCert);
        if (certContext.pbCertEncoded == IntPtr.Zero || certContext.cbCertEncoded == 0)
        {
            error = "CERT_CONTEXT contained empty encoded certificate bytes.";
            return null;
        }

        var rawCert = new byte[checked((int)certContext.cbCertEncoded)];
        Marshal.Copy(certContext.pbCertEncoded, rawCert, 0, rawCert.Length);

        using var cert = X509CertificateLoader.LoadCertificate(rawCert);
        var sha256 = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
        var sha1 = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA1));
        var spkiHash = SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo());
        var spkiHex = Convert.ToHexString(spkiHash);
        var spkiBase64 = Convert.ToBase64String(spkiHash);

        return new AuthenticodeSignerInfo(sha256, sha1, spkiHex, spkiBase64, cert.Subject);
    }

    private static string DescribeWinTrustError(int hresult) => hresult switch
    {
        unchecked((int)0x800B0100) => "Authenticode verification failed: file is not signed (TRUST_E_NOSIGNATURE).",
        unchecked((int)0x80096010) => "Authenticode verification failed: invalid digest, file may be tampered (TRUST_E_BAD_DIGEST).",
        unchecked((int)0x800B0109) => "Authenticode verification failed: signer certificate chains to an untrusted root (CERT_E_UNTRUSTEDROOT).",
        unchecked((int)0x800B0004) => "Authenticode verification failed: subject is not trusted (TRUST_E_SUBJECT_NOT_TRUSTED).",
        unchecked((int)0x800B010C) => "Authenticode verification failed: signer certificate is revoked (CERT_E_REVOKED).",
        unchecked((int)0x800B0101) => "Authenticode verification failed: signer certificate is expired (CERT_E_EXPIRED).",
        unchecked((int)0x8009200D) => "Authenticode verification failed: invalid signature format (CRYPT_E_BAD_MSG).",
        _ => $"Authenticode verification failed with WinVerifyTrust HRESULT 0x{hresult:X8}."
    };

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x00000010;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;
    private const uint WTD_UICONTEXT_EXECUTE = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public IntPtr pCert;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fCommercial;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fTrustedRoot;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fSelfSigned;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fTestCert;
        public uint dwRevokedReason;
        public uint dwConfidence;
        public uint dwError;
        public IntPtr pTrustListContext;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fTrustListSignerCert;
        public IntPtr pCtlContext;
        public uint dwCtlTrustError;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIsCyclic;
        public IntPtr pChainElement;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_CONTEXT
    {
        public uint dwCertEncodingType;
        public IntPtr pbCertEncoded;
        public uint cbCertEncoded;
        public IntPtr pCertInfo;
        public IntPtr hCertStore;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    [SupportedOSPlatform("windows")]
    private static extern int WinVerifyTrust(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID,
        ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    [SupportedOSPlatform("windows")]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    [SupportedOSPlatform("windows")]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData,
        uint idxSigner,
        [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner,
        uint idxCounterSigner);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    [SupportedOSPlatform("windows")]
    private static extern IntPtr WTHelperGetProvCertFromChain(
        IntPtr pSgnr,
        uint idxCert);
}
