using System.Security.Cryptography;
using System.Text;
using Aegis.Orchestration;

namespace Aegis.Api;

public sealed class GoalResponseProtector : IGoalResponseProtector
{
    private const int MaximumPlaintextBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] _key;
    private readonly string _keyId;

    public GoalResponseProtector(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _keyId = configuration["Aegis:GoalResponses:KeyId"]
            ?? throw new InvalidOperationException("A goal response key identifier is required.");
        if (string.IsNullOrWhiteSpace(_keyId) || _keyId.Length > 64 ||
            _keyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
        {
            throw new InvalidOperationException("The goal response key identifier is invalid.");
        }

        var encoded = configuration["Aegis:GoalResponses:Key"]
            ?? throw new InvalidOperationException("A base64 goal response encryption key is required.");
        try
        {
            _key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("The goal response encryption key must be base64 encoded.", exception);
        }

        if (_key.Length != 32)
        {
            throw new InvalidOperationException("The goal response encryption key must contain exactly 256 bits.");
        }
    }

    public ProtectedGoalResponse Protect(Guid tenantId, Guid executionId, Guid workId, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var associatedData = AssociatedData(tenantId, executionId, workId);
        var input = StrictUtf8.GetBytes(plaintext);
        try
        {
            if (input.Length > MaximumPlaintextBytes)
            {
                throw new ArgumentException("The response exceeds the supported encrypted size.", nameof(plaintext));
            }

            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[input.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(_key, tag.Length);
            aes.Encrypt(nonce, input, ciphertext, tag, associatedData);
            return new ProtectedGoalResponse(_keyId, Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext), Convert.ToBase64String(tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    public string Unprotect(Guid tenantId, Guid executionId, Guid workId, ProtectedGoalResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var associatedData = AssociatedData(tenantId, executionId, workId);
        if (!StringComparer.Ordinal.Equals(_keyId, response.KeyId) ||
            response.Nonce.Length != 16 || response.Tag.Length != 24 ||
            response.Ciphertext.Length > ((MaximumPlaintextBytes + 2) / 3 * 4))
        {
            throw new CryptographicException("The protected goal response has an invalid key or envelope.");
        }

        var nonce = Convert.FromBase64String(response.Nonce);
        var ciphertext = Convert.FromBase64String(response.Ciphertext);
        var tag = Convert.FromBase64String(response.Tag);
        if (nonce.Length != 12 || tag.Length != 16 || ciphertext.Length > MaximumPlaintextBytes)
        {
            throw new CryptographicException("The protected goal response has an invalid envelope.");
        }

        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(_key, tag.Length);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return StrictUtf8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] AssociatedData(Guid tenantId, Guid executionId, Guid workId)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty || workId == Guid.Empty)
        {
            throw new ArgumentException("Response protection requires tenant, execution and work identifiers.");
        }

        return Encoding.UTF8.GetBytes($"Aegis.GoalResponse.v1:{tenantId:N}:{executionId:N}:{workId:N}");
    }
}
