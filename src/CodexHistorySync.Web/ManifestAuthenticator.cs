using System.Security.Cryptography;
using System.Text.Json;
using CodexHistorySync.Core.Crypto;
using CodexHistorySync.Core.Model;

namespace CodexHistorySync.Web;

public sealed record WebRepositoryManifest(
    int SchemaVersion,
    string RepositoryId,
    Argon2Parameters Argon2Parameters,
    byte[] Authenticator);

public sealed record AuthenticatedRepository(
    WebRepositoryManifest Manifest,
    byte[] MasterKey);

/// <summary>
/// Authenticates a remote repository manifest using either a passphrase file (Argon2id)
/// or a pre-derived 32-byte master key file (raw 32 bytes or 64-char hex).
/// </summary>
public static class ManifestAuthenticator
{
    private const int SchemaVersion = 1;
    private static readonly byte[] AuthenticationLabel = "CodexHistorySync/manifest-authentication/v1"u8.ToArray();
    private static readonly EnvelopeMetadata IndexMetadata = new(1, new LogicalObjectId("__repository_index__"), ObjectKind.RepositoryIndex);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static WebRepositoryManifest ParseManifest(byte[] manifestBytes)
    {
        ArgumentNullException.ThrowIfNull(manifestBytes);
        WebRepositoryManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<WebRepositoryManifest>(manifestBytes, JsonOptions)
                ?? throw new CryptographicException("Repository manifest is empty.");
            ValidateManifest(manifest);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            throw new CryptographicException("Repository manifest is malformed.", ex);
        }

        return manifest;
    }

    public static async Task<AuthenticatedRepository> AuthenticateWithPassphraseAsync(
        byte[] manifestBytes,
        ReadOnlyMemory<char> passphrase,
        RepositoryCrypto crypto,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(crypto);
        var manifest = ParseManifest(manifestBytes);
        var masterKey = await crypto.DeriveMasterKeyAsync(passphrase, manifest.Argon2Parameters, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            VerifyManifestAuthenticator(manifest, masterKey);
            return new AuthenticatedRepository(manifest, masterKey);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(masterKey);
            throw;
        }
    }

    public static AuthenticatedRepository AuthenticateWithMasterKey(byte[] manifestBytes, ReadOnlySpan<byte> masterKey)
    {
        if (masterKey.Length != RepositoryCrypto.MasterKeySize)
            throw new CryptographicException("Master key must be exactly 32 bytes.");
        var manifest = ParseManifest(manifestBytes);
        var copy = masterKey.ToArray();
        try
        {
            VerifyManifestAuthenticator(manifest, copy);
            return new AuthenticatedRepository(manifest, copy);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(copy);
            throw;
        }
    }

    public static async Task<int> AuthenticateIndexAsync(
        byte[] encryptedIndex,
        string repositoryId,
        ReadOnlyMemory<byte> masterKey,
        RepositoryCrypto crypto,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(encryptedIndex);
        await using var source = new MemoryStream(encryptedIndex, writable: false);
        await using var plaintext = new MemoryStream();
        await crypto.DecryptAsync(source, plaintext, masterKey, IndexMetadata, cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(plaintext.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.GetProperty("schemaVersion").GetInt32() != SchemaVersion ||
                !StringComparer.Ordinal.Equals(root.GetProperty("repositoryId").GetString(), repositoryId))
            {
                throw new CryptographicException("Repository index identity is invalid.");
            }

            return root.GetProperty("objects").GetArrayLength();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new CryptographicException("Repository index is malformed.", ex);
        }
    }

    public static byte[] ReadMasterKeyFile(string keyFilePath)
    {
        if (!File.Exists(keyFilePath))
            throw new FileNotFoundException("Master key file not found.", keyFilePath);
        var raw = File.ReadAllBytes(keyFilePath);
        if (raw.Length == RepositoryCrypto.MasterKeySize)
            return raw;

        var text = System.Text.Encoding.UTF8.GetString(raw).Trim();
        CryptographicOperations.ZeroMemory(raw);
        if (text.Length == RepositoryCrypto.MasterKeySize * 2)
        {
            try { return Convert.FromHexString(text); }
            catch (FormatException ex) { throw new CryptographicException("Key file hex is invalid.", ex); }
        }

        try
        {
            var b64 = Convert.FromBase64String(text);
            if (b64.Length == RepositoryCrypto.MasterKeySize) return b64;
            CryptographicOperations.ZeroMemory(b64);
        }
        catch (FormatException)
        {
        }

        throw new CryptographicException("Key file must contain 32 raw bytes, 64 hex chars, or 32-byte base64.");
    }

    private static void VerifyManifestAuthenticator(WebRepositoryManifest manifest, ReadOnlySpan<byte> masterKey)
    {
        var authKey = new byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, authKey, ReadOnlySpan<byte>.Empty, AuthenticationLabel);
            var expected = HMACSHA256.HashData(authKey, CanonicalPayload(manifest.RepositoryId, manifest.Argon2Parameters));
            if (!CryptographicOperations.FixedTimeEquals(expected, manifest.Authenticator))
                throw new CryptographicException("Repository manifest authentication failed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(authKey);
        }
    }

    private static void ValidateManifest(WebRepositoryManifest manifest)
    {
        if (manifest.SchemaVersion != SchemaVersion)
            throw new InvalidDataException("Repository manifest schema is unsupported.");
        if (string.IsNullOrWhiteSpace(manifest.RepositoryId) || manifest.RepositoryId is "." or ".." ||
            manifest.RepositoryId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            manifest.RepositoryId.Contains('/', StringComparison.Ordinal) || manifest.RepositoryId.Contains('\\', StringComparison.Ordinal))
            throw new InvalidDataException("Repository manifest ID is invalid.");
        ArgumentNullException.ThrowIfNull(manifest.Argon2Parameters);
        if (manifest.Authenticator is null || manifest.Authenticator.Length != 32)
            throw new InvalidDataException("Repository manifest authenticator is invalid.");
    }

    private static byte[] CanonicalPayload(string repositoryId, Argon2Parameters parameters) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = SchemaVersion,
            repositoryId,
            salt = Convert.ToBase64String(parameters.Salt),
            memoryKiB = parameters.MemoryKiB,
            iterations = parameters.Iterations,
            parallelism = parameters.Parallelism
        }, JsonOptions);
}
