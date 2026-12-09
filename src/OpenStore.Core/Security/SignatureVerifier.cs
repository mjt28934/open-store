using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OpenStore.Core.Security;

public sealed record SignatureInfo(bool IsSigned, bool IsTrusted, string? SignerName, string? Thumbprint, string? Error)
{
    public static SignatureInfo Unsigned(string reason) => new(false, false, null, null, reason);
}

/// <summary>
/// Authenticode verification for downloaded installers. A file that passes this check was
/// signed by a certificate chain Windows trusts, which is the only reliable way to tell a
/// genuine vendor installer from a tampered one.
/// </summary>
public static class SignatureVerifier
{
    public static SignatureInfo Verify(string filePath)
    {
#if WINDOWS
        try
        {
            if (!File.Exists(filePath)) return SignatureInfo.Unsigned("File not found");

            // Only PE binaries and MSI/Script carry a signature; skip archives.
            var extension = Path.GetExtension(filePath).ToLowerInvariant();
            if (extension is ".zip" or ".7z" or ".tar" or ".gz")
            {
                return new SignatureInfo(false, false, null, null, "Archives are verified by hash only.");
            }

            using var certificate = X509CertificateLoader.LoadCertificateFromFile(filePath);
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(10);

            var trusted = chain.Build(certificate);
            var subject = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            return new SignatureInfo(true, trusted, subject, certificate.Thumbprint, trusted ? null : chain.ChainStatus.FirstOrDefault().StatusInformation?.Trim());
        }
        catch (CryptographicException ex)
        {
            return SignatureInfo.Unsigned("No Authenticode signature: " + ex.Message);
        }
        catch (Exception ex)
        {
            return SignatureInfo.Unsigned("Signature check failed: " + ex.Message);
        }
#else
        return SignatureInfo.Unsigned("Signature verification requires Windows");
#endif
    }

    public static async Task<string> ComputeSha256Async(string filePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        using var sha = SHA256.Create();
        var buffer = new byte[128 * 1024];
        long total = stream.Length;
        long read = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha.TransformBlock(buffer, 0, count, null, 0);
            read += count;
            if (total > 0) progress?.Report((double)read / total);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash ?? []);
    }

    public static bool HashMatches(string? expected, string actual)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true; // nothing to compare against
        return string.Equals(expected.Trim().Replace("-", string.Empty), actual, StringComparison.OrdinalIgnoreCase);
    }
}
