using System.Security.Cryptography;
using System.Text;
using Aegis.Orchestration;
using Aegis.Security;

namespace Aegis.Api;

public sealed class GoalResponseProtector : IGoalResponseProtector
{
    private const int MaximumPlaintextBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly AesGcmKeyRing _keyRing;

    public GoalResponseProtector(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var activeKeyId = configuration["Aegis:GoalResponses:KeyId"]
            ?? throw new InvalidOperationException("A goal response key identifier is required.");
        var encodedActiveKey = configuration["Aegis:GoalResponses:Key"]
            ?? throw new InvalidOperationException("A base64 goal response encryption key is required.");
        var previousKeys = configuration
            .GetSection("Aegis:GoalResponses:PreviousKeys")
            .GetChildren()
            .Select(section => new AesGcmDecryptionKey(
                section["KeyId"]
                ?? throw new InvalidOperationException("A previous goal response key identifier is required."),
                section["Key"]
                ?? throw new InvalidOperationException("A base64 previous goal response decryption key is required.")))
            .ToArray();
        _keyRing = new AesGcmKeyRing(activeKeyId, encodedActiveKey, previousKeys);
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

            var payload = _keyRing.Protect(input, associatedData);
            return new ProtectedGoalResponse(payload.KeyId, payload.Nonce, payload.Ciphertext, payload.Tag);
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
        var plaintext = _keyRing.Unprotect(
            new AesGcmProtectedPayload(response.KeyId, response.Nonce, response.Ciphertext, response.Tag),
            associatedData,
            MaximumPlaintextBytes);
        try
        {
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
