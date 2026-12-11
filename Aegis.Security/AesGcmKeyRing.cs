using System.Security.Cryptography;

namespace Aegis.Security;

public sealed record AesGcmDecryptionKey(string KeyId, string Base64Key);

public sealed record AesGcmProtectedPayload(string KeyId, string Nonce, string Ciphertext, string Tag);

public sealed class AesGcmKeyRing
{
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private readonly byte[] _activeKey;
    private readonly Dictionary<string, byte[]> _decryptionKeys = new(StringComparer.Ordinal);

    public AesGcmKeyRing(
        string activeKeyId,
        string activeBase64Key,
        IEnumerable<AesGcmDecryptionKey>? previousKeys = null)
    {
        ActiveKeyId = ValidateKeyId(activeKeyId, "The active AES-GCM key identifier");
        _activeKey = DecodeKey(activeBase64Key, "The active AES-GCM key");
        _decryptionKeys.Add(ActiveKeyId, _activeKey);

        foreach (var previousKey in previousKeys ?? [])
        {
            ArgumentNullException.ThrowIfNull(previousKey);
            var keyId = ValidateKeyId(previousKey.KeyId, "A previous AES-GCM key identifier");
            if (_decryptionKeys.ContainsKey(keyId))
            {
                throw new InvalidOperationException("AES-GCM key identifiers must be unique.");
            }

            _decryptionKeys.Add(keyId, DecodeKey(previousKey.Base64Key, "A previous AES-GCM key"));
        }
    }

    public string ActiveKeyId { get; }

    public AesGcmProtectedPayload Protect(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        using var aes = new AesGcm(_activeKey, TagLength);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        return new AesGcmProtectedPayload(
            ActiveKeyId,
            Convert.ToBase64String(nonce),
            Convert.ToBase64String(ciphertext),
            Convert.ToBase64String(tag));
    }

    public byte[] Unprotect(
        AesGcmProtectedPayload payload,
        ReadOnlySpan<byte> associatedData,
        int maximumPlaintextBytes)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumPlaintextBytes);
        if (string.IsNullOrEmpty(payload.KeyId) ||
            !_decryptionKeys.TryGetValue(payload.KeyId, out var key) ||
            payload.Nonce is null || payload.Tag is null || payload.Ciphertext is null ||
            payload.Nonce.Length != 16 || payload.Tag.Length != 24 ||
            payload.Ciphertext.Length > ((long)maximumPlaintextBytes + 2) / 3 * 4)
        {
            throw new CryptographicException("The protected payload has an unknown key or invalid envelope.");
        }

        byte[] nonce;
        byte[] ciphertext;
        byte[] tag;
        try
        {
            nonce = Convert.FromBase64String(payload.Nonce);
            ciphertext = Convert.FromBase64String(payload.Ciphertext);
            tag = Convert.FromBase64String(payload.Tag);
        }
        catch (FormatException exception)
        {
            throw new CryptographicException("The protected payload has an invalid envelope.", exception);
        }

        if (nonce.Length != NonceLength || tag.Length != TagLength ||
            ciphertext.Length > maximumPlaintextBytes)
        {
            throw new CryptographicException("The protected payload has an invalid envelope.");
        }

        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    private static string ValidateKeyId(string keyId, string description)
    {
        if (string.IsNullOrWhiteSpace(keyId) || keyId.Length > 64 ||
            keyId.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_' and not '.'))
        {
            throw new InvalidOperationException($"{description} is invalid.");
        }

        return keyId;
    }

    private static byte[] DecodeKey(string encoded, string description)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException($"{description} must be base64 encoded.", exception);
        }

        if (key.Length != 32)
        {
            throw new InvalidOperationException($"{description} must contain exactly 256 bits.");
        }

        return key;
    }
}
