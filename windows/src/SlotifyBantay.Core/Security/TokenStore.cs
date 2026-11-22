using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using SlotifyBantay.Core.Storage;

namespace SlotifyBantay.Core.Security;

public interface ISecretProtector
{
    byte[] Protect(string secret);

    /// <exception cref="CryptographicException">Blob was made on another machine or is corrupt.</exception>
    string Unprotect(byte[] blob);
}

/// <summary>
/// Spec §4.1: Windows DPAPI, LocalMachine scope, so the token survives a Windows user
/// change on the shop PC but cannot be decrypted if bantay.db is copied to another PC.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Not a secret; just scopes our blobs so another app's LocalMachine blob can't be swapped in.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Slotify.Bantay.TelegramToken.v1");

    public byte[] Protect(string secret) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.LocalMachine);

    public string Unprotect(byte[] blob) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.LocalMachine));
}

/// <summary>Bot token in bantay_config.token_protected. Plain text never touches disk or logs.</summary>
public sealed class TokenStore
{
    private readonly BantayDatabase _db;
    private readonly ISecretProtector _protector;

    public TokenStore(BantayDatabase db, ISecretProtector protector)
    {
        _db = db;
        _protector = protector;
    }

    public async Task<string?> LoadAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT token_protected FROM bantay_config WHERE id = 1;";
        if (await cmd.ExecuteScalarAsync(ct) is not byte[] blob || blob.Length == 0)
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(blob);
        }
        catch (CryptographicException)
        {
            // Copied from another PC, or Windows reinstalled: treat as "not set up yet".
            return null;
        }
    }

    public async Task SaveAsync(string token, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var blob = _protector.Protect(token.Trim());

        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE bantay_config SET token_protected = $blob, enabled = 1 WHERE id = 1;";
        cmd.Parameters.AddWithValue("$blob", blob);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE bantay_config SET token_protected = NULL, enabled = 0 WHERE id = 1;";
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
