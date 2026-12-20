using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aegis.DataContext;
using Aegis.Orleans;
using Microsoft.Extensions.Configuration;

namespace Aegis.IntegrationTests;

public sealed class AgentSessionStateProtectorTests
{
    [Fact]
    public void ProtectedExchangeBindsScopeOperationAndPositionAndRequiresRetainedKey()
    {
        var tenant = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var exchange = new ConversationExchange(Guid.NewGuid(), "provider", "model", DataClassification.Restricted,
            "private question", DateTimeOffset.UnixEpoch, "private answer", DateTimeOffset.UnixEpoch);
        var oldKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var encrypted = CreateProtector("old", oldKey).ProtectExchange(tenant, conversation, execution, 0, exchange);
        var rotated = CreateProtector("new", null, ("old", oldKey));
        Assert.Equal(exchange, rotated.UnprotectExchange(tenant, conversation, execution, 0, encrypted));
        Assert.ThrowsAny<CryptographicException>(() =>
            CreateProtector().UnprotectExchange(tenant, conversation, execution, 0, encrypted));
        Assert.ThrowsAny<CryptographicException>(() =>
            rotated.UnprotectExchange(Guid.NewGuid(), conversation, execution, 0, encrypted));
        Assert.ThrowsAny<CryptographicException>(() =>
            rotated.UnprotectExchange(tenant, Guid.NewGuid(), execution, 0, encrypted));
        Assert.ThrowsAny<CryptographicException>(() =>
            rotated.UnprotectExchange(tenant, conversation, Guid.NewGuid(), 0, encrypted));
        Assert.ThrowsAny<CryptographicException>(() =>
            rotated.UnprotectExchange(tenant, conversation, execution, 1, encrypted));
        Assert.ThrowsAny<CryptographicException>(() =>
            rotated.UnprotectTurn(tenant, conversation, execution, 0, encrypted[0] with { OperationId = Guid.NewGuid() }));
        Assert.ThrowsAny<CryptographicException>(() =>
            rotated.UnprotectTurn(tenant, conversation, execution, 1, encrypted[0]));
    }

    [Fact]
    public void ProtectStoresCiphertextAndBindsEverySessionIdentityField()
    {
        var protector = CreateProtector();
        var snapshot = CreateSnapshot("{\"private\":\"session data\"}");

        var storedValue = protector.Protect(
            snapshot.TenantId,
            snapshot.ConversationId,
            snapshot.ExecutionId,
            snapshot.AgentId,
            snapshot.Version,
            snapshot.SerialisedState);
        var protectedSnapshot = snapshot with { SerialisedState = storedValue };

        Assert.StartsWith(
            AgentSessionStateProtector.StorageEnvelopePrefix,
            storedValue,
            StringComparison.Ordinal);
        Assert.DoesNotContain(snapshot.SerialisedState, storedValue, StringComparison.Ordinal);
        Assert.Equal(snapshot.SerialisedState, protector.Unprotect(protectedSnapshot));
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(protectedSnapshot with { TenantId = Guid.NewGuid() }));
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(protectedSnapshot with { ConversationId = Guid.NewGuid() }));
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(protectedSnapshot with { ExecutionId = Guid.NewGuid() }));
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(protectedSnapshot with { AgentId = "different-agent" }));
        Assert.ThrowsAny<CryptographicException>(() =>
            protector.Unprotect(protectedSnapshot with { Version = snapshot.Version + 1 }));

        var envelope = JsonNode.Parse(storedValue[AgentSessionStateProtector.StorageEnvelopePrefix.Length..])!;
        var ciphertext = Convert.FromBase64String(envelope["Ciphertext"]!.GetValue<string>());
        ciphertext[0] ^= 1;
        envelope["Ciphertext"] = Convert.ToBase64String(ciphertext);
        var tamperedSnapshot = protectedSnapshot with
        {
            SerialisedState = AgentSessionStateProtector.StorageEnvelopePrefix + envelope.ToJsonString()
        };
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(tamperedSnapshot));
    }

    [Fact]
    public void LegacyJsonRemainsReadableAndIsProtectedOnItsNextWrite()
    {
        var protector = CreateProtector();
        var legacySnapshot = CreateSnapshot("{\"legacy\":true}");

        Assert.Equal(legacySnapshot.SerialisedState, protector.Unprotect(legacySnapshot));

        var protectedValue = protector.ProtectIfLegacy(legacySnapshot);
        var protectedSnapshot = legacySnapshot with { SerialisedState = protectedValue };

        Assert.StartsWith(
            AgentSessionStateProtector.StorageEnvelopePrefix,
            protectedValue,
            StringComparison.Ordinal);
        Assert.Equal(legacySnapshot.SerialisedState, protector.Unprotect(protectedSnapshot));
        Assert.Equal(protectedValue, protector.ProtectIfLegacy(protectedSnapshot));
    }

    [Fact]
    public void RetainedPreviousKeyDecryptsStoredStateAndActiveKeyEncryptsNewState()
    {
        var oldKey = Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        var activeKey = Convert.ToBase64String(Enumerable.Range(32, 32).Select(value => (byte)value).ToArray());
        var oldProtector = CreateProtector("old-key", oldKey);
        var rotatingProtector = CreateProtector("active-key", activeKey, ("old-key", oldKey));
        var oldSnapshot = CreateSnapshot("{\"key\":\"old\"}");
        var oldStored = oldProtector.Protect(
            oldSnapshot.TenantId,
            oldSnapshot.ConversationId,
            oldSnapshot.ExecutionId,
            oldSnapshot.AgentId,
            oldSnapshot.Version,
            oldSnapshot.SerialisedState);
        var storedSnapshot = oldSnapshot with { SerialisedState = oldStored };

        Assert.Equal(oldSnapshot.SerialisedState, rotatingProtector.Unprotect(storedSnapshot));

        var newStored = rotatingProtector.Protect(
            oldSnapshot.TenantId,
            oldSnapshot.ConversationId,
            oldSnapshot.ExecutionId,
            oldSnapshot.AgentId,
            oldSnapshot.Version + 1,
            "{\"key\":\"new\"}");
        var envelope = JsonNode.Parse(
            newStored[AgentSessionStateProtector.StorageEnvelopePrefix.Length..])!;
        Assert.Equal("active-key", envelope["KeyId"]!.GetValue<string>());
    }

    [Fact]
    public void MissingOrInvalidEncryptionKeyFailsClosed()
    {
        var missingKey = new ConfigurationBuilder().Build();
        var invalidKey = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Aegis:AgentSessions:KeyId"] = "active-key",
                ["Aegis:AgentSessions:Key"] = Convert.ToBase64String(new byte[16])
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => new AgentSessionStateProtector(missingKey));
        Assert.Throws<InvalidOperationException>(() => new AgentSessionStateProtector(invalidKey));
    }

    private static AgentSessionStateProtector CreateProtector(
        string keyId = "active-key",
        string? key = null,
        params (string KeyId, string Key)[] previousKeys)
    {
        var values = new Dictionary<string, string?>
        {
            ["Aegis:AgentSessions:KeyId"] = keyId,
            ["Aegis:AgentSessions:Key"] = key ?? Convert.ToBase64String(new byte[32])
        };
        for (var index = 0; index < previousKeys.Length; index++)
        {
            values[$"Aegis:AgentSessions:PreviousKeys:{index}:KeyId"] = previousKeys[index].KeyId;
            values[$"Aegis:AgentSessions:PreviousKeys:{index}:Key"] = previousKeys[index].Key;
        }

        return new AgentSessionStateProtector(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static RuntimeAgentSessionSnapshot CreateSnapshot(string serialisedState) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "test-agent",
            1,
            serialisedState,
            DateTimeOffset.UtcNow);
}
