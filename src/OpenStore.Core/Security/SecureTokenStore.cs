using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenStore.Core.Models;

namespace OpenStore.Core.Security;

/// <summary>
/// Stores secrets (GitHub token) encrypted with DPAPI for the current user, in a file under
/// %LocalAppData%\Open Store\secrets. DPAPI ties the ciphertext to the Windows user account,
/// so copying the file to another machine or user yields nothing.
/// </summary>
public sealed class SecureTokenStore
{
    private static readonly byte[] Entropy = "OpenStore.Token.v1"u8.ToArray();
    private readonly ILogger<SecureTokenStore> _logger;

    public SecureTokenStore(ILogger<SecureTokenStore> logger) => _logger = logger;

    private static string SecretsDirectory => Path.Combine(AppSettings.AppDataDirectory, "secrets");
    private static string TokenPath => Path.Combine(SecretsDirectory, "github.bin");

    public bool HasToken => File.Exists(TokenPath);

    public string? GetToken()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            var protectedBytes = File.ReadAllBytes(TokenPath);
#if WINDOWS
            var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
#else
            return null;
#endif
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not decrypt stored token");
            return null;
        }
    }

    public void SaveToken(string token)
    {
#if WINDOWS
        Directory.CreateDirectory(SecretsDirectory);
        var plain = Encoding.UTF8.GetBytes(token);
        var cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(TokenPath, cipher);
#else
        throw new PlatformNotSupportedException("DPAPI requires Windows");
#endif
    }

    public void ClearToken()
    {
        try
        {
            if (File.Exists(TokenPath)) File.Delete(TokenPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete stored token");
        }
    }
}
