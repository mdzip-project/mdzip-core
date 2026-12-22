using System.Text.Json;
using System.Text.Json.Serialization;

namespace MDZip.Core.Models;

/// <summary>
/// Represents the optional manifest.json file at the root of a .mdz archive.
/// </summary>
public sealed class Manifest
{
    /// <summary>
    /// Specification compatibility metadata.
    /// </summary>
    [JsonPropertyName("spec")]
    public ManifestSpec? Spec { get; set; }

    /// <summary>
    /// The human-readable title of the document.
    /// </summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>
    /// The interpretation mode of the archive.
    /// Allowed values in the current draft are "document" and "project".
    /// </summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>
    /// Path to the primary Markdown file, relative to the archive root.
    /// </summary>
    [JsonPropertyName("entryPoint")]
    public string? EntryPoint { get; set; }

    /// <summary>
    /// The natural language of the document as a BCP 47 language tag.
    /// </summary>
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    /// <summary>
    /// Producer provenance metadata.
    /// </summary>
    [JsonPropertyName("producer")]
    public ManifestProducer? Producer { get; set; }

    /// <summary>
    /// Human/content author attribution metadata.
    /// </summary>
    [JsonPropertyName("author")]
    public ManifestAuthor? Author { get; set; }

    /// <summary>
    /// Legacy pre-1.0.1 field retained for backwards compatibility.
    /// </summary>
    [JsonPropertyName("mdz")]
    public string? LegacyMdz { get; set; }

    /// <summary>
    /// Legacy pre-1.0.1 field retained for backwards compatibility.
    /// </summary>
    [JsonPropertyName("authors")]
    public List<ManifestAuthor>? Authors { get; set; }

    /// <summary>
    /// A short plain-text description of the document.
    /// </summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>
    /// The version of the document itself.
    /// </summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>
    /// The creation datetime of the document in ISO 8601 format.
    /// Draft 1.0.x accepts either a string timestamp or an object containing "when".
    /// </summary>
    [JsonPropertyName("created")]
    [JsonConverter(typeof(TimestampStringOrObjectConverter))]
    public string? Created { get; set; }

    /// <summary>
    /// The last-modified datetime of the document in ISO 8601 format.
    /// Draft 1.0.x accepts either a string timestamp or an object containing "when".
    /// </summary>
    [JsonPropertyName("modified")]
    [JsonConverter(typeof(TimestampStringOrObjectConverter))]
    public string? Modified { get; set; }

    /// <summary>
    /// An SPDX license identifier or URL pointing to the license text.
    /// </summary>
    [JsonPropertyName("license")]
    public string? License { get; set; }

    /// <summary>
    /// A list of keywords or tags describing the document.
    /// </summary>
    [JsonPropertyName("keywords")]
    public List<string>? Keywords { get; set; }

    /// <summary>
    /// Archive-root-relative path to a cover image asset.
    /// </summary>
    [JsonPropertyName("cover")]
    public string? Cover { get; set; }

    /// <summary>
    /// Optional per-file mapping data used to preserve original source names.
    /// </summary>
    [JsonPropertyName("files")]
    public List<ManifestFile>? Files { get; set; }

    /// <summary>
    /// Additional user-defined manifest fields. Consumers must ignore unknown fields.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
}

/// <summary>
/// Represents the optional spec block in the manifest.
/// </summary>
public sealed class ManifestSpec
{
    /// <summary>The specification's name, <c>mdzip-spec</c>.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>The specification version the archive was written for, such as <c>1.2.2</c>.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

/// <summary>
/// Represents a producer block in the manifest.
/// </summary>
public sealed class ManifestProducer
{
    /// <summary>The application that wrote the archive.</summary>
    [JsonPropertyName("application")]
    public ManifestAgent? Application { get; set; }

    /// <summary>The MDZip core library the application used, if any.</summary>
    [JsonPropertyName("core")]
    public ManifestAgent? Core { get; set; }
}

/// <summary>
/// Represents an application/core metadata node.
/// </summary>
public sealed class ManifestAgent
{
    /// <summary>The application's or library's name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Its version.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>A URL for it, such as its home page or repository.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

/// <summary>
/// Represents an author entry in the manifest.
/// </summary>
public sealed class ManifestAuthor
{
    /// <summary>The author's name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>The author's email address.</summary>
    [JsonPropertyName("email")]
    public string? Email { get; set; }

    /// <summary>A URL for the author.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

/// <summary>
/// Represents file mapping metadata for a content file.
/// </summary>
public sealed class ManifestFile
{
    /// <summary>
    /// Archive-relative path used inside the .mdz archive.
    /// </summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>
    /// Original source-relative path before sanitization.
    /// </summary>
    [JsonPropertyName("originalPath")]
    public string? OriginalPath { get; set; }

    /// <summary>
    /// Optional display title, primarily for markdown content.
    /// </summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

/// <summary>
/// App-safe manifest metadata fields that can be edited without replacing spec-managed fields.
/// </summary>
public sealed class ManifestEditableMetadata
{
    /// <summary>The document's title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>The document's author.</summary>
    [JsonPropertyName("author")]
    public ManifestAuthor? Author { get; set; }

    /// <summary>A short plain-text description.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Keywords or tags.</summary>
    [JsonPropertyName("keywords")]
    public List<string>? Keywords { get; set; }

    /// <summary>The document's language, a BCP 47 tag such as <c>en</c>.</summary>
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    /// <summary>An SPDX license identifier, or a URL to the license text.</summary>
    [JsonPropertyName("license")]
    public string? License { get; set; }

    /// <summary>The document's own version.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>Archive path of a cover image.</summary>
    [JsonPropertyName("cover")]
    public string? Cover { get; set; }

    /// <summary><c>document</c> or <c>project</c>.</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>Archive path of the main Markdown file.</summary>
    [JsonPropertyName("entryPoint")]
    public string? EntryPoint { get; set; }
}

/// <summary>
/// Spec-managed manifest fields separated from editable metadata.
/// </summary>
public sealed class ManifestReservedFields
{
    /// <summary>The manifest's <c>spec</c> block.</summary>
    [JsonPropertyName("spec")]
    public ManifestSpec? Spec { get; set; }

    /// <summary>The manifest's <c>producer</c> block.</summary>
    [JsonPropertyName("producer")]
    public ManifestProducer? Producer { get; set; }

    /// <summary>When the document was created, ISO 8601.</summary>
    [JsonPropertyName("created")]
    public string? Created { get; set; }

    /// <summary>When the document was last modified, ISO 8601.</summary>
    [JsonPropertyName("modified")]
    public string? Modified { get; set; }

    /// <summary>Archive path of the main Markdown file.</summary>
    [JsonPropertyName("entryPoint")]
    public string? EntryPoint { get; set; }

    /// <summary><c>document</c> or <c>project</c>.</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>The manifest's <c>files</c> mapping list.</summary>
    [JsonPropertyName("files")]
    public List<ManifestFile>? Files { get; set; }
}

/// <summary>
/// Result of splitting a manifest into reserved and editable metadata.
/// </summary>
public sealed record ManifestMetadataSplit(
    ManifestReservedFields Reserved,
    ManifestEditableMetadata Editable);

/// <summary>
/// Timestamp controls for manifest creation and updates.
/// </summary>
public sealed class ManifestUpdateOptions
{
    /// <summary>Set <c>created</c> to now when the manifest has none. Default <see langword="true"/>.</summary>
    public bool SetCreatedIfMissing { get; set; } = true;

    /// <summary>Set <c>modified</c> to now. Default <see langword="true"/>.</summary>
    public bool RefreshModified { get; set; } = true;
}

internal sealed class TimestampStringOrObjectConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString();

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.TryGetProperty("when", out var when) && when.ValueKind == JsonValueKind.String)
                return when.GetString();

            return null;
        }

        using var _ = JsonDocument.ParseValue(ref reader);
        return null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(value);
    }
}
