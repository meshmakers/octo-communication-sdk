using System.Text.Json;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Stores the adapter configuration in one JSON file that only its owner can read and write.
/// </summary>
/// <remarks>
///     The content can hold secrets in clear text: neither it nor the message of a JSON error (which can quote it) is
///     logged.
/// </remarks>
internal sealed class FileAdapterConfigurationStore(
    IOptions<AdapterOptions> adapterOptions,
    ILogger<FileAdapterConfigurationStore> logger) : IAdapterConfigurationStore
{
    /// <summary>The format this version writes, and the newest one it reads.</summary>
    internal const int FormatVersion = 1;

    // The payload conventions of the hub connection that delivers the same objects.
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private byte[]? _lastWritten;
    private string? _lastWarning;

    /// <summary>Test seam: runs after the new file is on the disk and before it replaces the old one.</summary>
    internal Action? BeforeReplace { get; set; }

    private string FilePath => adapterOptions.Value.OfflineConfigurationFilePath
                               ?? throw AdapterException.OfflineConfigurationFilePathNotSet();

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

            return Parse(await File.ReadAllBytesAsync(FilePath, cancellationToken));
        }
        catch (JsonException e)
        {
            return None($"it is corrupt (line {e.LineNumber}, position {e.BytePositionInLine})");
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
            // Every registration delivers the configuration twice (return value and push), mostly unchanged.
            if (_lastWritten != null && content.AsSpan().SequenceEqual(_lastWritten) && File.Exists(FilePath))
            {
                return;
            }

            await ReplaceFileAsync(Path.GetFullPath(FilePath), content, cancellationToken);
            _lastWritten = content;
        }
        finally
        {
            _fileLock.Release();
        }

        logger.LogInformation("Stored the adapter configuration with {PipelineCount} pipeline(s) in {FilePath}",
            adapterConfiguration.Pipelines.Count, FilePath);
    }

    private AdapterConfigurationDto? Parse(byte[] content)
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
        }

        var stored = JsonSerializer.Deserialize<StoredConfiguration>(content, SerializerOptions);
        if (stored == null || !IsComplete(stored.Configuration))
        {
            return None("it is corrupt (incomplete content)");
        }

        var options = adapterOptions.Value;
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

    private sealed record StoredConfiguration(
        int FormatVersion,
        string TenantId,
        string AdapterRtId,
        string AdapterCkTypeId,
        AdapterConfigurationDto Configuration);
}
