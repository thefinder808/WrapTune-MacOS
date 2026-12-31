using System.Text;
using EngineCertMode = MacSign.Signing.CertMode;
using EngineOptions = MacSign.Signing.SigningOptions;
using Outcome = MacSign.Signing.SignedFileOutcome;
using EngineSigner = MacSign.Signing.AuthenticodeSigner;

namespace WrapTuneMacOS.Signing;

/// <summary>
/// Authenticode-signs the Win32 payload <b>before</b> it is wrapped into a
/// <c>.intunewin</c>. This lives entirely outside <c>WrapTuneMacOS.Packaging</c>: the
/// <c>.intunewin</c> engine stays pure managed code with zero external-process calls,
/// so its supply-chain auditability is untouched. Signing only mutates the
/// <i>payload</i> files.
///
/// Signing itself runs <b>in process</b> via the MacSign engine
/// (github.com/thefinder808/macsign) — PE/.ps1/.msi formats, PFX / PKCS#11 / Azure
/// Trusted Signing credentials, RFC3161 timestamping. No external signing tools are
/// needed. The only remaining shell-out is the optional Azure CLI token fetch in
/// Trusted Signing mode (<see cref="AzureTokenProvider"/>). Files that already carry
/// a signature are skipped (in-process verify, all modes) so vendor-signed installers
/// are never clobbered.
/// </summary>
public sealed class PayloadSigner
{
    /// <summary>
    /// Microsoft's TSA, used in Trusted Signing mode when the user leaves the
    /// timestamp URL empty. Trusted Signing certs are short-lived, so an
    /// untimestamped signature would die with the cert — never skip timestamping.
    /// </summary>
    public const string DefaultTrustedSigningTimestampUrl = "http://timestamp.acs.microsoft.com";

    private readonly string? _azureCli;   // token auto-fetch (Trusted Signing)

    static PayloadSigner()
    {
        // The engine's MSI format and PKCS#11/Azure credential backends live in
        // quarantined assemblies and must be hooked in once per process.
        MacSign.Signing.Msi.MsiBackend.Register();
        MacSign.Signing.Pkcs11.Pkcs11Backend.Register();
        MacSign.Signing.Azure.AzureBackend.Register();
    }

    private PayloadSigner(string? azureCli) => _azureCli = azureCli;

    /// <summary>
    /// Create a signer after validating the options for the chosen mode (the PFX
    /// exists, the Trusted Signing account fields are present, …). Returns null and
    /// sets <paramref name="error"/> when they're not usable.
    /// </summary>
    public static PayloadSigner? TryCreate(SigningOptions options, out string? error)
    {
        if (EngineSigner.TryCreate(MapOptions(options, accessToken: null), out error) is null)
            return null;

        return new PayloadSigner(
            options.CertMode == CertMode.TrustedSigning ? SignerLocator.LocateAzureCli() : null);
    }

    /// <summary>
    /// Sign the payload in place. Always signs the setup file; when
    /// <see cref="SigningOptions.SignAllSignableFiles"/> is set, also signs every
    /// other signable file under <paramref name="sourceFolder"/>. Already-signed
    /// files are skipped. Progress is streamed via <paramref name="log"/>.
    /// </summary>
    public async Task<SignResult> SignAsync(
        string sourceFolder, string setupFile, SigningOptions options,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        // Before anything is signed: signing rewrites the payload in place, and with the
        // whole folder in scope the engine would only warn about the setup file.
        if (ExistingSignatureError(setupFile) is { } signatureError) return SignResult.Fail(signatureError);
        if (UnsignableScriptError(sourceFolder, setupFile, options, ct) is { } scriptError) return SignResult.Fail(scriptError);

        // Resolve the Azure token up front (pasted token or Azure CLI) and hand it to
        // the engine explicitly. Never rely on the engine's DefaultAzureCredential
        // fallback: launched from Finder/Dock the app only has the minimal launchd
        // PATH, where the credential chain's own `az` probe can't find a Homebrew az.
        string? accessToken = null;
        if (options.CertMode == CertMode.TrustedSigning)
        {
            var (token, tokenError) = await AzureTokenProvider.TryGetTokenAsync(options.Secret, _azureCli, ct);
            if (token is null) return SignResult.Fail(tokenError!);
            accessToken = token;
        }

        var engineOptions = MapOptions(options, accessToken);
        var signer = EngineSigner.TryCreate(engineOptions, out var error);
        if (signer is null) return SignResult.Fail(error!);

        var result = await signer.SignAsync(sourceFolder, setupFile, engineOptions, log, ct);
        return result.Success
            ? SignResult.Ok() with { Summary = Summarize(result.Files, setupFile) }
            : SignResult.Fail(WithRbacHint(options.CertMode, result.Error!));
    }

    /// <summary>
    /// Why the setup file's existing signature rules out signing, or null when it has none
    /// or a good one. An older signature that uses SHA-1 counts as good: it can't be
    /// recomputed, but nothing speaks against it either.
    /// </summary>
    internal static string? ExistingSignatureError(string setupFile)
    {
        if (!SignableExtensions.IsSignable(setupFile) || !File.Exists(setupFile)) return null;

        var report = MacSign.Signing.Verification.SignatureVerifier.Verify(setupFile);
        var name = Path.GetFileName(setupFile);
        const string cleanCopy = " Get a clean copy, or remove the signature with MacSign (github.com/thefinder808/macsign).";
        if (report.Altered)
            return $"{name} has a signature that Windows will reject: the file was changed after it was signed." + cleanCopy;
        if (report.Misplaced)
            return $"{name} has a signature that isn't where Windows expects it, so the file may have been tampered with." + cleanCopy;
        if (report.Broken)
            return $"{name} has a signature that Windows will reject: the signature itself is damaged." + cleanCopy;
        if (report is { IsSigned: true, Error: { } reason })
            return IsScript(setupFile) && !TryReadScript(setupFile, out _)
                ? $"{name} is already signed, but WrapTune can't check the signature of a script that isn't saved as " +
                  "UTF-8 or UTF-16. If you trust the file, turn signing off to package it as it is. " +
                  "Re-saving it would break the signature."
                : $"{name} has a signature that can't be read. {reason}" + cleanCopy;
        return report.Error is { } unread ? $"{name} couldn't be checked before signing. {unread}" : null;
    }

    /// <summary>
    /// Why a script about to be signed can't be, or null. The engine finds this out one
    /// file at a time, when others may already have been signed in place.
    /// </summary>
    internal static string? UnsignableScriptError(
        string sourceFolder, string setupFile, SigningOptions options, CancellationToken ct)
    {
        try
        {
            IEnumerable<string> targets = options.SignAllSignableFiles && Directory.Exists(sourceFolder)
                ? Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories)
                : [setupFile];
            foreach (var path in targets)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                // ._name files are macOS metadata: never signed, never packaged.
                if (!IsScript(path) || name.StartsWith("._", StringComparison.Ordinal) || !File.Exists(path)) continue;

                bool readable = TryReadScript(path, out var text);
                bool hasBlock = text.Split('\n', '\r')
                    .Any(l => l.StartsWith("# SIG # Begin signature block", StringComparison.Ordinal));
                if (readable && !hasBlock) continue;   // unsigned, and can be signed
                if (MacSign.Signing.Verification.SignatureVerifier.Verify(path).IsSigned) continue;

                return readable
                    ? $"{name} can't be signed: it contains a signature block that can't be read. " +
                      "Get a clean copy, or remove the block first."
                    : $"{name} can't be signed: it isn't saved as UTF-8 or UTF-16. Save it as UTF-8 with BOM first.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "The files to sign couldn't be read. " + ex.Message;
        }
        return null;
    }

    private static bool IsScript(string path) =>
        Path.GetExtension(path).Equals(".ps1", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads a script the way the engine does: by its byte-order mark, else as
    /// UTF-8. False when it isn't valid in that encoding.</summary>
    private static bool TryReadScript(string path, out string text)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            text = bytes switch
            {
                [0xFF, 0xFE, ..] => new UnicodeEncoding(false, false, true).GetString(bytes, 2, bytes.Length - 2),
                [0xFE, 0xFF, ..] => new UnicodeEncoding(true, false, true).GetString(bytes, 2, bytes.Length - 2),
                [0xEF, 0xBB, 0xBF, ..] => new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3),
                _ => new UTF8Encoding(false, true).GetString(bytes),
            };
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    internal static SignSummary Summarize(IReadOnlyList<MacSign.Signing.SignedFile> files, string setupFile)
    {
        static bool IsUnconfirmed(MacSign.Signing.SignedFile f) => f.Outcome is
            Outcome.AlreadySignedButAltered or Outcome.AlreadySignedButUnverifiable;

        // macOS opens the same file whether é is typed as one character or two; the folder
        // listing returns whichever the disk has.
        static string Normal(string path) => Path.GetFullPath(path).Normalize();
        var setupPath = Normal(setupFile);
        var setup = files.FirstOrDefault(f =>
            string.Equals(Normal(f.Path), setupPath, StringComparison.OrdinalIgnoreCase));
        var signed = files.Where(f => f.Outcome == Outcome.Signed).ToList();
        return new SignSummary(
            setup is null ? SetupSignature.NotSignable
                : setup.Outcome == Outcome.Signed ? SetupSignature.Signed
                : SetupSignature.AlreadySigned,
            signed.Count,
            files.Where(IsUnconfirmed).Select(f => Path.GetFileName(f.Path)).ToList(),
            signed.Count > 0 && signed.All(f => f.Timestamped));
    }

    /// <summary>
    /// Map WrapTune's UI-facing options onto the engine's. Internal + static so the
    /// mapping is unit-testable offline. In Trusted Signing mode <c>Secret</c> is the
    /// (optional) pasted Azure token, not a credential secret — it travels via
    /// <paramref name="accessToken"/> instead.
    /// </summary>
    internal static EngineOptions MapOptions(SigningOptions o, string? accessToken) => new()
    {
        CertMode = o.CertMode switch
        {
            CertMode.Pkcs11 => EngineCertMode.Pkcs11,
            CertMode.TrustedSigning => EngineCertMode.TrustedSigning,
            _ => EngineCertMode.Pfx,
        },
        PfxPath = o.PfxPath,
        Pkcs11ModulePath = o.Pkcs11ModulePath,
        Pkcs11CertThumbprint = NullIfBlank(o.Pkcs11CertThumbprint),
        TrustedSigningEndpoint = o.TrustedSigningEndpoint,
        TrustedSigningAccount = o.TrustedSigningAccount,
        TrustedSigningProfile = o.TrustedSigningProfile,
        TrustedSigningAccessToken = accessToken,
        TimestampUrl = ResolveTimestampUrl(o),
        Description = NullIfBlank(o.Description),
        Url = NullIfBlank(o.Url),
        SignAllSignableFiles = o.SignAllSignableFiles,
        Secret = o.CertMode == CertMode.TrustedSigning ? null : o.Secret,
    };

    /// <summary>Trusted Signing always timestamps (Microsoft TSA by default); other modes only when asked.</summary>
    internal static string? ResolveTimestampUrl(SigningOptions o) =>
        o.CertMode == CertMode.TrustedSigning && string.IsNullOrWhiteSpace(o.TimestampUrl)
            ? DefaultTrustedSigningTimestampUrl
            : NullIfBlank(o.TimestampUrl);

    /// <summary>
    /// A 403 in Trusted Signing mode means the token authenticated but the identity
    /// isn't authorized — almost always the missing signer role. Point the user
    /// straight at it.
    /// </summary>
    internal static string WithRbacHint(CertMode mode, string message)
    {
        if (mode == CertMode.TrustedSigning &&
            (message.Contains("403", StringComparison.Ordinal) ||
             message.Contains("Forbidden", StringComparison.OrdinalIgnoreCase)))
            return message + "  →  Your Azure identity likely needs the \"Artifact Signing Certificate Profile Signer\" " +
                             "role on the account (role assignments can take a few minutes to propagate).";
        return message;
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
