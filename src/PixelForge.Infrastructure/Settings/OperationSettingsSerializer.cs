using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PixelForge.Domain;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Settings;

public sealed class OperationSettingsSerializer : IOperationSettingsSerializer
{
    // B6 additive tag inside the existing flat object (no wrapper/shape change).
    private const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string Serialize(OperationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var json = JsonSerializer.Serialize(settings, settings.GetType(), JsonOptions);
        // Additive "$schema":1 inside the existing object. Old readers ignore
        // unknown properties (these options do not disallow unmapped members).
        // This reader honours the tag on read (DOM-05/INFRA-26): absent tag =
        // legacy payload (supported); tag <= CurrentSchemaVersion = supported;
        // tag > CurrentSchemaVersion = undecodable (see Deserialize).
        if (JsonNode.Parse(json) is JsonObject obj)
        {
            obj["$schema"] = JsonValue.Create(CurrentSchemaVersion);
            return obj.ToJsonString(JsonOptions);
        }

        return json;
    }

    // Unknown/newer OperationKind (docs 10 B6 / 02 B6-B7): do not throw and do not
    // reinterpret historical settings as a known kind's defaults. Deserialize returns
    // the distinct UnknownOperationSettings marker (Operation preserves the unknown
    // value), so runtime-type switches fall through instead of acting on wrong-kind
    // settings. This serializer has no logger and cannot skip a whole job;
    // JobRepository is the load-bearing layer: it checks Enum.IsDefined before calling
    // Deserialize and quarantines (skips + logs, row preserved) such jobs.
    // "$schema" tag (DOM-05/INFRA-26): absent = legacy (supported); <= current =
    // supported; > current = undecodable. Undecodable here returns the
    // UnknownOperationSettings marker (same as an unknown OperationKind) so a
    // future payload is never silently replaced by this operation's defaults;
    // TryDeserializeStrict returns false for the same payload, and
    // JobRepository's strict pre-decode quarantines such jobs (its
    // CanDecodeSettings default-arm handoff is tracked in the infra slice).
    // Malformed JSON still falls back to defaults below.
    public OperationSettings Deserialize(OperationKind operation, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return CreateDefault(operation);
        }

        if (ReadSchemaVersion(json) is { } version && version > CurrentSchemaVersion)
        {
            return new UnknownOperationSettings(operation);
        }

        try
        {
            return operation switch
            {
                OperationKind.ImageConvert => JsonSerializer.Deserialize<ImageConversionSettings>(json, JsonOptions) ?? new ImageConversionSettings(),
                OperationKind.AudioConvert => JsonSerializer.Deserialize<AudioConversionSettings>(json, JsonOptions) ?? new AudioConversionSettings(),
                OperationKind.VideoConvert => JsonSerializer.Deserialize<VideoConversionSettings>(json, JsonOptions) ?? new VideoConversionSettings(),
                OperationKind.UpscaleTraditional or OperationKind.UpscaleAi =>
                    JsonSerializer.Deserialize<UpscaleSettings>(json, JsonOptions) ?? new UpscaleSettings(),
                OperationKind.VideoUpscale =>
                    JsonSerializer.Deserialize<VideoUpscaleSettings>(json, JsonOptions) ?? new VideoUpscaleSettings(),
                OperationKind.OcrDocument =>
                    JsonSerializer.Deserialize<OcrSettings>(json, JsonOptions) ?? new OcrSettings(),
                OperationKind.GenerateImage =>
                    JsonSerializer.Deserialize<ImageGenerationSettings>(json, JsonOptions) ?? new ImageGenerationSettings(),
                OperationKind.DocumentConvert =>
                    JsonSerializer.Deserialize<DocumentConversionSettings>(json, JsonOptions) ?? new DocumentConversionSettings(),
                OperationKind.EbookConvert =>
                    JsonSerializer.Deserialize<EbookConversionSettings>(json, JsonOptions) ?? new EbookConversionSettings(),
                OperationKind.ArchiveConvert =>
                    JsonSerializer.Deserialize<ArchiveConversionSettings>(json, JsonOptions) ?? new ArchiveConversionSettings(),
                OperationKind.AudioProcess =>
                    JsonSerializer.Deserialize<AudioToolSettings>(json, JsonOptions) ?? new AudioToolSettings(),
                OperationKind.ImageProcess =>
                    JsonSerializer.Deserialize<ImageToolSettings>(json, JsonOptions) ?? new ImageToolSettings(),
                OperationKind.VideoProcess =>
                    JsonSerializer.Deserialize<VideoToolSettings>(json, JsonOptions) ?? new VideoToolSettings(),
                _ => new UnknownOperationSettings(operation)
            };
        }
        catch (JsonException)
        {
            // Preserved fallback for valid kinds: existing non-repository callers
            // (and tests) depend on defaults for malformed JSON. This serializer
            // has no logger, so the fallback must not be silent on the job-load
            // path -- JobRepository strict-decodes settings first and
            // quarantines + logs undecodable jobs before ever reaching this.
            return CreateDefault(operation);
        }
    }

    // RE-02 strict decode: mirrors the Deserialize switch above WITHOUT the
    // catch-to-defaults fallback. Unknown operation, malformed JSON, a JSON
    // null / wrong-root payload, and semantically invalid content (e.g. a
    // wrong-typed property such as {"ScaleFactor":"wide"}) all return false
    // with settings null, so callers (watch-folder load) can latch and
    // quarantine instead of silently replacing the payload with defaults.
    // Empty/whitespace matches Deserialize semantics: CreateDefault success
    // for a known operation, false for an unknown one.
    public bool TryDeserializeStrict(OperationKind operation, string? json, out OperationSettings? settings)
    {
        settings = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            var defaults = CreateDefault(operation);
            if (defaults is UnknownOperationSettings) return false;
            settings = defaults;
            return true;
        }

        // DOM-05/INFRA-26: a future (or malformed) $schema tag is undecodable
        // in strict mode too, consistent with Deserialize.
        var schemaVersion = ReadSchemaVersion(json);
        if (schemaVersion is null ? HasSchemaTag(json) : schemaVersion is < 1 or > CurrentSchemaVersion)
        {
            return false;
        }

        OperationSettings? result;
        try
        {
            result = operation switch
            {
                OperationKind.ImageConvert => JsonSerializer.Deserialize<ImageConversionSettings>(json, JsonOptions),
                OperationKind.AudioConvert => JsonSerializer.Deserialize<AudioConversionSettings>(json, JsonOptions),
                OperationKind.VideoConvert => JsonSerializer.Deserialize<VideoConversionSettings>(json, JsonOptions),
                OperationKind.UpscaleTraditional or OperationKind.UpscaleAi =>
                    JsonSerializer.Deserialize<UpscaleSettings>(json, JsonOptions),
                OperationKind.VideoUpscale =>
                    JsonSerializer.Deserialize<VideoUpscaleSettings>(json, JsonOptions),
                OperationKind.OcrDocument =>
                    JsonSerializer.Deserialize<OcrSettings>(json, JsonOptions),
                OperationKind.GenerateImage =>
                    JsonSerializer.Deserialize<ImageGenerationSettings>(json, JsonOptions),
                OperationKind.DocumentConvert =>
                    JsonSerializer.Deserialize<DocumentConversionSettings>(json, JsonOptions),
                OperationKind.EbookConvert =>
                    JsonSerializer.Deserialize<EbookConversionSettings>(json, JsonOptions),
                OperationKind.ArchiveConvert =>
                    JsonSerializer.Deserialize<ArchiveConversionSettings>(json, JsonOptions),
                OperationKind.AudioProcess =>
                    JsonSerializer.Deserialize<AudioToolSettings>(json, JsonOptions),
                OperationKind.ImageProcess =>
                    JsonSerializer.Deserialize<ImageToolSettings>(json, JsonOptions),
                OperationKind.VideoProcess =>
                    JsonSerializer.Deserialize<VideoToolSettings>(json, JsonOptions),
                _ => null
            };
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            settings = null;
            return false;
        }

        // A JSON literal "null" deserializes to null (Deserialize masks this
        // with ?? new T()); strict decode treats it as invalid.
        if (result is null) return false;
        // UpscaleTraditional/UpscaleAi share UpscaleSettings, whose Operation
        // follows the persisted Method; a mismatch means the payload does not
        // describe the requested operation.
        if (result.Operation != operation)
        {
            settings = null;
            return false;
        }

        settings = result;
        return true;
    }

    /// <summary>
    /// Reads the additive "$schema" tag: null when absent, malformed JSON,
    /// a non-object root, or a non-integer tag (strict callers treat a
    /// present-but-unreadable tag as undecodable via <see cref="HasSchemaTag"/>).
    /// </summary>
    private static int? ReadSchemaVersion(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("$schema", out var tag)) return null;
            return tag.ValueKind == JsonValueKind.Number && tag.TryGetInt32(out var version)
                ? version
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasSchemaTag(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("$schema", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static OperationSettings CreateDefault(OperationKind operation) => operation switch
    {
        OperationKind.ImageConvert => new ImageConversionSettings(),
        OperationKind.AudioConvert => new AudioConversionSettings(),
        OperationKind.VideoConvert => new VideoConversionSettings(),
        OperationKind.UpscaleTraditional or OperationKind.UpscaleAi => new UpscaleSettings(),
        OperationKind.VideoUpscale => new VideoUpscaleSettings(),
        OperationKind.OcrDocument => new OcrSettings(),
        OperationKind.GenerateImage => new ImageGenerationSettings(),
        OperationKind.DocumentConvert => new DocumentConversionSettings(),
        OperationKind.EbookConvert => new EbookConversionSettings(),
        OperationKind.ArchiveConvert => new ArchiveConversionSettings(),
        OperationKind.AudioProcess => new AudioToolSettings(),
        OperationKind.ImageProcess => new ImageToolSettings(),
        OperationKind.VideoProcess => new VideoToolSettings(),
        _ => new UnknownOperationSettings(operation)
    };
}

/// <summary>
/// Marker for an unknown/newer <see cref="OperationKind"/> whose settings cannot be
/// decoded by this version. Distinct runtime type (not a known kind's defaults);
/// <see cref="OperationSettings.Operation"/> preserves the unknown value. JobRepository never surfaces
/// this to callers -- it skips/logs the job instead; other callers must treat an
/// instance of this type as undecodable rather than usable settings.
/// </summary>
public sealed class UnknownOperationSettings : OperationSettings
{
    private readonly OperationKind _operation;

    public UnknownOperationSettings(OperationKind operation) => _operation = operation;

    public override OperationKind Operation => _operation;

    public override OperationSettings Clone() => new UnknownOperationSettings(_operation);
}
