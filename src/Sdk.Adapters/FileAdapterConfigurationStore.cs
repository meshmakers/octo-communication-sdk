using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Stores the adapter configuration in one file that only its owner can read and write, encrypted with AES-256-GCM
///     under the key of <see cref="AdapterOptions.OfflineConfigurationKeyFilePath" /> (a mounted secret).
/// </summary>
/// <remarks>
///     <para>
///         The file is a JSON envelope <c>{ formatVersion, nonce, tag, ciphertext }</c>. The ciphertext holds the
///         configuration together with the identity of the adapter, and that identity is also the associated data of
///         the encryption, so the file of another adapter does not decrypt. A copy of the file without the key reveals
///         no part of the configuration. Every write uses a new random nonce.
///     </para>
///     <para>
///         The key is read from its file on every load and save, so a rotated secret takes effect with the next write
///         (the next registration); until then a load with the new key finds no usable configuration.
///     </para>
///     <para>
///         A file in the clear-text format 1 of earlier versions is not used; the next registration replaces it.
///     </para>
///     <para>
///         Neither the configuration, the key nor the message of a JSON error (which can quote content) is logged.
///     </para>
/// </remarks>
internal sealed class FileAdapterConfigurationStore(
    IOptions<AdapterOptions> adapterOptions,
    ILogger<FileAdapterConfigurationStore> logger) : IAdapterConfigurationStore
{
    /// <summary>The format this version writes, and the newest one it reads.</summary>
    internal const int FormatVersion = 2;

    /// <summary>Length of the AES-256 key in bytes.</summary>
    internal const int KeyLength = 32;

    private const int NonceLength = 12;
    private const int TagLength = 16;

    // The payload conventions of the hub connection that delivers the same objects.
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private byte[]? _lastWritten;
    private byte[]? _lastWrittenKey;
    private string? _lastWarning;

    /// <summary>Test seam: runs after the new file is on the disk and before it replaces the old one.</summary>
    internal Action? BeforeReplace { get; set; }

    private string FilePath => adapterOptions.Value.OfflineConfigurationFilePath
                               ?? throw AdapterException.OfflineConfigurationFilePathNotSet();

    private string KeyFilePath => adapterOptions.Value.OfflineConfigurationKeyFilePath
                                  ?? throw AdapterException.OfflineConfigurationKeyFilePathNotSet();

    /// <inheritdoc />
    public async Task<AdapterConfigurationDto?> LoadAsync(CancellationToken cancellationToken)
    {
        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(FilePath))
            {
                return None("it does not exist");
            }

            var key = await ReadKeyAsync(cancellationToken);
            return Parse(await File.ReadAllBytesAsync(FilePath, cancellationToken), key);
        }
        catch (JsonException e)
        {
            return None($"it is corrupt (line {e.LineNumber}, position {e.BytePositionInLine})");
        }
        catch (AuthenticationTagMismatchException)
        {
            return None("it cannot be decrypted with the configured key (another key, another adapter or a changed file)");
        }
        catch (AdapterException e)
        {
            return None(e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return None($"it cannot be read ({e.GetType().Name})");
        }
        finally
        {
            _fileLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(AdapterConfigurationDto adapterConfiguration, CancellationToken cancellationToken)
    {
        var options = adapterOptions.Value;
        var content = JsonSerializer.SerializeToUtf8Bytes(
            new StoredConfiguration(FormatVersion, options.DedicatedTenantId ?? string.Empty,
                options.AdapterRtId ?? string.Empty, options.AdapterCkTypeId ?? string.Empty, adapterConfiguration),
            SerializerOptions);

        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            var key = await ReadKeyAsync(cancellationToken);

            // Every registration delivers the configuration twice (return value and push), mostly unchanged.
            if (_lastWritten != null && content.AsSpan().SequenceEqual(_lastWritten)
                                     && _lastWrittenKey != null && key.AsSpan().SequenceEqual(_lastWrittenKey)
                                     && File.Exists(FilePath))
            {
                return;
            }

            await ReplaceFileAsync(Path.GetFullPath(FilePath), Encrypt(content, key, options), cancellationToken);
            _lastWritten = content;
            _lastWrittenKey = key;
        }
        finally
        {
            _fileLock.Release();
        }

        logger.LogInformation(
            "Stored the adapter configuration with {PipelineCount} pipeline(s) encrypted in {FilePath}",
            adapterConfiguration.Pipelines.Count, FilePath);
    }

    /// <summary>
    ///     Reads the key: exactly 32 bytes, either raw or as base64 text (surrounding whitespace ignored).
    /// </summary>
    private async Task<byte[]> ReadKeyAsync(CancellationToken cancellationToken)
    {
        var keyFilePath = KeyFilePath;
        byte[] raw;
        try
        {
            raw = await File.ReadAllBytesAsync(keyFilePath, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw AdapterException.OfflineConfigurationKeyInvalid(
                $"the key file {keyFilePath} cannot be read ({e.GetType().Name})");
        }

        if (raw.Length == KeyLength)
        {
            return raw;
        }

        var buffer = new byte[raw.Length];
        if (Convert.TryFromBase64String(Encoding.ASCII.GetString(raw).Trim(), buffer, out var written)
            && written == KeyLength)
        {
            return buffer[..KeyLength];
        }

        throw AdapterException.OfflineConfigurationKeyInvalid(
            $"the key file {keyFilePath} holds neither 32 bytes nor 32 bytes in base64");
    }

    private static byte[] AssociatedData(AdapterOptions options) =>
        Encoding.UTF8.GetBytes(string.Join('|', "octo-adapter-configuration",
            (options.DedicatedTenantId ?? string.Empty).ToLowerInvariant(),
            (options.AdapterRtId ?? string.Empty).ToLowerInvariant(),
            (options.AdapterCkTypeId ?? string.Empty).ToLowerInvariant()));

    private static byte[] Encrypt(byte[] plaintext, byte[] key, AdapterOptions options)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData(options));
        }

        return JsonSerializer.SerializeToUtf8Bytes(new EncryptedConfiguration(FormatVersion, nonce, tag, ciphertext),
            SerializerOptions);
    }

    private AdapterConfigurationDto? Parse(byte[] content, byte[] key)
    {
        using (var document = JsonDocument.Parse(content))
        {
            // Read before the rest: a newer format may not fit the types of this version.
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("formatVersion", out var element)
                || element.ValueKind != JsonValueKind.Number
                || !element.TryGetInt32(out var formatVersion) || formatVersion < 1)
            {
                return None("it is corrupt (no valid format version)");
            }

            if (formatVersion > FormatVersion)
            {
                return None($"its format version {formatVersion} is newer than the supported version {FormatVersion}");
            }

            if (formatVersion < FormatVersion)
            {
                return None("it is stored in clear text by an earlier version; the next registration replaces it");
            }
        }

        var envelope = JsonSerializer.Deserialize<EncryptedConfiguration>(content, SerializerOptions);
        if (envelope == null || envelope.Nonce.Length != NonceLength || envelope.Tag.Length != TagLength)
        {
            return None("it is corrupt (incomplete envelope)");
        }

        var options = adapterOptions.Value;
        var plaintext = new byte[envelope.Ciphertext.Length];
        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, AssociatedData(options));
        }

        var stored = JsonSerializer.Deserialize<StoredConfiguration>(plaintext, SerializerOptions);
        if (stored == null || !IsComplete(stored.Configuration))
        {
            return None("it is corrupt (incomplete content)");
        }

        if (!IsSame(stored.TenantId, options.DedicatedTenantId)
            || !IsSame(stored.AdapterRtId, options.AdapterRtId)
            || !IsSame(stored.AdapterCkTypeId, options.AdapterCkTypeId))
        {
            return None(
                $"it belongs to adapter {stored.AdapterCkTypeId}@{stored.AdapterRtId} of tenant {stored.TenantId}");
        }

        _lastWarning = null;
        return stored.Configuration;
    }

    private static bool IsSame(string stored, string? configured) =>
        !string.IsNullOrWhiteSpace(stored) && string.Equals(stored, configured, StringComparison.OrdinalIgnoreCase);

    // The serializer checks properties, not the elements of collections.
    private static bool IsComplete(AdapterConfigurationDto configuration) =>
        configuration.Pipelines.All(pipeline =>
            pipeline is not null && pipeline.Configurations.All(entry => entry is not null));

    /// <summary>
    ///     Reports an unusable file. Several services ask at start, so the same reason is a warning only once.
    /// </summary>
    private AdapterConfigurationDto? None(string reason)
    {
        logger.Log(reason == _lastWarning ? LogLevel.Debug : LogLevel.Warning,
            "No stored adapter configuration is used from {FilePath}: {Reason}. Pipelines start only after the registration at the communication controller",
            adapterOptions.Value.OfflineConfigurationFilePath, reason);
        _lastWarning = reason;
        return null;
    }

    private async Task ReplaceFileAsync(string filePath, byte[] content, CancellationToken cancellationToken)
    {
        CreateDirectory(Path.GetDirectoryName(filePath)!);

        var temporaryPath = filePath + ".tmp";
        // A leftover of an interrupted write could carry wider access rights: the mode below applies only to a new file.
        File.Delete(temporaryPath);

        var streamOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using (var stream = new FileStream(temporaryPath, streamOptions))
        {
            await stream.WriteAsync(content, cancellationToken);
            stream.Flush(flushToDisk: true);
        }

        BeforeReplace?.Invoke();
        File.Move(temporaryPath, filePath, overwrite: true);
    }

    private static void CreateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private sealed record EncryptedConfiguration(
        int FormatVersion,
        byte[] Nonce,
        byte[] Tag,
        byte[] Ciphertext);

    private sealed record StoredConfiguration(
        int FormatVersion,
        string TenantId,
        string AdapterRtId,
        string AdapterCkTypeId,
        AdapterConfigurationDto Configuration);
}
