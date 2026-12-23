using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MDZip.Core.Models;

namespace MDZip.Core;

/// <summary>
/// Validation result for a .mdz archive.
/// </summary>
public sealed class ValidationResult
{
    /// <summary>True when there are no <see cref="Errors"/>. Warnings don't make an archive invalid.</summary>
    public bool IsValid { get; init; }

    /// <summary>
    /// Problems that make the archive non-conforming, most starting with a stable code such as
    /// <c>ERR_ENTRYPOINT_MISSING:</c> (see <see cref="MdzSpec.ErrorCode"/>).
    /// </summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>Findings that don't make the archive invalid, such as a missing image or ignored manifest field.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Core logic for reading, writing, and validating .mdz archives.
/// </summary>
/// <remarks>
/// <para>Every operation is available as a static method that takes the archive's path
/// (<c>MdzArchive.ReadText("guide.mdz", entry)</c>), which opens the archive, does the one thing and
/// closes it.</para>
/// <para>To read an archive more than once, or one that is in memory, open it once with
/// <see cref="Open(string)"/>, <see cref="Open(byte[])"/> or <see cref="Open(Stream, bool)"/> and call
/// the instance methods (<c>archive.ReadText(entry)</c>). Opening applies the same checks and
/// resource limits as every static call. An open archive is read-only and not thread-safe; dispose it
/// when done. Methods that change an archive (<see cref="UpdateFiles"/>, <see cref="MoveFile"/> and
/// so on) rewrite the file on disk, so they stay static and take its path; on Windows, close an open
/// archive on the same file before changing it.</para>
/// </remarks>
public sealed class MdzArchive : IDisposable
{
    private const string ManifestFileName = "manifest.json";

    // -------------------------------------------------------------------------
    // Open once (mdzip-core#11)
    // -------------------------------------------------------------------------

    private readonly ZipArchive _zip;
    private bool _disposed;

    private MdzArchive(ZipArchive zip) => _zip = zip;

    private ZipArchive Zip => _disposed ? throw new ObjectDisposedException(nameof(MdzArchive)) : _zip;

    /// <summary>Opens an archive file once, for several reads. Dispose it when done.</summary>
    /// <param name="archivePath">The archive file. It stays open, for reading, until the archive is disposed.</param>
    /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
    /// <exception cref="InvalidOperationException">
    /// Not a readable MDZip container: <c>ERR_ZIP_INVALID</c>, <c>ERR_ZIP_ENCRYPTED</c>,
    /// <c>ERR_DUPLICATE_PATH</c>, <c>ERR_PATH_CONFLICT</c> or <c>ERR_LIMIT_EXCEEDED</c>.
    /// </exception>
    public static MdzArchive Open(string archivePath) => new(OpenChecked(archivePath));

    /// <summary>Opens an archive held in memory. The bytes aren't copied, so don't change them while it's open.</summary>
    /// <inheritdoc cref="Open(string)" path="/exception"/>
    public static MdzArchive Open(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new(OpenChecked(new MemoryStream(bytes, writable: false), leaveOpen: false));
    }

    /// <summary>
    /// Opens an archive from a stream: an upload, a download, an embedded resource, a database blob.
    /// A stream that can't seek is read into memory first.
    /// </summary>
    /// <param name="stream">The archive's bytes, from its start.</param>
    /// <param name="leaveOpen">Leave <paramref name="stream"/> open when the archive is disposed (or fails to open).</param>
    /// <inheritdoc cref="Open(string)" path="/exception"/>
    public static MdzArchive Open(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek)
            return new(OpenChecked(stream, leaveOpen));

        var buffer = new MemoryStream();
        try
        {
            stream.CopyTo(buffer);
        }
        finally
        {
            if (!leaveOpen)
                stream.Dispose();
        }
        buffer.Position = 0;
        return new(OpenChecked(buffer, leaveOpen: false));
    }

    /// <summary>Closes the archive, and its file or stream unless it was opened with <c>leaveOpen</c>.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _zip.Dispose();
    }
    private static readonly IReadOnlyDictionary<string, string> ImageMimeTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["png"] = "image/png",
            ["jpg"] = "image/jpeg",
            ["jpeg"] = "image/jpeg",
            ["gif"] = "image/gif",
            ["webp"] = "image/webp",
            ["svg"] = "image/svg+xml",
            ["avif"] = "image/avif",
            ["ico"] = "image/x-icon",
        };

    private static readonly IReadOnlyDictionary<string, string> KnownMimeTypes =
        new Dictionary<string, string>(ImageMimeTypes, StringComparer.OrdinalIgnoreCase)
        {
            ["mp3"] = "audio/mpeg",
            ["wav"] = "audio/wav",
            ["ogg"] = "audio/ogg",
            ["m4a"] = "audio/mp4",
            ["mp4"] = "video/mp4",
            ["webm"] = "video/webm",
            ["mov"] = "video/quicktime",
            ["woff"] = "font/woff",
            ["woff2"] = "font/woff2",
            ["ttf"] = "font/ttf",
            ["otf"] = "font/otf",
            ["json"] = "application/json",
            ["csv"] = "text/csv",
            ["txt"] = "text/plain",
            ["css"] = "text/css",
            ["html"] = "text/html",
            ["htm"] = "text/html",
            ["xml"] = "application/xml",
            ["pdf"] = "application/pdf",
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // -------------------------------------------------------------------------
    // Create
    // -------------------------------------------------------------------------

    /// <summary>
    /// Creates a .mdz archive from a source directory. A conforming producer always writes
    /// manifest.json (§14.1): <paramref name="manifest"/>, else the directory's own manifest.json,
    /// else a minimal one titled after the directory.
    /// </summary>
    public static void Create(
        string outputPath,
        string sourceDirectory,
        Manifest? manifest = null)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new ArgumentException($"Source directory '{sourceDirectory}' does not exist.", nameof(sourceDirectory));

        var files = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
            .Select(filePath => (
                ArchivePath: Path.GetRelativePath(sourceDirectory, filePath).Replace(Path.DirectorySeparatorChar, '/'),
                LocalPath: filePath))
            .ToList();

        var title = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory)));
        CreateArchive(outputPath, files, manifest, title);
    }

    /// <summary>
    /// Creates a .mdz archive from an explicit list of (archivePath, localPath) pairs. A conforming
    /// producer always writes manifest.json (§14.1): <paramref name="manifest"/>, else a
    /// manifest.json in <paramref name="files"/>, else a minimal one.
    /// </summary>
    public static void CreateFromFiles(
        string outputPath,
        IEnumerable<(string ArchivePath, string LocalPath)> files,
        Manifest? manifest = null) =>
        CreateArchive(outputPath, files, manifest, title: null);

    private static void CreateArchive(
        string outputPath,
        IEnumerable<(string ArchivePath, string LocalPath)> files,
        Manifest? manifest,
        string? title)
    {
        // Producers write NFC paths (§5.4).
        var fileList = files
            .Select(f => (ArchivePath: MdzSpec.Nfc(f.ArchivePath.Replace(Path.DirectorySeparatorChar, '/').Replace('\\', '/')), f.LocalPath))
            .ToList();

        JsonObject manifestNode;
        var provided = fileList.FindIndex(f => f.ArchivePath == ManifestFileName);
        if (manifest is not null)
        {
            manifestNode = ManifestToNode(manifest);
        }
        else if (provided >= 0)
        {
            manifestNode = MdzSpec.ParseManifest(ManifestText(File.ReadAllBytes(fileList[provided].LocalPath))).Manifest;
        }
        else
        {
            manifestNode = ManifestToNode(CreateManifest(new ManifestEditableMetadata { Title = string.IsNullOrWhiteSpace(title) ? null : title }));
        }
        fileList.RemoveAll(f => f.ArchivePath == ManifestFileName);

        foreach (var (archivePath, _) in fileList)
        {
            var error = PathValidator.Validate(archivePath);
            if (error is not null)
                throw new InvalidOperationException($"Invalid path '{archivePath}': {error}");
        }

        var duplicate = MdzSpec.EntrySetProblem(fileList.Select(f => f.ArchivePath));
        if (duplicate is not null)
            throw duplicate.ToException();

        CompleteProducerManifest(manifestNode, fileList.Select(f => f.ArchivePath).ToList());

        CreateAtomic(outputPath, archive =>
        {
            foreach (var (archivePath, localPath) in fileList)
                WriteFileEntry(archive, archivePath, localPath);

            WriteManifestEntry(archive, SerializeManifestNode(manifestNode));
        });

        if (manifest is not null)
            CopyManifestValues(manifestNode, manifest);
    }

    /// <summary>
    /// Builds a .mdz archive from local files with packaging options and warnings. The archive always
    /// gets manifest.json (§14.1): generated from the options, the caller's own manifest.json, or a
    /// minimal one; <c>entryPoint</c> and <c>mode</c> are filled in when missing.
    /// </summary>
    public static MdzPackBuildResult BuildArchive(
        string outputPath,
        IEnumerable<MdzPackInputFile> files,
        string rootName,
        MdzPackOptions options)
    {
        var cleanInput = files
            .Select(file => new MdzPackInputFile(NormaliseArchivePath(file.ArchivePath), file.LocalPath))
            .Where(file => !string.IsNullOrWhiteSpace(file.ArchivePath) && !file.ArchivePath.EndsWith("/", StringComparison.Ordinal))
            .ToList();

        if (cleanInput.Count == 0)
            throw new InvalidOperationException("ERR_PACK_NO_INPUT: No files found to package.");

        var generated = BuildManifestFromOptions(rootName, options);
        var skipMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // Case-folded so two names that differ only in case (§5.4 SHOULD NOT) get distinct paths.
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selected = new List<MdzSelectedFile>();
        var manifestFiles = new List<ManifestFile>();
        var invalidPathCount = 0;
        var sanitizedPathCount = 0;
        MdzSelectedFile? providedManifest = null;

        void AddSkip(string reason) =>
            skipMap[reason] = skipMap.TryGetValue(reason, out var count) ? count + 1 : 1;

        foreach (var item in cleanInput)
        {
            var originalPath = item.ArchivePath;
            // Producers write NFC paths (§5.4).
            var archivePath = MdzSpec.Nfc(originalPath);

            if (!MatchesAnyFilter(originalPath, options.Filters))
            {
                AddSkip("excluded by filter");
                continue;
            }

            if (archivePath == ManifestFileName)
            {
                if (generated is not null)
                    AddSkip("manifest.json replaced by generated manifest");
                else
                    providedManifest = new MdzSelectedFile(archivePath, originalPath, item.LocalPath);
                continue;
            }

            var pathError = PathValidator.Validate(archivePath);
            if (pathError is not null)
            {
                invalidPathCount++;
                if (!options.MapFiles)
                {
                    AddSkip("invalid path for MDZ rules");
                    continue;
                }

                archivePath = MakeUniqueArchivePath(SanitiseArchivePath(archivePath), usedPaths);
                sanitizedPathCount++;
            }
            else
            {
                archivePath = MakeUniqueArchivePath(archivePath, usedPaths);
            }

            selected.Add(new MdzSelectedFile(archivePath, originalPath, item.LocalPath));

            if (options.MapFiles && generated is not null && IsMarkdownPath(archivePath))
            {
                var title = Path.GetFileNameWithoutExtension(originalPath)
                    .Replace('_', ' ')
                    .Replace('-', ' ')
                    .Trim();
                manifestFiles.Add(new ManifestFile
                {
                    Path = archivePath,
                    OriginalPath = originalPath,
                    Title = string.IsNullOrWhiteSpace(title) ? originalPath : title,
                });
            }
        }

        JsonObject manifestNode;
        if (generated is not null)
        {
            manifestNode = ManifestToNode(generated);
        }
        else if (providedManifest is not null)
        {
            manifestNode = ReadProvidedManifest(providedManifest.LocalPath);
            selected.Add(providedManifest);
        }
        else
        {
            manifestNode = ManifestToNode(CreateManifest(new ManifestEditableMetadata
            {
                Title = string.IsNullOrWhiteSpace(options.Title) ? rootName : options.Title,
            }));
        }

        var archivePaths = selected.Where(f => f.ArchivePath != ManifestFileName).Select(file => file.ArchivePath).ToList();
        var resolvedEntryPoint = MdzSpec.TryResolveEntryPoint(archivePaths, manifestNode);
        var warningMessages = new List<string>();
        var markdownPaths = archivePaths.Where(IsMarkdownPath).ToList();

        if (!manifestNode.ContainsKey("mode") && markdownPaths.Count > 1)
        {
            warningMessages.Add(
                "Archive contains multiple Markdown files and no explicit manifest.mode; consumers will default to document mode. If these files are intended as separate documents, set mode: \"project\".");
        }

        var declaredEntryPoint = manifestNode["entryPoint"] is JsonValue declared && declared.TryGetValue<string>(out var declaredText)
            ? declaredText
            : null;

        if (options.CreateIndex && resolvedEntryPoint is null)
        {
            if (!string.IsNullOrWhiteSpace(declaredEntryPoint))
                throw new InvalidOperationException($"ERR_PACK_ENTRYPOINT_MISSING: Manifest entry-point \"{declaredEntryPoint}\" does not exist.");

            var generatedIndex = BuildGeneratedIndex(markdownPaths, options.Title ?? rootName);
            var generatedPath = MakeUniqueArchivePath("index.md", usedPaths);
            var generatedLocalPath = Path.Combine(Path.GetTempPath(), $"mdzip-core-index-{Guid.NewGuid():N}.md");
            File.WriteAllText(generatedLocalPath, generatedIndex, Encoding.UTF8);
            selected.Add(new MdzSelectedFile(generatedPath, "[generated]", generatedLocalPath));
            archivePaths.Add(generatedPath);
            resolvedEntryPoint = generatedPath;
            manifestNode["entryPoint"] = generatedPath;
        }
        else if (!string.IsNullOrWhiteSpace(declaredEntryPoint)
            && MdzSpec.FindPath(archivePaths, declaredEntryPoint.StartsWith("./", StringComparison.Ordinal) ? declaredEntryPoint[2..] : declaredEntryPoint) is null)
        {
            throw new InvalidOperationException($"ERR_PACK_ENTRYPOINT_MISSING: Manifest entry-point \"{declaredEntryPoint}\" does not exist in archive.");
        }

        // entryPoint is required in a producer's manifest (§6.2, §14.1): record the one that resolved.
        if (!manifestNode.ContainsKey("entryPoint") && resolvedEntryPoint is not null)
            manifestNode["entryPoint"] = resolvedEntryPoint;
        if (!manifestNode.ContainsKey("mode"))
            manifestNode["mode"] = "document";
        if (manifestNode["spec"] is not JsonObject spec)
            manifestNode["spec"] = spec = new JsonObject();
        spec["name"] ??= MdzSpec.SpecName;
        spec["version"] ??= MdzSpec.SpecVersion;

        if (options.MapFiles && generated is not null)
            manifestNode["files"] = JsonSerializer.SerializeToNode(manifestFiles, WriteJsonOptions);

        try
        {
            CreateAtomic(outputPath, archive =>
            {
                foreach (var item in selected.Where(f => f.ArchivePath != ManifestFileName))
                    WriteFileEntry(archive, item.ArchivePath, item.LocalPath);

                WriteManifestEntry(archive, SerializeManifestNode(manifestNode));
            });
        }
        finally
        {
            foreach (var generatedFile in selected.Where(file => file.OriginalPath == "[generated]"))
            {
                if (File.Exists(generatedFile.LocalPath))
                    File.Delete(generatedFile.LocalPath);
            }
        }

        return new MdzPackBuildResult(
            NodeToManifest(manifestNode),
            resolvedEntryPoint,
            archivePaths,
            selected,
            new MdzPackWarnings(
                invalidPathCount,
                sanitizedPathCount,
                skipMap,
                warningMessages,
                resolvedEntryPoint is null));
    }

    // -------------------------------------------------------------------------
    // Update (in-place)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Adds a file to an existing .mdz archive or replaces an existing entry at the same archive path
    /// (matched case-sensitively after NFC, §5.4.1). See <see cref="UpdateFiles"/>.
    /// </summary>
    public static void AddFile(string archivePath, string archiveEntryPath, string localFilePath)
    {
        if (!File.Exists(localFilePath))
            throw new FileNotFoundException($"Source file '{localFilePath}' does not exist.", localFilePath);

        UpdateFiles(archivePath, [new ArchiveWriteSpec(archiveEntryPath, localFilePath)]);
    }

    /// <summary>
    /// Removes a file from an existing .mdz archive (matched case-sensitively after NFC, §5.4.1).
    /// See <see cref="UpdateFiles"/>.
    /// </summary>
    public static void RemoveFile(string archivePath, string archiveEntryPath) =>
        UpdateFiles(archivePath, writes: [], removals: [archiveEntryPath]);

    /// <summary>
    /// Removes multiple files from an existing .mdz archive in one atomic rewrite.
    /// </summary>
    public static ArchiveMutationResult RemoveFiles(
        string archivePath,
        IEnumerable<string> archiveEntryPaths) =>
        UpdateFiles(archivePath, writes: [], removals: archiveEntryPaths);

    /// <summary>
    /// Applies multiple archive entry writes and removals in one atomic rewrite (§14.1).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Paths match case-sensitively after NFC (§5.4.1); written paths are stored in NFC.</item>
    /// <item>Untouched entries keep their bytes, timestamps and attributes. Folder entries (<c>name/</c>)
    /// are kept unless named in <paramref name="removals"/>, with their trailing <c>/</c>. Symbolic link
    /// entries are kept unless <paramref name="dropSpecialFiles"/> is true or they are named in
    /// <paramref name="removals"/> (§4, §14.1).</item>
    /// <item>The result must still be one archive: a written file whose path is also a folder throws
    /// <c>ERR_PATH_CONFLICT</c> (§5.4).</item>
    /// <item>The existing manifest is kept as read — unknown fields and descriptive values this library
    /// would ignore survive (§6.3) — and its <c>modified</c> refreshed. An archive without a manifest
    /// gets one recording its entry point.</item>
    /// <item>Throws <c>ERR_ENTRYPOINT_CHANGED</c> if the change would move the entry point, unless
    /// <paramref name="manifest"/> or a written manifest.json sets it explicitly.</item>
    /// </list>
    /// </remarks>
    public static ArchiveMutationResult UpdateFiles(
        string archivePath,
        IEnumerable<ArchiveWriteSpec> writes,
        IEnumerable<string>? removals = null,
        Manifest? manifest = null,
        bool dropSpecialFiles = false)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException($"Archive '{archivePath}' does not exist.", archivePath);

        var normalizedWrites = new Dictionary<string, ArchiveWriteSpec>(StringComparer.Ordinal);
        foreach (var write in writes)
        {
            // Producers write NFC paths (§5.4).
            var normalisedPath = MdzSpec.Nfc(NormaliseArchivePath(write.ArchivePath));
            var pathError = PathValidator.Validate(normalisedPath);
            if (pathError is not null)
                throw new InvalidOperationException($"ERR_PATH_INVALID: Invalid path '{normalisedPath}': {pathError}");

            if (!File.Exists(write.LocalPath))
                throw new FileNotFoundException($"Source file '{write.LocalPath}' does not exist.", write.LocalPath);

            normalizedWrites[normalisedPath] = new ArchiveWriteSpec(normalisedPath, write.LocalPath);
        }

        var removalRequests = new List<string>();
        foreach (var removal in removals ?? [])
        {
            var normalisedPath = NormaliseArchivePath(removal);
            var pathError = PathValidator.Validate(normalisedPath);
            if (pathError is not null)
                throw new InvalidOperationException($"ERR_PATH_INVALID: Invalid path '{normalisedPath}': {pathError}");
            removalRequests.Add(normalisedPath);
        }

        ArchiveMutationResult? result = null;
        CreateAtomic(archivePath, destinationArchive =>
        {
            using var sourceArchive = OpenChecked(archivePath);
            var fileEntries = FileEntries(sourceArchive).ToList();
            var specialEntries = sourceArchive.Entries.Where(IsSymlink).ToList();
            var folderEntries = sourceArchive.Entries.Where(IsDirectoryEntry).ToList();
            var existingPaths = fileEntries.Select(EntryPath).Where(p => p != ManifestFileName).ToList();

            // Removals: NFC key → stored name, which must exist (symbolic links and folder entries included).
            var normalizedRemovals = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var removal in removalRequests)
            {
                var stored = MdzSpec.FindPath(fileEntries.Concat(specialEntries).Concat(folderEntries).Select(EntryPath), removal)
                    ?? throw new FileNotFoundException($"ERR_NOT_FOUND: Entry '{removal}' was not found in archive.", removal);
                normalizedRemovals[MdzSpec.Nfc(stored)] = stored;
            }
            if (dropSpecialFiles)
            {
                foreach (var special in specialEntries)
                    normalizedRemovals[MdzSpec.Nfc(EntryPath(special))] = EntryPath(special);
            }
            foreach (var key in normalizedRemovals.Keys)
                normalizedWrites.Remove(key);

            var changing = normalizedWrites.Count > 0 || normalizedRemovals.Count > 0;
            // An unreadable existing manifest blocks a save that would keep it, not one that replaces or removes it.
            var keepsManifest = !normalizedRemovals.ContainsKey(ManifestFileName) && !normalizedWrites.ContainsKey(ManifestFileName);
            JsonObject? existingManifest;
            try
            {
                existingManifest = ReadManifestNode(sourceArchive, requireValid: keepsManifest && (changing || manifest is not null));
            }
            catch (InvalidOperationException ex)
            {
                throw MdzSpec.Error("ERR_MANIFEST_INVALID", $"Existing manifest.json is invalid: {ex.Message}");
            }
            var entryPointBefore = MdzSpec.TryResolveEntryPoint(existingPaths, existingManifest);

            // The manifest to write: an explicit manifest.json write > the manifest argument > the
            // existing one refreshed > a new one for an archive that has none (§14.1).
            JsonObject? manifestNode = null;
            var explicitManifest = false;
            if (normalizedWrites.TryGetValue(ManifestFileName, out var manifestWrite))
            {
                explicitManifest = true;
                manifestNode = MdzSpec.ParseManifest(ManifestText(File.ReadAllBytes(manifestWrite.LocalPath))).Manifest;
                StampManifestNode(manifestNode, setCreatedIfMissing: true);
                EnsureWritableManifest(manifestNode);
            }
            else if (manifest is not null)
            {
                explicitManifest = true;
                manifestNode = ManifestToNode(UpdateManifest(manifest));
                EnsureWritableManifest(manifestNode);
            }
            else if (changing && !normalizedRemovals.ContainsKey(ManifestFileName))
            {
                if (existingManifest is not null)
                {
                    // Kept as read, so unknown fields — and descriptive values this library would
                    // ignore — survive the save (§6.3); only critical fields must be valid.
                    manifestNode = existingManifest;
                    StampManifestNode(manifestNode, setCreatedIfMissing: false);
                    MdzSpec.CheckManifest(manifestNode);
                }
                else
                {
                    manifestNode = ManifestToNode(CreateManifest());
                }
            }

            // Producers MUST write entryPoint (§14.1). A manifest that doesn't name one records the file
            // the archive opened at, so adding another root Markdown file can't make discovery ambiguous.
            if (manifestNode is not null && !manifestNode.ContainsKey("entryPoint") && entryPointBefore is not null
                && !normalizedRemovals.ContainsKey(MdzSpec.Nfc(entryPointBefore)))
            {
                manifestNode["entryPoint"] = entryPointBefore;
            }

            var nextPaths = existingPaths
                .Where(path => !normalizedRemovals.ContainsKey(MdzSpec.Nfc(path)) && !normalizedWrites.ContainsKey(MdzSpec.Nfc(path)))
                .Concat(normalizedWrites.Keys.Where(path => path != ManifestFileName))
                .ToList();
            var nextManifest = manifestNode ?? (normalizedRemovals.ContainsKey(ManifestFileName) ? null : existingManifest);
            var entryPointAfter = MdzSpec.ResolveEntryPoint(nextPaths, nextManifest);
            if (entryPointBefore is not null && !explicitManifest && !MdzSpec.SamePath(entryPointBefore, entryPointAfter))
            {
                throw MdzSpec.Error(
                    "ERR_ENTRYPOINT_CHANGED",
                    $"this change would move the entry point from \"{entryPointBefore}\" to \"{entryPointAfter}\"; set manifest entryPoint to change it.");
            }

            // Every entry not removed or replaced is kept, folder entries included (§14.1).
            var keptEntries = sourceArchive.Entries.Where(sourceEntry =>
            {
                var key = MdzSpec.Nfc(EntryPath(sourceEntry));
                return !normalizedRemovals.ContainsKey(key)
                    && !normalizedWrites.ContainsKey(key)
                    && !(manifestNode is not null && key == ManifestFileName);
            }).ToList();
            var problem = MdzSpec.EntrySetProblem(keptEntries.Select(EntryPath)
                .Concat(normalizedWrites.Keys.Where(path => path != ManifestFileName))
                .Concat(manifestNode is null ? [] : [ManifestFileName]));
            if (problem is not null)
                throw problem.ToException();

            foreach (var sourceEntry in keptEntries)
                CopyEntry(sourceEntry, destinationArchive);

            foreach (var write in normalizedWrites.Values.Where(write => write.ArchivePath != ManifestFileName))
                WriteFileEntry(destinationArchive, write.ArchivePath, write.LocalPath);

            if (manifestNode is not null)
                WriteManifestEntry(destinationArchive, SerializeManifestNode(manifestNode));

            var archivePaths = nextPaths
                .Concat(nextManifest is null ? [] : [ManifestFileName])
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            result = new ArchiveMutationResult(
                manifestNode is null ? null : NodeToManifest(manifestNode),
                entryPointAfter,
                archivePaths);
        });

        return result!;
    }

    /// <summary>
    /// Moves (renames) a file inside an existing .mdz archive in one atomic rewrite, keeping the
    /// manifest's own references to it correct (mdzip-core#12).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The manifest's <c>entryPoint</c>, <c>cover</c> and <c>files[].path</c> are updated when they
    /// name the moved file. Moving the entry point moves it: the result never opens at another file.</item>
    /// <item>The entry keeps its content, timestamp and attributes; only its name changes. Every other
    /// entry is kept unchanged, folder entries and symbolic links included.</item>
    /// <item>The new path must pass the spec's path rules (<c>ERR_PATH_INVALID</c>) and is stored in NFC.
    /// It must not name another file, including one that differs only in letter case, nor a folder
    /// (<c>ERR_DUPLICATE_PATH</c>, <c>ERR_PATH_CONFLICT</c>). A case-only rename of the same file is
    /// allowed. <c>manifest.json</c> can't be moved, nor moved onto.</item>
    /// <item>Links to the file inside Markdown documents are not rewritten.</item>
    /// <item>The manifest is kept as read (§6.3) and its <c>modified</c> refreshed; an archive without one
    /// gets one recording its entry point. If anything fails, the archive is left unchanged.</item>
    /// </list>
    /// </remarks>
    /// <param name="archivePath">The archive file.</param>
    /// <param name="oldPath">The file's current path in the archive (matched case-sensitively after NFC, §5.4.1).</param>
    /// <param name="newPath">Its new path.</param>
    /// <exception cref="FileNotFoundException">The archive, or <paramref name="oldPath"/> in it (<c>ERR_NOT_FOUND</c>), doesn't exist.</exception>
    /// <exception cref="InvalidOperationException">An invalid or conflicting path, or an invalid manifest.</exception>
    public static ArchiveMutationResult MoveFile(string archivePath, string oldPath, string newPath)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException($"Archive '{archivePath}' does not exist.", archivePath);

        var from = NormaliseArchivePath(oldPath);
        var to = MdzSpec.Nfc(NormaliseArchivePath(newPath));
        var pathError = PathValidator.Validate(to);
        if (pathError is not null)
            throw MdzSpec.Error("ERR_PATH_INVALID", $"Invalid path '{to}': {pathError}");
        if (MdzSpec.SamePath(from, ManifestFileName) || MdzSpec.SamePath(to, ManifestFileName)
            || to.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase))
        {
            throw MdzSpec.Error("ERR_PATH_INVALID", "manifest.json can't be moved, and no file can be moved onto it.");
        }

        ArchiveMutationResult? result = null;
        CreateAtomic(archivePath, destinationArchive =>
        {
            using var sourceArchive = OpenChecked(archivePath);
            var fileEntries = FileEntries(sourceArchive).ToList();
            var existingPaths = fileEntries.Select(EntryPath).Where(p => p != ManifestFileName).ToList();

            var stored = MdzSpec.FindPath(existingPaths, from)
                ?? throw new FileNotFoundException($"ERR_NOT_FOUND: Entry '{from}' was not found in archive.", from);
            var moving = fileEntries.First(entry => EntryPath(entry) == stored);

            // Another file at the new path, exactly or by letter case only, is a collision; the file
            // itself is not, so a case-only rename works.
            var clash = sourceArchive.Entries.Where(entry => !IsDirectoryEntry(entry)).Select(EntryPath).FirstOrDefault(path =>
                path != stored
                && MdzSpec.Nfc(path).Equals(to, StringComparison.OrdinalIgnoreCase));
            if (clash is not null)
            {
                throw MdzSpec.Error(
                    "ERR_DUPLICATE_PATH",
                    MdzSpec.SamePath(clash, to)
                        ? $"'{to}' already exists in the archive."
                        : $"'{to}' differs only in letter case from '{clash}', which already exists in the archive (§5.4).");
            }
            var nextNames = sourceArchive.Entries.Select(EntryPath).Where(path => path != stored).Append(to).ToList();
            var problem = MdzSpec.EntrySetProblem(nextNames);
            if (problem is not null)
                throw problem.ToException();

            JsonObject? existingManifest;
            try
            {
                existingManifest = ReadManifestNode(sourceArchive, requireValid: true);
            }
            catch (InvalidOperationException ex)
            {
                throw MdzSpec.Error("ERR_MANIFEST_INVALID", $"Existing manifest.json is invalid: {ex.Message}");
            }
            var entryPointBefore = MdzSpec.TryResolveEntryPoint(existingPaths, existingManifest);

            JsonObject manifestNode;
            if (existingManifest is not null)
            {
                // Kept as read, so unknown fields survive (§6.3); only critical fields must be valid.
                manifestNode = existingManifest;
                StampManifestNode(manifestNode, setCreatedIfMissing: false);
                MdzSpec.CheckManifest(manifestNode);
            }
            else
            {
                manifestNode = ManifestToNode(CreateManifest());
            }

            RenameManifestPath(manifestNode, "entryPoint", stored, to);
            RenameManifestPath(manifestNode, "cover", stored, to);
            if (manifestNode["files"] is JsonArray mapped)
            {
                foreach (var item in mapped.OfType<JsonObject>())
                    RenameManifestPath(item, "path", stored, to);
            }

            // Producers MUST write entryPoint (§14.1): record the file the archive opened at, moved
            // with it if it was this one.
            if (!manifestNode.ContainsKey("entryPoint") && entryPointBefore is not null)
                manifestNode["entryPoint"] = MdzSpec.SamePath(entryPointBefore, stored) ? to : entryPointBefore;

            var nextPaths = existingPaths.Where(path => path != stored).Append(to).ToList();
            var expected = entryPointBefore is not null && MdzSpec.SamePath(entryPointBefore, stored) ? to : entryPointBefore;
            var entryPointAfter = MdzSpec.ResolveEntryPoint(nextPaths, manifestNode);
            if (expected is not null && !MdzSpec.SamePath(expected, entryPointAfter))
            {
                throw MdzSpec.Error(
                    "ERR_ENTRYPOINT_CHANGED",
                    $"this move would change the entry point from \"{expected}\" to \"{entryPointAfter}\".");
            }

            foreach (var sourceEntry in sourceArchive.Entries)
            {
                var name = EntryPath(sourceEntry);
                if (name == ManifestFileName)
                    continue;
                if (sourceEntry == moving)
                    CopyEntry(sourceEntry, destinationArchive, to);
                else
                    CopyEntry(sourceEntry, destinationArchive);
            }
            WriteManifestEntry(destinationArchive, SerializeManifestNode(manifestNode));

            result = new ArchiveMutationResult(
                NodeToManifest(manifestNode),
                entryPointAfter,
                nextPaths.Append(ManifestFileName).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList());
        });

        return result!;
    }

    /// <summary>Points a manifest path field at <paramref name="to"/> when it names <paramref name="from"/>, keeping a leading <c>./</c>.</summary>
    private static void RenameManifestPath(JsonObject node, string field, string from, string to)
    {
        if (node[field] is not JsonValue value || !value.TryGetValue<string>(out var path))
            return;
        var dotSlash = path.StartsWith("./", StringComparison.Ordinal);
        if (MdzSpec.SamePath(dotSlash ? path[2..] : path, from))
            node[field] = dotSlash ? "./" + to : to;
    }

    // -------------------------------------------------------------------------
    // Extract
    // -------------------------------------------------------------------------

    /// <summary>
    /// Extracts a .mdz archive to a destination directory. Symbolic link entries are skipped, never
    /// created as links (§13.1); see <see cref="ListSpecialFiles(string)"/>.
    /// </summary>
    public static void Extract(string archivePath, string destinationDirectory)
    {
        using var archive = Open(archivePath);
        archive.Extract(destinationDirectory);
    }

    /// <inheritdoc cref="Extract(string, string)"/>
    public void Extract(string destinationDirectory)
    {
        var archive = Zip;

        Directory.CreateDirectory(destinationDirectory);

        foreach (var entry in FileEntries(archive))
        {
            var entryPath = EntryPath(entry);

            var error = PathValidator.Validate(entryPath);
            if (error is not null)
                throw new InvalidOperationException($"Refusing to extract entry with invalid path: {error}");

            var destPath = Path.Combine(destinationDirectory, entryPath.Replace('/', Path.DirectorySeparatorChar));

            // Ensure the path does not escape destination directory
            var fullDest = Path.GetFullPath(destPath);
            var fullDestDir = Path.GetFullPath(destinationDirectory);
            if (!fullDest.StartsWith(fullDestDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !fullDest.Equals(fullDestDir, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Path traversal attempt detected for entry '{entry.FullName}'.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            try
            {
                using var fileStream = File.Create(destPath);
                CopyEntryData(entry, fileStream);
            }
            catch (InvalidOperationException)
            {
                File.Delete(destPath); // never leave a truncated or corrupt file behind
                throw;
            }
        }
    }

    // -------------------------------------------------------------------------
    // List
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns a list of all file entry paths within the archive. Symbolic link entries are not
    /// listed (§13.1); see <see cref="ListSpecialFiles(string)"/>.
    /// </summary>
    public static IReadOnlyList<string> List(string archivePath)
    {
        using var archive = Open(archivePath);
        return archive.List();
    }

    /// <inheritdoc cref="List(string)"/>
    public IReadOnlyList<string> List() =>
        FileEntries(Zip)
            .Select(EntryPath)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Symbolic link entries (and other special files) in the archive. They are not listed, can't be
    /// read and are never followed (§4, §13.1); <see cref="Validate(string)"/> reports them. Mutations keep them
    /// unless <c>dropSpecialFiles</c> is set.
    /// </summary>
    public static IReadOnlyList<string> ListSpecialFiles(string archivePath)
    {
        using var archive = Open(archivePath);
        return archive.ListSpecialFiles();
    }

    /// <inheritdoc cref="ListSpecialFiles(string)"/>
    public IReadOnlyList<string> ListSpecialFiles() =>
        Zip.Entries.Where(IsSymlink).Select(EntryPath).ToList();

    /// <summary>
    /// Returns true when a file or directory entry exists in the archive (case-sensitive after NFC, §5.4.1).
    /// </summary>
    public static bool HasEntry(string archivePath, string archiveEntryPath)
    {
        using var archive = Open(archivePath);
        return archive.HasEntry(archiveEntryPath);
    }

    /// <inheritdoc cref="HasEntry(string, string)"/>
    public bool HasEntry(string archiveEntryPath) =>
        FindEntryWithDirectoryFallback(Zip, archiveEntryPath) is not null;

    /// <summary>
    /// Finds a file or directory entry by archive path: case-sensitive after NFC normalization (§5.4.1).
    /// </summary>
    public static ArchiveEntry? FindEntry(string archivePath, string archiveEntryPath)
    {
        using var archive = Open(archivePath);
        return archive.FindEntry(archiveEntryPath);
    }

    /// <inheritdoc cref="FindEntry(string, string)"/>
    public ArchiveEntry? FindEntry(string archiveEntryPath)
    {
        var entry = FindEntryWithDirectoryFallback(Zip, archiveEntryPath);
        return entry is null ? null : ToArchiveEntry(entry);
    }

    /// <summary>
    /// The stored path of an entry whose name differs from <paramref name="archiveEntryPath"/> only in
    /// case, for reporting a failed lookup ("did you mean ...?", §5.4.1). Never use it to open the entry.
    /// </summary>
    public static string? FindCaseOnlyMatch(string archivePath, string archiveEntryPath)
    {
        using var archive = Open(archivePath);
        return archive.FindCaseOnlyMatch(archiveEntryPath);
    }

    /// <inheritdoc cref="FindCaseOnlyMatch(string, string)"/>
    public string? FindCaseOnlyMatch(string archiveEntryPath)
    {
        var wanted = MdzSpec.Nfc(NormaliseArchivePath(archiveEntryPath));
        return List().FirstOrDefault(path =>
            MdzSpec.Nfc(path).Equals(wanted, StringComparison.OrdinalIgnoreCase)
            && !MdzSpec.SamePath(path, wanted));
    }

    /// <summary>
    /// Returns detailed information for every file and folder entry in the archive, sorted by path
    /// (case-insensitive). A stored folder entry has <see cref="ArchiveEntry.IsDirectory"/> set and
    /// its stored path, ending in <c>/</c> (<c>docs/</c>), with size 0; folders that only appear in
    /// file paths aren't listed (see <see cref="BuildPathTree(string)"/>). Symbolic link entries are
    /// not listed (§13.1); see <see cref="ListSpecialFiles(string)"/>. <see cref="List(string)"/>
    /// lists files only.
    /// </summary>
    public static IReadOnlyList<ArchiveEntry> ListDetailed(string archivePath)
    {
        using var archive = Open(archivePath);
        return archive.ListDetailed();
    }

    /// <inheritdoc cref="ListDetailed(string)"/>
    public IReadOnlyList<ArchiveEntry> ListDetailed() =>
        Zip.Entries
            .Where(entry => !IsSymlink(entry))
            .Select(ToArchiveEntry)
            .OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Builds an inferred folder tree from all file paths in the archive.
    /// </summary>
    public static IReadOnlyList<PathTreeNode> BuildPathTree(string archivePath) =>
        BuildPathTree(List(archivePath));

    /// <inheritdoc cref="BuildPathTree(string)"/>
    public IReadOnlyList<PathTreeNode> BuildPathTree() => BuildPathTree(List());

    /// <summary>
    /// Builds an inferred folder tree from archive-relative paths.
    /// </summary>
    public static IReadOnlyList<PathTreeNode> BuildPathTree(IEnumerable<string> paths)
    {
        var roots = new List<PathTreeNode>();

        foreach (var archivePath in SortArchivePaths(paths))
        {
            var parts = archivePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .ToArray();
            var siblings = roots;
            var currentPath = string.Empty;

            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                currentPath = string.IsNullOrEmpty(currentPath) ? part : $"{currentPath}/{part}";
                var isDirectory = i < parts.Length - 1;
                var node = EnsureTreeNode(siblings, part, currentPath, isDirectory);
                siblings = node.Children;
            }
        }

        SortTreeNodes(roots);
        return roots;
    }

    // -------------------------------------------------------------------------
    // Inspect / Read manifest
    // -------------------------------------------------------------------------

    /// <summary>
    /// Reads manifest.json from the archive, or returns null if not present (§6.4).
    /// </summary>
    /// <remarks>
    /// Throws <c>ERR_MANIFEST_INVALID</c> for an unreadable manifest and the matching error for an
    /// invalid critical field (<c>spec</c>, <c>spec.version</c>, <c>mode</c>, <c>entryPoint</c>).
    /// Descriptive fields with a wrong type or value are ignored — left out of the result and reported
    /// by <see cref="Validate(string)"/>. Unknown top-level fields are kept in
    /// <see cref="Manifest.AdditionalFields"/>.
    /// </remarks>
    public static Manifest? ReadManifest(string archivePath)
    {
        using var archive = Open(archivePath);
        return archive.ReadManifest();
    }

    /// <inheritdoc cref="ReadManifest(string)"/>
    public Manifest? ReadManifest()
    {
        var node = ReadManifestNode(Zip, requireValid: true);
        if (node is null)
            return null;

        foreach (var field in MdzSpec.CheckManifest(node))
            node.Remove(field);
        return NodeToManifest(node);
    }

    /// <summary>
    /// Creates a canonical manifest from editable metadata.
    /// </summary>
    public static Manifest CreateManifest(ManifestEditableMetadata? metadata = null)
    {
        var manifest = new Manifest();
        ApplyManifestMetadata(manifest, metadata);
        EnsureCanonicalManifest(manifest);
        return manifest;
    }

    /// <summary>
    /// Updates a manifest while preserving spec-managed fields unless metadata explicitly changes them.
    /// </summary>
    public static Manifest UpdateManifest(
        Manifest? manifest,
        ManifestEditableMetadata? metadata = null,
        ManifestUpdateOptions? options = null)
    {
        var next = manifest is null ? new Manifest() : CloneManifest(manifest);
        EnsureCanonicalManifest(next, options);

        if (metadata is not null)
            ApplyManifestMetadata(next, metadata);

        EnsureCanonicalManifest(next, options);
        return next;
    }

    /// <summary>
    /// Updates manifest.json in an archive atomically and returns the manifest that was written.
    /// The existing manifest is edited as JSON, so every field it has — nested unknown fields
    /// included — survives (§6.3). An archive without a manifest gets one.
    /// </summary>
    public static Manifest UpdateManifest(
        string archivePath,
        ManifestEditableMetadata? metadata,
        ManifestUpdateOptions? options = null)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException($"Archive '{archivePath}' does not exist.", archivePath);

        options ??= new ManifestUpdateOptions();
        Manifest? updatedManifest = null;
        CreateAtomic(archivePath, destinationArchive =>
        {
            using var sourceArchive = OpenChecked(archivePath);
            var archivePaths = FileEntries(sourceArchive).Select(EntryPath).Where(p => p != ManifestFileName).ToList();
            var existing = ReadManifestNode(sourceArchive, requireValid: true);
            var entryPointBefore = MdzSpec.TryResolveEntryPoint(archivePaths, existing);

            var node = existing ?? ManifestToNode(CreateManifest());
            if (!node.ContainsKey("entryPoint") && entryPointBefore is not null)
                node["entryPoint"] = entryPointBefore;
            ApplyManifestMetadata(node, metadata);
            StampManifestNode(node, options.SetCreatedIfMissing, options.RefreshModified);
            MdzSpec.CheckManifest(node);
            MdzSpec.ResolveEntryPoint(archivePaths, node);

            // Every other entry is kept: files, folder entries and symbolic links (§14.1).
            foreach (var sourceEntry in sourceArchive.Entries)
            {
                if (EntryPath(sourceEntry) != ManifestFileName)
                    CopyEntry(sourceEntry, destinationArchive);
            }

            WriteManifestEntry(destinationArchive, SerializeManifestNode(node));
            updatedManifest = NodeToManifest(node);
        });

        return updatedManifest!;
    }

    /// <summary>
    /// Splits a manifest into spec-managed fields and editable metadata.
    /// </summary>
    public static ManifestMetadataSplit SplitManifestMetadata(Manifest manifest) =>
        new(
            new ManifestReservedFields
            {
                Spec = manifest.Spec,
                Producer = manifest.Producer,
                Created = manifest.Created,
                Modified = manifest.Modified,
                EntryPoint = manifest.EntryPoint,
                Mode = manifest.Mode,
                Files = manifest.Files,
            },
            new ManifestEditableMetadata
            {
                Title = manifest.Title,
                Author = manifest.Author,
                Description = manifest.Description,
                Keywords = manifest.Keywords,
                Language = manifest.Language,
                License = manifest.License,
                Version = manifest.Version,
                Cover = manifest.Cover,
            });

    /// <summary>
    /// Resolves the entry point Markdown file for the archive per Section 5.5. Returns null if there
    /// is none, including when manifest.json is unreadable or its <c>entryPoint</c> is invalid or
    /// missing (which never falls back to another file). <see cref="ResolveEntryPointStrict(string)"/> says why.
    /// </summary>
    public static string? ResolveEntryPoint(string archivePath)
    {
        try
        {
            return ResolveEntryPointStrict(archivePath);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <inheritdoc cref="ResolveEntryPoint(string)"/>
    public string? ResolveEntryPoint()
    {
        try
        {
            return ResolveEntryPointStrict();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves the entry point per §5.5, throwing <c>ERR_ENTRYPOINT_INVALID</c>,
    /// <c>ERR_ENTRYPOINT_MISSING</c>, <c>ERR_ENTRYPOINT_UNRESOLVED</c> or a manifest error when there is
    /// none. See <see cref="MdzSpec.ResolveEntryPoint"/>.
    /// </summary>
    public static string ResolveEntryPointStrict(string archivePath)
    {
        using var archive = Open(archivePath);
        return archive.ResolveEntryPointStrict();
    }

    /// <inheritdoc cref="ResolveEntryPointStrict(string)"/>
    public string ResolveEntryPointStrict()
    {
        var manifest = ReadManifestNode(Zip, requireValid: true);
        if (manifest is not null)
            MdzSpec.CheckManifest(manifest);
        return MdzSpec.ResolveEntryPoint(FileEntries(Zip).Select(EntryPath), manifest);
    }

    /// <summary>
    /// Resolves the archive interpretation mode from the manifest, defaulting to document mode.
    /// </summary>
    public static string ResolveMode(string archivePath)
    {
        var manifest = ReadManifest(archivePath);
        return manifest?.Mode ?? "document";
    }

    /// <inheritdoc cref="ResolveMode(string)"/>
    public string ResolveMode() => ReadManifest()?.Mode ?? "document";

    /// <summary>
    /// Resolves a Markdown link written in <paramref name="document"/> (§9.3–9.6). Without a
    /// <paramref name="host"/>, only links inside this archive resolve; links that leave it are
    /// <c>unresolved</c> with reason <c>no-host-location</c>.
    /// </summary>
    /// <param name="archivePath">The archive file.</param>
    /// <param name="document">Archive path of the document containing the link.</param>
    /// <param name="link">The link destination as written.</param>
    /// <param name="host">Optional host model; this archive is then addressed as host path <paramref name="archiveHostPath"/>.</param>
    /// <param name="archiveHostPath">This archive's host path (default <c>archive.mdz</c>).</param>
    /// <param name="use"><c>navigate</c> or <c>embed</c>.</param>
    public static MdzLinkTarget ResolveLink(
        string archivePath,
        string document,
        string link,
        IMdzLinkHost? host = null,
        string archiveHostPath = "archive.mdz",
        string use = "navigate") =>
        MdzLinks.ResolveLink(
            new MdzArchiveLinkSource(archiveHostPath, document),
            link,
            host ?? new SingleArchiveLinkHost(List(archivePath)),
            use);

    /// <inheritdoc cref="ResolveLink(string, string, string, IMdzLinkHost?, string, string)"/>
    public MdzLinkTarget ResolveLink(
        string document,
        string link,
        IMdzLinkHost? host = null,
        string archiveHostPath = "archive.mdz",
        string use = "navigate") =>
        MdzLinks.ResolveLink(
            new MdzArchiveLinkSource(archiveHostPath, document),
            link,
            host ?? new SingleArchiveLinkHost(List()),
            use);

    private sealed class SingleArchiveLinkHost(IReadOnlyList<string> paths) : IMdzLinkHost
    {
        public string? Kind(string path) => null;
        public string? FindEntry(string archive, string entry) => MdzSpec.FindPath(paths, entry);
        public string? EntryPoint(string archive) => null;
        public bool HostLocation => false;
    }

    /// <summary>
    /// Reads an entry's text, decoded as UTF-8 (§7.1). A leading BOM is dropped.
    /// </summary>
    /// <exception cref="InvalidDataException">The entry's bytes are not valid UTF-8. The text is
    /// never returned with replacement characters in place of bad bytes; read it with
    /// <see cref="ReadBytes(string, string)"/> to decode it some other way.</exception>
    public static string ReadText(string archivePath, string archiveEntryPath)
    {
        using var archive = Open(archivePath);
        return archive.ReadText(archiveEntryPath);
    }

    /// <inheritdoc cref="ReadText(string, string)"/>
    public string ReadText(string archiveEntryPath) =>
        ReadEntryText(GetFileEntryOrThrow(Zip, archiveEntryPath));

    /// <summary>
    /// Reads raw bytes from an archive entry.
    /// </summary>
    public static byte[] ReadBytes(string archivePath, string archiveEntryPath)
    {
        using var archive = Open(archivePath);
        return archive.ReadBytes(archiveEntryPath);
    }

    /// <inheritdoc cref="ReadBytes(string, string)"/>
    public byte[] ReadBytes(string archiveEntryPath) =>
        ReadEntryBytes(GetFileEntryOrThrow(Zip, archiveEntryPath));

    /// <summary>
    /// Reads entry content as raw base64 with no data URI prefix.
    /// </summary>
    public static string ReadBase64(string archivePath, string archiveEntryPath) =>
        Convert.ToBase64String(ReadBytes(archivePath, archiveEntryPath));

    /// <inheritdoc cref="ReadBase64(string, string)"/>
    public string ReadBase64(string archiveEntryPath) =>
        Convert.ToBase64String(ReadBytes(archiveEntryPath));

    /// <summary>
    /// Reads entry content and returns a data URI string.
    /// </summary>
    public static string ReadDataUri(
        string archivePath,
        string archiveEntryPath,
        string? fallbackMime = null)
    {
        using var archive = Open(archivePath);
        return archive.ReadDataUri(archiveEntryPath, fallbackMime);
    }

    /// <inheritdoc cref="ReadDataUri(string, string, string?)"/>
    public string ReadDataUri(string archiveEntryPath, string? fallbackMime = null)
    {
        var normalisedPath = NormaliseArchivePath(archiveEntryPath);
        var extension = Path.GetExtension(normalisedPath).TrimStart('.').ToLowerInvariant();
        var mime = ImageMimeTypes.TryGetValue(extension, out var imageMime)
            ? imageMime
            : string.IsNullOrWhiteSpace(fallbackMime)
                ? "application/octet-stream"
                : fallbackMime.Trim();
        return $"data:{mime};base64,{ReadBase64(normalisedPath)}";
    }

    // -------------------------------------------------------------------------
    // Assets
    // -------------------------------------------------------------------------

    /// <summary>
    /// Infers a MIME type from an archive path.
    /// </summary>
    public static string InferMimeType(string path, string fallbackMime = "application/octet-stream")
    {
        var extension = Path.GetExtension(NormaliseArchivePath(path)).TrimStart('.').ToLowerInvariant();
        return KnownMimeTypes.TryGetValue(extension, out var mimeType) ? mimeType : fallbackMime;
    }

    /// <summary>
    /// Classifies an archive asset as image, audio, video, font, data, or other.
    /// </summary>
    public static string ClassifyAssetKind(string path, string? mimeType = null)
    {
        mimeType ??= InferMimeType(path);
        if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return "image";
        if (mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return "audio";
        if (mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return "video";
        if (mimeType.StartsWith("font/", StringComparison.OrdinalIgnoreCase)) return "font";
        return IsDataMimeType(mimeType) ? "data" : "other";
    }

    /// <summary>
    /// Returns true when common browser surfaces can preview this asset.
    /// </summary>
    public static bool IsPreviewableAsset(string path, string? mimeType = null)
    {
        mimeType ??= InferMimeType(path);
        return mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || IsDataMimeType(mimeType);
    }

    /// <summary>
    /// Finds image-like archive assets not referenced by scanned Markdown or manifest cover metadata.
    /// </summary>
    public static MdzOrphanedAssetsResult FindOrphanedAssets(
        string archivePath,
        MdzOrphanedAssetsOptions? options = null)
    {
        using var archive = Open(archivePath);
        return archive.FindOrphanedAssets(options);
    }

    /// <inheritdoc cref="FindOrphanedAssets(string, MdzOrphanedAssetsOptions?)"/>
    public MdzOrphanedAssetsResult FindOrphanedAssets(MdzOrphanedAssetsOptions? options = null)
    {
        options ??= new MdzOrphanedAssetsOptions();
        var allEntries = ListDetailed();
        var assetPaths = allEntries
            .Where(entry => !entry.IsDirectory && entry.IsImage)
            .Select(entry => entry.Path)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var assetPathSet = assetPaths.ToHashSet(MdzSpec.PathComparer);

        var scannedMarkdownPaths = options.ScanMode == "all-markdown"
            ? allEntries.Where(entry => entry.IsMarkdown).Select(entry => entry.Path).ToList()
            : [NormaliseArchivePath(options.EntryPoint ?? ResolveEntryPoint() ?? string.Empty)];
        scannedMarkdownPaths = scannedMarkdownPaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();

        var referencedAssets = new HashSet<string>(MdzSpec.PathComparer);
        var unresolvedReferences = new List<MdzOrphanedAssetReferenceIssue>();

        foreach (var markdownPath in scannedMarkdownPaths)
        {
            var markdown = ReadText(markdownPath);
            foreach (var reference in ExtractMarkdownImageReferences(markdown))
            {
                if (HasUriScheme(reference))
                {
                    unresolvedReferences.Add(new MdzOrphanedAssetReferenceIssue(markdownPath, reference, "unsupported-scheme"));
                    continue;
                }

                string resolved;
                try
                {
                    resolved = ResolveArchiveRelativePath(markdownPath, reference);
                }
                catch (InvalidOperationException)
                {
                    unresolvedReferences.Add(new MdzOrphanedAssetReferenceIssue(markdownPath, reference, "invalid-path"));
                    continue;
                }

                var entry = FindEntry(resolved);
                if (entry is null || entry.IsDirectory)
                {
                    unresolvedReferences.Add(new MdzOrphanedAssetReferenceIssue(markdownPath, reference, "not-found"));
                    continue;
                }

                if (!IsImagePath(resolved) || !assetPathSet.Contains(resolved))
                {
                    unresolvedReferences.Add(new MdzOrphanedAssetReferenceIssue(markdownPath, reference, "not-asset"));
                    continue;
                }

                referencedAssets.Add(ResolvePathCase(assetPaths, resolved));
            }
        }

        var manifest = ReadManifest();
        if (!string.IsNullOrWhiteSpace(manifest?.Cover))
        {
            var cover = NormaliseArchivePath(manifest.Cover.StartsWith("./", StringComparison.Ordinal) ? manifest.Cover[2..] : manifest.Cover);
            if (assetPathSet.Contains(cover))
                referencedAssets.Add(ResolvePathCase(assetPaths, cover));
        }

        var referencedAssetPaths = referencedAssets.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        var orphanedAssetPaths = assetPaths
            .Where(path => !referencedAssets.Contains(path))
            .ToList();

        return new MdzOrphanedAssetsResult(
            scannedMarkdownPaths,
            assetPaths,
            referencedAssetPaths,
            orphanedAssetPaths,
            unresolvedReferences);
    }

    // -------------------------------------------------------------------------
    // Workspace
    // -------------------------------------------------------------------------

    /// <summary>
    /// Opens an archive as a normalized workspace model.
    /// </summary>
    /// <exception cref="InvalidDataException">A Markdown document is not valid UTF-8 (see <see cref="ReadText(string, string)"/>).</exception>
    public static MdzWorkspace OpenWorkspace(string archivePath, MdzOpenWorkspaceOptions? options = null)
    {
        using var archive = Open(archivePath);
        return archive.OpenWorkspace(options);
    }

    /// <inheritdoc cref="OpenWorkspace(string, MdzOpenWorkspaceOptions?)"/>
    public MdzWorkspace OpenWorkspace(MdzOpenWorkspaceOptions? options = null)
    {
        options ??= new MdzOpenWorkspaceOptions();
        // Without the image check, which would read every document; the workspace stays lazy.
        var validation = Validate(new MdzValidateOptions { CheckImages = false });
        var manifest = ReadManifest();
        var mode = ResolveMode();
        var entryPoint = ResolveEntryPoint();
        var entries = ListDetailed();

        var documents = entries
            .Where(entry => entry.IsMarkdown)
            .Select(entry => new MdzWorkspaceDocument(
                entry.Path,
                GetDocumentTitle(entry.Path, manifest),
                ReadText(entry.Path),
                entryPoint is not null && MdzSpec.SamePath(entry.Path, entryPoint)))
            .ToList();

        var assets = entries
            .Where(entry => !entry.IsMarkdown
                && !entry.IsDirectory
                && entry.Path != ManifestFileName)
            .Select(entry =>
            {
                var mimeType = InferMimeType(entry.Path);
                return new MdzWorkspaceAsset(
                    entry.Path,
                    Path.GetFileName(entry.Path),
                    entry.Size,
                    mimeType,
                    ClassifyAssetKind(entry.Path, mimeType),
                    IsPreviewableAsset(entry.Path, mimeType),
                    ReadBytes(entry.Path));
            })
            .ToList();

        var orphanedAssets = options.IncludeOrphanedAssetAnalysis
            ? FindOrphanedAssets(new MdzOrphanedAssetsOptions { ScanMode = options.OrphanedAssetScanMode })
            : null;

        return new MdzWorkspace(
            manifest?.Title,
            mode,
            manifest,
            entryPoint,
            documents,
            assets,
            validation,
            orphanedAssets);
    }

    /// <summary>
    /// Creates a workspace asset from a local file.
    /// </summary>
    public static MdzWorkspaceAsset CreateWorkspaceAssetFromFile(string localFilePath, string? targetPath = null)
    {
        if (!File.Exists(localFilePath))
            throw new FileNotFoundException($"Source file '{localFilePath}' does not exist.", localFilePath);

        var path = NormaliseArchivePath(targetPath ?? Path.GetFileName(localFilePath));
        var pathError = PathValidator.Validate(path);
        if (pathError is not null)
            throw new InvalidOperationException($"ERR_PATH_INVALID: {pathError}");

        var bytes = File.ReadAllBytes(localFilePath);
        var mimeType = InferMimeType(path);
        return new MdzWorkspaceAsset(
            path,
            Path.GetFileName(path),
            bytes.LongLength,
            mimeType,
            ClassifyAssetKind(path, mimeType),
            IsPreviewableAsset(path, mimeType),
            bytes);
    }

    /// <summary>
    /// Exports a workspace asset to a local file path.
    /// </summary>
    public static void ExportWorkspaceAsset(MdzWorkspaceAsset asset, string outputPath)
    {
        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDirectory))
            Directory.CreateDirectory(outputDirectory);

        File.WriteAllBytes(outputPath, asset.Bytes);
    }

    /// <summary>
    /// Builds an archive from a normalized workspace model.
    /// </summary>
    public static MdzPackBuildResult BuildWorkspace(
        string outputPath,
        MdzWorkspace workspace,
        MdzBuildWorkspaceOptions? options = null)
    {
        options ??= new MdzBuildWorkspaceOptions();
        var entryPoint = options.EntryPoint
            ?? workspace.EntryPoint
            ?? workspace.Documents.FirstOrDefault(document => document.IsEntryPoint)?.Path
            ?? workspace.Documents.FirstOrDefault()?.Path;
        var mode = options.Mode ?? workspace.Mode;
        var title = options.Title ?? workspace.Title ?? workspace.Manifest?.Title;
        var metadata = options.Metadata ?? new ManifestEditableMetadata();
        metadata.Title ??= title;
        metadata.Mode ??= mode;
        metadata.EntryPoint ??= entryPoint;
        var manifest = UpdateManifest(workspace.Manifest, metadata);

        var tempDirectory = Path.Combine(Path.GetTempPath(), $"mdzip-core-workspace-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var files = new List<MdzPackInputFile>();
            foreach (var document in workspace.Documents)
            {
                var tempPath = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.md");
                File.WriteAllText(tempPath, document.Text, Encoding.UTF8);
                files.Add(new MdzPackInputFile(document.Path, tempPath));
            }

            foreach (var asset in workspace.Assets)
            {
                var tempPath = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.bin");
                File.WriteAllBytes(tempPath, asset.Bytes);
                files.Add(new MdzPackInputFile(asset.Path, tempPath));
            }

            var manifestPath = Path.Combine(tempDirectory, "manifest.json");
            File.WriteAllText(manifestPath, SerializeManifest(manifest), Encoding.UTF8);
            files.Add(new MdzPackInputFile(ManifestFileName, manifestPath));

            return BuildArchive(
                outputPath,
                files,
                options.RootName ?? title ?? "MDZip Workspace",
                new MdzPackOptions
                {
                    CreateIndex = false,
                    MapFiles = false,
                    Filters = ["**/*", "*"],
                });
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Validate
    // -------------------------------------------------------------------------

    /// <summary>
    /// Converts validation details into a compact status string: valid, warning, or error.
    /// </summary>
    public static string GetValidationStatus(ValidationResult result)
    {
        if (!result.IsValid || result.Errors.Count > 0)
            return "error";

        return result.Warnings.Count > 0 ? "warning" : "valid";
    }

    /// <summary>
    /// Validates raw manifest.json text without requiring an archive (§6.4). Errors: unreadable JSON,
    /// a non-object, and invalid critical fields. Warnings: ignored descriptive fields, duplicate
    /// members, and a missing or older-major <c>spec.version</c>.
    /// </summary>
    public static ValidationResult ValidateManifest(string manifestJson)
    {
        JsonObject manifest;
        IReadOnlyList<string> duplicates;
        try
        {
            (manifest, duplicates) = MdzSpec.ParseManifest(manifestJson);
        }
        catch (InvalidOperationException ex)
        {
            return new ValidationResult { IsValid = false, Errors = [ex.Message], Warnings = [] };
        }

        var errors = new List<string>();
        var warnings = new List<string>();
        CheckManifestInto(manifest, duplicates, errors, warnings);
        return new ValidationResult { IsValid = errors.Count == 0, Errors = errors, Warnings = warnings };
    }

    /// <summary>
    /// Validates a manifest object without requiring an archive (see <see cref="ValidateManifest(string)"/>).
    /// </summary>
    public static ValidationResult ValidateManifest(Manifest? manifest)
    {
        if (manifest is null)
        {
            return new ValidationResult
            {
                IsValid = false,
                Errors = ["ERR_MANIFEST_INVALID: manifest is null."],
                Warnings = [],
            };
        }

        return ValidateManifest(SerializeManifest(manifest));
    }

    /// <summary>
    /// Validates a .mdz archive against the specification.
    /// </summary>
    /// <remarks>
    /// Errors: an unreadable or encrypted ZIP, unsupported compression, duplicate or conflicting entry
    /// names (§4, §5.4), invalid entry paths, an unreadable manifest or invalid critical field (§6.4), and
    /// an entry point that can't be resolved (§5.5). Warnings: symbolic link entries, which are skipped
    /// (§13.1); ignored descriptive manifest fields and duplicate members; a missing <c>cover</c>;
    /// missing version metadata; and, unless <see cref="MdzValidateOptions.CheckImages"/> is false,
    /// each image a Markdown document uses that isn't in the archive.
    /// </remarks>
    public static ValidationResult Validate(string archivePath) => Validate(archivePath, null);

    /// <inheritdoc cref="Validate(string)"/>
    /// <param name="archivePath">The archive file.</param>
    /// <param name="options">Validation controls; <see langword="null"/> for the defaults.</param>
    public static ValidationResult Validate(string archivePath, MdzValidateOptions? options)
    {
        MdzArchive archive;
        try
        {
            archive = Open(archivePath);
        }
        catch (InvalidOperationException ex)
        {
            return new ValidationResult { IsValid = false, Errors = [ex.Message], Warnings = [] };
        }

        using (archive)
            return archive.Validate(options);
    }

    /// <inheritdoc cref="Validate(string)"/>
    /// <remarks>
    /// The container checks (an unreadable or encrypted ZIP, unsupported compression, duplicate or
    /// conflicting names) run when the archive is opened, which throws for them; this reports the rest.
    /// </remarks>
    /// <param name="options">Validation controls; <see langword="null"/> for the defaults.</param>
    public ValidationResult Validate(MdzValidateOptions? options = null)
    {
        options ??= new MdzValidateOptions();
        var errors = new List<string>();
        var warnings = new List<string>();
        var archive = Zip;

        foreach (var entry in FileEntries(archive))
        {
            var problem = MdzSpec.PathProblem(EntryPath(entry));
            if (problem is not null)
                errors.Add($"ERR_PATH_INVALID: {problem.Message}");
        }

        foreach (var entry in archive.Entries.Where(IsSymlink))
            warnings.Add($"ERR_PATH_INVALID: symbolic link '{EntryPath(entry)}' is ignored and never followed (§4, §13.1).");

        JsonObject? manifest = null;
        var manifestEntry = FindEntry(archive, ManifestFileName);
        if (manifestEntry is not null)
        {
            IReadOnlyList<string> duplicates;
            try
            {
                (manifest, duplicates) = MdzSpec.ParseManifest(ManifestText(ReadEntryBytes(manifestEntry)));
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(ex.Message);
                return new ValidationResult { IsValid = false, Errors = errors, Warnings = warnings };
            }

            if (!CheckManifestInto(manifest, duplicates, errors, warnings))
                return new ValidationResult { IsValid = false, Errors = errors, Warnings = warnings };

            if (manifest["cover"] is JsonValue cover && cover.TryGetValue<string>(out var coverPath)
                && MdzSpec.CoverProblem(cover) is null)
            {
                var found = FindEntry(archive, coverPath.StartsWith("./", StringComparison.Ordinal) ? coverPath[2..] : coverPath);
                if (found is null || IsDirectoryEntry(found))
                    warnings.Add($"manifest 'cover' references '{coverPath}' which does not exist in the archive.");
            }
        }
        else
        {
            warnings.Add("No manifest.json present. Version metadata is unavailable.");
        }

        try
        {
            MdzSpec.ResolveEntryPoint(FileEntries(archive).Select(EntryPath), manifest);
        }
        catch (InvalidOperationException ex)
        {
            var message = ex.Message;
            // A lookup that fails only because of case gets a suggestion, never a silent match (§5.4.1).
            if (MdzSpec.ErrorCode(ex) == "ERR_ENTRYPOINT_MISSING"
                && manifest?["entryPoint"] is JsonValue declared
                && declared.TryGetValue<string>(out var wanted))
            {
                wanted = wanted.StartsWith("./", StringComparison.Ordinal) ? wanted[2..] : wanted;
                var near = FileEntries(archive).Select(EntryPath).FirstOrDefault(p =>
                    MdzSpec.Nfc(p).Equals(MdzSpec.Nfc(wanted), StringComparison.OrdinalIgnoreCase));
                if (near is not null)
                    message += $" (did you mean \"{near}\"? Paths are case-sensitive.)";
            }
            errors.Add(message);
        }

        if (options.CheckImages)
            warnings.AddRange(MissingImageWarnings(archive));

        return new ValidationResult
        {
            IsValid = errors.Count == 0,
            Errors = errors,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Images a Markdown document uses (<c>![](…)</c> and <c>&lt;img src&gt;</c>) that aren't in the
    /// archive (mdzip-core#4). A warning, not an error: the spec doesn't make a broken image
    /// non-conforming, but it's the most common producer mistake. Web and <c>data:</c> images, and
    /// paths that leave the archive, are not checked. Same text as core-js's validate().
    /// </summary>
    private static List<string> MissingImageWarnings(ZipArchive archive)
    {
        var warnings = new List<string>();
        var paths = FileEntries(archive).Select(EntryPath).ToList();
        var host = new SingleArchiveLinkHost(paths);

        foreach (var entry in FileEntries(archive)
                     .Where(e => IsMarkdownPath(EntryPath(e)))
                     .OrderBy(EntryPath, StringComparer.Ordinal))
        {
            var document = EntryPath(entry);
            string markdown;
            try
            {
                markdown = ReadEntryText(entry);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException)
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reference in FindReferences(markdown).Where(r => r.IsImage))
            {
                var target = reference.Target;
                if (!seen.Add(target))
                    continue;

                var resolved = MdzLinks.ResolveLink(new MdzArchiveLinkSource("archive.mdz", document), target, host, use: "embed");
                if (resolved.Kind != "unresolved" || resolved.Reason != "not-found")
                    continue;

                var message = $"{document} uses image \"{target}\", which is not in the archive.";
                try
                {
                    var wanted = MdzSpec.Nfc(ResolveArchiveRelativePath(document, target));
                    var near = paths.FirstOrDefault(path =>
                        MdzSpec.Nfc(path).Equals(wanted, StringComparison.OrdinalIgnoreCase)
                        && !MdzSpec.SamePath(path, wanted));
                    if (near is not null)
                        message += $" (Did you mean \"{near}\"? Paths are case-sensitive.)";
                }
                catch (InvalidOperationException)
                {
                    // Not a path inside the archive: no suggestion.
                }
                warnings.Add(message);
            }
        }

        return warnings;
    }

    /// <summary>
    /// Adds the §6.4 findings for a parsed manifest. Returns false when a critical field is invalid.
    /// </summary>
    private static bool CheckManifestInto(
        JsonObject manifest,
        IReadOnlyList<string> duplicates,
        List<string> errors,
        List<string> warnings)
    {
        IReadOnlyList<string> ignored;
        try
        {
            ignored = MdzSpec.CheckManifest(manifest);
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(ex.Message);
            return false;
        }

        foreach (var field in ignored)
            warnings.Add($"manifest '{field}' has an invalid type or value and is ignored (§6.4).");
        if (duplicates.Count > 0)
            warnings.Add($"manifest.json repeats {string.Join(", ", duplicates.Select(d => $"'{d}'"))}; the last of each is used (§6.4).");

        var version = manifest["spec"]?["version"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(version))
        {
            warnings.Add("manifest 'spec.version' is missing; version metadata is unavailable.");
        }
        else if (int.Parse(version.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture) < MdzSpec.SupportedMajorVersion)
        {
            warnings.Add($"manifest 'spec.version' major version {version.Split('.')[0]} is older than supported major {MdzSpec.SupportedMajorVersion}.");
        }

        return true;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string NormaliseArchivePath(string path) =>
        (path ?? string.Empty).Replace('\\', '/').TrimStart('/');

    private static IReadOnlyList<string> SortArchivePaths(IEnumerable<string> paths) =>
        paths
            .Select(NormaliseArchivePath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string EntryPath(ZipArchiveEntry entry) => entry.FullName.Replace('\\', '/');

    /// <summary>True for a symbolic link entry: Unix file type <c>S_IFLNK</c> in the external attributes (§4).</summary>
    private static bool IsSymlink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    /// <summary>File entries: no directory entries and no symbolic links (§13.1).</summary>
    private static IEnumerable<ZipArchiveEntry> FileEntries(ZipArchive archive) =>
        archive.Entries.Where(e => !IsDirectoryEntry(e) && !IsSymlink(e));

    // Built-in resource limits against ZIP bombs (§13.1, core contract R7). Fixed defaults, no looser
    // than the reference limits of the spec's T-018 fixtures (resource-limit-cases.json).

    /// <summary>Most entries an archive may have.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>Largest uncompressed size of one entry, in bytes (1 GiB).</summary>
    public const long MaxEntryUncompressedBytes = 1L << 30;

    /// <summary>Largest total uncompressed size of all entries, in bytes (4 GiB).</summary>
    public const long MaxTotalUncompressedBytes = 4L << 30;

    /// <summary>Highest uncompressed-to-compressed ratio of an entry larger than 1 MiB.</summary>
    public const double MaxCompressionRatio = 1000;

    private const long CompressionRatioAppliesAboveBytes = 1L << 20;

    /// <summary>
    /// Rejects an archive whose declared sizes exceed the built-in limits (<c>ERR_LIMIT_EXCEEDED</c>),
    /// before anything is decompressed. Actual sizes are checked again while reading
    /// (<see cref="CopyEntryData"/>), since declared sizes can lie.
    /// </summary>
    private static void CheckResourceLimits(ZipArchive archive)
    {
        var entries = archive.Entries;
        if (entries.Count > MaxEntries)
            throw MdzSpec.Error("ERR_LIMIT_EXCEEDED", $"The archive has {entries.Count} entries (limit {MaxEntries}).");

        long total = 0;
        foreach (var entry in entries)
        {
            if (IsDirectoryEntry(entry))
                continue;
            var size = entry.Length;
            if (size > MaxEntryUncompressedBytes)
                throw MdzSpec.Error("ERR_LIMIT_EXCEEDED", $"'{EntryPath(entry)}' is {size} bytes (limit {MaxEntryUncompressedBytes}).");
            if (size > CompressionRatioAppliesAboveBytes && entry.CompressedLength > 0
                && (double)size / entry.CompressedLength > MaxCompressionRatio)
                throw MdzSpec.Error("ERR_LIMIT_EXCEEDED",
                    $"'{EntryPath(entry)}' has compression ratio {(double)size / entry.CompressedLength:F0}:1 (limit {MaxCompressionRatio:F0}:1).");
            total += size;
            if (total > MaxTotalUncompressedBytes)
                throw MdzSpec.Error("ERR_LIMIT_EXCEEDED", $"The archive's total uncompressed size exceeds {MaxTotalUncompressedBytes} bytes.");
        }
    }

    /// <summary>
    /// Copies an entry's data to <paramref name="destination"/>, reading no further than its declared
    /// size. Data that runs past that size is <c>ERR_LIMIT_EXCEEDED</c>; data that is shorter, fails its
    /// CRC-32 or won't decompress is <c>ERR_ZIP_INVALID</c>. Never returns corrupt data as success.
    /// </summary>
    private static void CopyEntryData(ZipArchiveEntry entry, Stream destination)
    {
        var expected = entry.Length;
        var buffer = new byte[81920];
        long read = 0;
        var crc = Crc32.Start;
        try
        {
            using var stream = entry.Open();
            int n;
            while ((n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, expected - read + 1))) > 0)
            {
                read += n;
                if (read > expected)
                    throw MdzSpec.Error("ERR_LIMIT_EXCEEDED", $"'{EntryPath(entry)}' decompresses to more than its declared size.");
                crc = Crc32.Update(crc, buffer, n);
                destination.Write(buffer, 0, n);
            }
        }
        catch (InvalidDataException ex)
        {
            throw MdzSpec.Error("ERR_ZIP_INVALID", $"'{EntryPath(entry)}' is corrupt ({ex.Message}).");
        }

        if (read != expected || Crc32.Finish(crc) != entry.Crc32)
            throw MdzSpec.Error("ERR_ZIP_INVALID", $"'{EntryPath(entry)}' is corrupt: its data doesn't match its declared size or checksum.");
    }

    /// <summary>An entry's bytes, checked as <see cref="CopyEntryData"/> describes.</summary>
    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var memory = new MemoryStream((int)Math.Min(entry.Length, MaxEntryUncompressedBytes));
        CopyEntryData(entry, memory);
        return memory.ToArray();
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// manifest.json's text. Bytes that aren't valid UTF-8 make the manifest invalid
    /// (<c>ERR_MANIFEST_INVALID</c>, §6.4), never replacement characters. A BOM is left for
    /// <see cref="MdzSpec.ParseManifest"/> to strip.
    /// </summary>
    private static string ManifestText(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw MdzSpec.Error("ERR_MANIFEST_INVALID", "manifest.json is not valid UTF-8 (§6.4).");
        }
    }

    /// <summary>
    /// An entry's UTF-8 text (a leading BOM is dropped), checked as <see cref="CopyEntryData"/>
    /// describes. Bytes that aren't valid UTF-8 throw <see cref="InvalidDataException"/>.
    /// </summary>
    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        var bytes = ReadEntryBytes(entry);
        var start = bytes.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        try
        {
            return StrictUtf8.GetString(bytes, start, bytes.Length - start);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException($"'{EntryPath(entry)}' is not valid UTF-8 (§7.1).");
        }
    }

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>CRC-32 (ISO-HDLC, as ZIP uses), so reads can be verified without another package.</summary>
    private static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        public const uint Start = 0xFFFFFFFF;

        public static uint Update(uint crc, byte[] data, int count)
        {
            for (var i = 0; i < count; i++)
                crc = Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        public static uint Finish(uint crc) => crc ^ 0xFFFFFFFF;

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i;
                for (var k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
            return table;
        }
    }

    /// <summary>
    /// Opens an archive for reading after the container checks every reader applies: encrypted entries
    /// (<c>ERR_ZIP_ENCRYPTED</c>), compression methods other than 0 and 8 or an unreadable ZIP
    /// (<c>ERR_ZIP_INVALID</c>, §4), and NFC-duplicate or conflicting entry names
    /// (<c>ERR_DUPLICATE_PATH</c>, <c>ERR_PATH_CONFLICT</c>, §5.4, §13.1).
    /// </summary>
    private static ZipArchive OpenChecked(string archivePath)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException($"Archive '{archivePath}' does not exist.", archivePath);

        return OpenChecked(File.OpenRead(archivePath), leaveOpen: false);
    }

    /// <summary>
    /// <see cref="OpenChecked(string)"/> over a seekable stream. Unless <paramref name="leaveOpen"/>,
    /// the stream is disposed with the archive, or at once if the checks fail.
    /// </summary>
    private static ZipArchive OpenChecked(Stream stream, bool leaveOpen)
    {
        try
        {
            try
            {
                ScanCentralDirectory(stream);
                stream.Position = 0;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ArgumentException)
            {
                throw MdzSpec.Error("ERR_ZIP_INVALID", "The file is not a valid ZIP archive.");
            }

            try
            {
                return CheckOpened(new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen));
            }
            catch (InvalidDataException ex)
            {
                throw MdzSpec.Error("ERR_ZIP_INVALID", $"The file is not a valid ZIP archive ({ex.Message}).");
            }
        }
        catch when (!leaveOpen)
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>The entry-name and resource-limit checks of <see cref="OpenChecked(string)"/>; disposes the archive if they fail.</summary>
    private static ZipArchive CheckOpened(ZipArchive archive)
    {

        var problem = MdzSpec.EntrySetProblem(archive.Entries.Select(EntryPath));
        if (problem is not null)
        {
            archive.Dispose();
            throw problem.ToException();
        }

        try
        {
            CheckResourceLimits(archive);
        }
        catch
        {
            archive.Dispose();
            throw;
        }

        return archive;
    }

    private static ArchiveEntry ToArchiveEntry(ZipArchiveEntry entry)
    {
        var isDirectory = IsDirectoryEntry(entry);
        return new ArchiveEntry(
            EntryPath(entry),
            isDirectory ? 0 : entry.Length,
            isDirectory ? 0 : entry.CompressedLength,
            entry.LastWriteTime.UtcDateTime,
            isDirectory,
            !isDirectory && IsMarkdownPath(entry.FullName),
            !isDirectory && IsImagePath(entry.FullName));
    }

    /// <summary>Finds an entry case-sensitively after NFC (§5.4.1). Symbolic links are never returned.</summary>
    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        var normalised = MdzSpec.Nfc(NormaliseArchivePath(path));
        return archive.Entries.FirstOrDefault(e =>
            !IsSymlink(e) && string.Equals(MdzSpec.Nfc(EntryPath(e)), normalised, StringComparison.Ordinal));
    }

    private static ZipArchiveEntry? FindEntryWithDirectoryFallback(ZipArchive archive, string path)
    {
        var normalised = NormaliseArchivePath(path);
        var direct = FindEntry(archive, normalised);
        if (direct is not null)
            return direct;

        return normalised.EndsWith("/", StringComparison.Ordinal)
            ? FindEntry(archive, normalised.TrimEnd('/'))
            : FindEntry(archive, $"{normalised}/");
    }

    private static ZipArchiveEntry GetFileEntryOrThrow(ZipArchive archive, string path)
    {
        var normalised = NormaliseArchivePath(path);
        var entry = FindEntryWithDirectoryFallback(archive, normalised);
        if (entry is null)
            throw new FileNotFoundException($"Entry '{normalised}' was not found in archive.", normalised);

        if (IsDirectoryEntry(entry))
            throw new InvalidOperationException($"Entry '{normalised}' is a directory.");

        return entry;
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry) =>
        string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith("/", StringComparison.Ordinal);

    private static PathTreeNode EnsureTreeNode(
        List<PathTreeNode> siblings,
        string name,
        string path,
        bool isDirectory)
    {
        var existing = siblings.FirstOrDefault(node =>
            node.IsDirectory == isDirectory
            && MdzSpec.SamePath(node.Name, name));
        if (existing is not null)
            return existing;

        var node = new PathTreeNode(name, path, isDirectory, []);
        siblings.Add(node);
        return node;
    }

    private static void SortTreeNodes(List<PathTreeNode> nodes)
    {
        nodes.Sort((left, right) =>
        {
            if (left.IsDirectory != right.IsDirectory)
                return left.IsDirectory ? -1 : 1;

            return StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        });

        foreach (var node in nodes)
            SortTreeNodes(node.Children);
    }

    /// <summary>Files whose line endings a producer normalizes to LF when it writes them (§12.2).</summary>
    private static bool IsTextFile(string path) => IsMarkdownPath(path) || path == ManifestFileName;

    private static string NormaliseLf(string content) =>
        content.Replace("\r\n", "\n").Replace("\r", "\n");

    private static bool IsDataMimeType(string mimeType) =>
        mimeType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
        || mimeType.Equals("text/csv", StringComparison.OrdinalIgnoreCase)
        || mimeType.Equals("text/plain", StringComparison.OrdinalIgnoreCase)
        || mimeType.Equals("text/css", StringComparison.OrdinalIgnoreCase)
        || mimeType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
        || mimeType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
        || mimeType.Equals("text/xml", StringComparison.OrdinalIgnoreCase);

    private static bool IsMarkdownPath(string path) => MdzSpec.IsMarkdownPath(path);

    private static bool IsImagePath(string path)
    {
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return extension is "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" or "ico"
            or "webm" or "mp4" or "mp3" or "wav" or "ogg";
    }

    // ASCII punctuation: the characters CommonMark lets a backslash escape.
    private const string MarkdownEscapable = @"[!-/:-@\[-`{-~]";

    // An inline destination and optional title: (destination "title").
    // The destination is either <...> (any characters but <, > and line breaks) or bare: no
    // spaces or control characters, with brackets either balanced, as in photo (1).png, or
    // backslash-escaped, as in photo \(1.png (CommonMark §6.3). The balancing group `depth`
    // counts open brackets; an unmatched ")" ends the destination.
    private const string InlineDestination =
        @"\(\s*"
        + @"(?:<(?<angle>(?:\\" + MarkdownEscapable + @"|[^<>\n\\]|\\)*)>"
        + @"|(?<bare>(?:\\" + MarkdownEscapable + @"|\\(?!" + MarkdownEscapable + @")|[^\s\p{Cc}()\\]|\((?<depth>)|\)(?<-depth>))+(?(depth)(?!))))"
        + @"(?:\s+(?:""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|\((?:\\.|[^()\\])*\)))?"
        + @"\s*\)";

    // Link text: anything but unescaped brackets, with one level of nested brackets, so that
    // [![badge](b.svg)](url) and [see [1]](url) are read whole.
    private const string LinkText = @"(?:\\.|[^\[\]\\]|\[(?:\\.|[^\[\]\\])*\])*";

    // A markdown image: ![alt](destination "optional title").
    private static readonly Regex MarkdownImagePattern = new(
        @"!\[[^\]]*\]" + InlineDestination,
        RegexOptions.CultureInvariant);

    // A markdown link: [text](destination "optional title"), not an image and not escaped.
    private static readonly Regex MarkdownLinkPattern = new(
        @"(?<![!\\])\[" + LinkText + @"\]" + InlineDestination,
        RegexOptions.CultureInvariant);

    private static readonly Regex MarkdownEscapePattern = new(
        @"\\(" + MarkdownEscapable + ")",
        RegexOptions.CultureInvariant);

    private static IReadOnlyList<string> ExtractMarkdownImageReferences(string markdown) =>
        FindReferences(markdown).Where(reference => reference.IsImage).Select(reference => reference.Target).ToList();

    private static readonly Regex HtmlImagePattern = new(
        @"<img\b[^>]*\ssrc\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<uq>[^\s""'>]+))[^>]*>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex HtmlLinkPattern = new(
        @"<a\b[^>]*\shref\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<uq>[^\s""'>]+))[^>]*>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Finds the images a Markdown document shows and the links it makes, in source order:
    /// Markdown images and links (<c>![alt](path "title")</c>, <c>[text](path)</c>), raw HTML
    /// <c>&lt;img src&gt;</c> and <c>&lt;a href&gt;</c> tags, and the link reference definitions
    /// that reference-style images and links use. <see cref="MdzReference.IsImage"/> tells the
    /// images from the links.
    /// </summary>
    /// <remarks>
    /// <para>Syntax in code (code spans, fenced and indented code) isn't counted, nor is Markdown
    /// syntax inside an HTML block, where it's raw text; an <c>&lt;img src&gt;</c> or
    /// <c>&lt;a href&gt;</c> inside an HTML block still is. Autolinks (<c>&lt;https://…&gt;</c>)
    /// and bare URLs aren't returned.</para>
    /// <para>Targets are returned as written, unresolved and with no filtering by scheme or
    /// existence: resolve each against the document's path, for example with
    /// <see cref="ResolveLink(string, string, string, IMdzLinkHost?, string, string)"/>
    /// (<c>use: "embed"</c> for images). Backslash escapes are removed from Markdown targets; HTML
    /// targets are returned as they appear in the attribute.</para>
    /// <para><see cref="MdzReference.TargetStart"/> and <see cref="MdzReference.TargetLength"/>
    /// locate the target as written in <paramref name="markdown"/> (UTF-16 offsets, inside any
    /// <c>&lt;...&gt;</c> or quotes), so a caller can rewrite a target in place. Replace from the
    /// last reference to the first so that earlier offsets stay valid.</para>
    /// <para>A reference-style image or link (<c>![alt][id]</c>, <c>[text][id]</c>, and the
    /// collapsed <c>[]</c> and shortcut forms) is returned as its link reference definition
    /// (<c>[id]: path "title"</c>), with <see cref="MdzReferenceKind.ReferenceDefinition"/> and the
    /// span of the definition's destination, once per definition however many images and links
    /// use it. <see cref="MdzReference.IsImage"/> is true when at least one image uses it.
    /// Rewriting that span changes everything that uses the label. A definition nothing uses isn't
    /// returned.</para>
    /// </remarks>
    /// <param name="markdown">The Markdown text of one document.</param>
    public static IReadOnlyList<MdzReference> FindReferences(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var masked = MarkdownCodeMask.Mask(markdown, RawInHtmlBlockPattern);
        var references = new List<MdzReference>();

        AddMarkdownTargets(MarkdownImagePattern, isImage: true);
        AddMarkdownTargets(MarkdownLinkPattern, isImage: false);

        // Raw HTML <img src> tags aren't part of the markdown image syntax above,
        // but authors use them for sizing/alignment control markdown can't express.
        AddHtmlTargets(HtmlImagePattern, isImage: true);
        AddHtmlTargets(HtmlLinkPattern, isImage: false);

        references.AddRange(FindUsedReferenceDefinitions(masked));

        references.Sort((a, b) => a.TargetStart.CompareTo(b.TargetStart));
        return references;

        void AddMarkdownTargets(Regex pattern, bool isImage)
        {
            foreach (Match match in pattern.Matches(masked))
            {
                var group = match.Groups["angle"].Success ? match.Groups["angle"] : match.Groups["bare"];
                var (start, length) = TrimSpan(masked, group.Index, group.Length);
                var target = MarkdownEscapePattern.Replace(masked.Substring(start, length), "$1");
                if (target.Length > 0)
                    references.Add(new MdzReference(MdzReferenceKind.Markdown, isImage, target, start, length));
            }
        }

        void AddHtmlTargets(Regex pattern, bool isImage)
        {
            foreach (Match match in pattern.Matches(masked))
            {
                var group = match.Groups["dq"].Success ? match.Groups["dq"]
                    : match.Groups["sq"].Success ? match.Groups["sq"]
                    : match.Groups["uq"];
                var (start, length) = TrimSpan(masked, group.Index, group.Length);
                if (length > 0)
                    references.Add(new MdzReference(MdzReferenceKind.Html, isImage, masked.Substring(start, length), start, length));
            }
        }
    }

    // A reference-style image: ![alt][label], ![alt][] (collapsed) or ![alt] (shortcut), not
    // followed by "(" (an inline image) or, for the shortcut form, by "[" (CommonMark §6.3, §4.7).
    private static readonly Regex ReferenceImagePattern = new(
        @"!\[(?<alt>(?:\\.|[^\]\\])*)\](?:\[(?<label>(?:\\.|[^\]\[\\])*)\]|(?![\[(]))",
        RegexOptions.CultureInvariant);

    // A reference-style link: [text][label], [text][] or [text], not an image, not escaped and not
    // the second half of [text][label]. A shortcut followed by "(" is an inline link, and by ":" a
    // definition.
    private static readonly Regex ReferenceLinkPattern = new(
        @"(?<![!\\\]])\[(?<text>" + LinkText + @")\](?:\[(?<label>(?:\\.|[^\]\[\\])*)\]|(?![\[(:]))",
        RegexOptions.CultureInvariant);

    // A link reference definition: [label]: destination "optional title", on its own lines, indented
    // at most three spaces. The destination may start on the next line, and so may the title.
    private static readonly Regex ReferenceDefinitionPattern = new(
        @"^ {0,3}\[(?<label>(?:\\.|[^\]\[\\])+)\]:[ \t]*(?:\r?\n[ \t]*)?"
        + @"(?:<(?<angle>(?:\\" + MarkdownEscapable + @"|[^<>\n\\]|\\)*)>"
        + @"|(?<bare>(?!<)(?:\\" + MarkdownEscapable + @"|\\(?!" + MarkdownEscapable + @")|[^\s\p{Cc}()\\]|\((?<depth>)|\)(?<-depth>))+(?(depth)(?!))))"
        + @"(?:(?:[ \t]+|[ \t]*\r?\n[ \t]*)(?:""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|\((?:\\.|[^()\\])*\)))?"
        + @"[ \t]*(?=\r?\n|\z)",
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    // Lines a reference definition may follow: blank (code is blanked by the mask), an ATX heading
    // or a thematic break. After a paragraph line it is paragraph text (CommonMark §4.7).
    private static readonly Regex DefinitionMayFollowPattern = new(
        @"^(?:[ \t]*|[ ]{0,3}#{1,6}(?:[ \t].*)?|[ ]{0,3}(?:(?:\*[ \t]*){3,}|(?:-[ \t]*){3,}|(?:_[ \t]*){3,}))\r?$",
        RegexOptions.CultureInvariant);

    // Markdown images, links and definitions inside an HTML block are raw HTML text.
    private static readonly Regex RawInHtmlBlockPattern = new(
        MarkdownImagePattern + "|" + MarkdownLinkPattern + "|" + ReferenceImagePattern + "|"
        + ReferenceLinkPattern + "|" + ReferenceDefinitionPattern,
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    /// <summary>
    /// The destinations of link reference definitions that a reference-style image or link uses,
    /// once per definition. The first definition of a label wins; footnote labels (<c>[^1]</c>)
    /// are skipped.
    /// </summary>
    private static IEnumerable<MdzReference> FindUsedReferenceDefinitions(string masked)
    {
        var definitions = new Dictionary<string, MdzReference>(StringComparer.Ordinal);
        var lastDefinitionEnd = -1;
        foreach (Match match in ReferenceDefinitionPattern.Matches(masked))
        {
            var lineStart = match.Index;
            if (lineStart > 0)
            {
                var previousEnd = lineStart - 1; // the '\n' ending the previous line
                var previousStart = masked.LastIndexOf('\n', Math.Max(previousEnd - 1, 0)) + 1;
                if (previousEnd > 0 && masked[previousEnd - 1] == '\r')
                    previousEnd--;
                var previous = previousStart <= previousEnd ? masked[previousStart..previousEnd] : string.Empty;
                var followsDefinition = lastDefinitionEnd >= 0 && previousStart <= lastDefinitionEnd && lastDefinitionEnd <= lineStart;
                if (!followsDefinition && !DefinitionMayFollowPattern.IsMatch(previous))
                    continue;
            }
            lastDefinitionEnd = match.Index + match.Length;

            var label = match.Groups["label"].Value;
            if (label.StartsWith('^'))
                continue;
            var key = NormaliseReferenceLabel(label);
            if (key.Length == 0 || definitions.ContainsKey(key))
                continue;

            var group = match.Groups["angle"].Success ? match.Groups["angle"] : match.Groups["bare"];
            var (start, length) = TrimSpan(masked, group.Index, group.Length);
            var target = MarkdownEscapePattern.Replace(masked.Substring(start, length), "$1");
            definitions[key] = new MdzReference(MdzReferenceKind.ReferenceDefinition, false, target, start, length);
        }

        if (definitions.Count == 0)
            yield break;

        // For each used label: whether an image uses it.
        var used = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (Match match in ReferenceImagePattern.Matches(masked))
            used[UsedLabel(match, "alt")] = true;
        foreach (Match match in ReferenceLinkPattern.Matches(masked))
            used.TryAdd(UsedLabel(match, "text"), false);

        foreach (var (key, isImage) in used)
        {
            if (definitions.TryGetValue(key, out var definition) && definition.Target.Length > 0)
                yield return definition with { IsImage = isImage };
        }

        static string UsedLabel(Match match, string textGroup) =>
            NormaliseReferenceLabel(match.Groups["label"].Success && match.Groups["label"].Value.Length > 0
                ? match.Groups["label"].Value
                : match.Groups[textGroup].Value);
    }

    // Labels match case-insensitively with runs of whitespace collapsed (CommonMark §4.7).
    private static string NormaliseReferenceLabel(string label) =>
        Regex.Replace(label.Trim(), @"\s+", " ").ToUpperInvariant().ToLowerInvariant();

    private static (int Start, int Length) TrimSpan(string text, int start, int length)
    {
        var end = start + length;
        while (start < end && char.IsWhiteSpace(text[start]))
            start++;
        while (end > start && char.IsWhiteSpace(text[end - 1]))
            end--;
        return (start, end - start);
    }

    private static bool HasUriScheme(string reference) =>
        Regex.IsMatch(reference, @"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant);

    private static string ResolveArchiveRelativePath(string basePath, string relative)
    {
        var target = relative.Trim();
        var queryIndex = target.IndexOf('?');
        if (queryIndex >= 0)
            target = target[..queryIndex];
        var hashIndex = target.IndexOf('#');
        if (hashIndex >= 0)
            target = target[..hashIndex];

        target = Uri.UnescapeDataString(target).Replace('\\', '/');
        if (target.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("Path must be relative.");

        var baseDirectory = string.Empty;
        var slash = NormaliseArchivePath(basePath).LastIndexOf('/');
        if (slash >= 0)
            baseDirectory = NormaliseArchivePath(basePath)[..(slash + 1)];

        var parts = (baseDirectory + target).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var output = new List<string>();
        foreach (var part in parts)
        {
            if (part == ".")
                continue;

            if (part == "..")
            {
                if (output.Count == 0)
                    throw new InvalidOperationException("Path escapes archive root.");
                output.RemoveAt(output.Count - 1);
                continue;
            }

            output.Add(part);
        }

        return string.Join('/', output);
    }

    private static string ResolvePathCase(IEnumerable<string> paths, string candidate) =>
        MdzSpec.FindPath(paths, candidate) ?? candidate;

    private static string GetDocumentTitle(string path, Manifest? manifest)
    {
        if (!string.IsNullOrWhiteSpace(manifest?.EntryPoint)
            && MdzSpec.SamePath(path, manifest.EntryPoint.StartsWith("./", StringComparison.Ordinal) ? manifest.EntryPoint[2..] : manifest.EntryPoint)
            && !string.IsNullOrWhiteSpace(manifest.Title))
        {
            return manifest.Title;
        }

        return Path.GetFileNameWithoutExtension(path)
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Trim();
    }

    /// <summary>
    /// Reads manifest.json as a JSON object (duplicate members: last wins), or null if absent. An
    /// unreadable manifest throws <c>ERR_MANIFEST_INVALID</c> when <paramref name="requireValid"/>, else
    /// returns null.
    /// </summary>
    private static JsonObject? ReadManifestNode(ZipArchive archive, bool requireValid)
    {
        var manifestEntry = FindEntry(archive, ManifestFileName);
        if (manifestEntry is null || IsDirectoryEntry(manifestEntry))
            return null;

        try
        {
            return MdzSpec.ParseManifest(ManifestText(ReadEntryBytes(manifestEntry))).Manifest;
        }
        catch (InvalidOperationException) when (!requireValid)
        {
            return null;
        }
    }

    /// <summary>A caller's manifest.json, which must be fully valid (§6.4): a producer doesn't write values a consumer would ignore.</summary>
    private static JsonObject ReadProvidedManifest(string localPath)
    {
        var node = MdzSpec.ParseManifest(ManifestText(File.ReadAllBytes(localPath))).Manifest;
        EnsureWritableManifest(node);
        return node;
    }

    /// <summary>
    /// Checks a manifest a producer is about to write (§6.4, §14.1): critical fields must be valid,
    /// and so must every descriptive field present. Unknown fields are never checked.
    /// </summary>
    private static void EnsureWritableManifest(JsonObject manifest)
    {
        var ignored = MdzSpec.CheckManifest(manifest);
        if (ignored.Count > 0)
        {
            throw MdzSpec.Error(
                "ERR_MANIFEST_INVALID",
                $"manifest.json has invalid values for {string.Join(", ", ignored.Select(f => $"'{f}'"))} (§6.4)");
        }
    }

    /// <summary>
    /// Fills in what a producer's manifest must or should have (§6.2, §14.1): <c>spec.version</c>,
    /// timestamps, the resolved <c>entryPoint</c> and <c>mode</c>. Throws when the entry point can't be
    /// resolved or the manifest is invalid.
    /// </summary>
    private static void CompleteProducerManifest(JsonObject manifest, IReadOnlyList<string> archivePaths)
    {
        StampManifestNode(manifest, setCreatedIfMissing: true);
        EnsureWritableManifest(manifest);
        var entryPoint = MdzSpec.ResolveEntryPoint(archivePaths, manifest);
        if (!manifest.ContainsKey("entryPoint"))
            manifest["entryPoint"] = entryPoint;
        if (!manifest.ContainsKey("mode"))
            manifest["mode"] = "document";
    }

    /// <summary>Adds missing <c>spec</c> metadata and refreshes timestamps, keeping each timestamp's form (string or object with <c>when</c>).</summary>
    private static void StampManifestNode(JsonObject manifest, bool setCreatedIfMissing, bool refreshModified = true)
    {
        if (manifest["spec"] is not JsonObject spec)
            manifest["spec"] = spec = new JsonObject();
        spec["name"] ??= MdzSpec.SpecName;
        spec["version"] ??= MdzSpec.SpecVersion;

        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        if (setCreatedIfMissing && !manifest.ContainsKey("created"))
            manifest["created"] = now;
        if (refreshModified)
        {
            if (manifest["modified"] is JsonObject modified)
                modified["when"] = now;
            else
                manifest["modified"] = now;
        }
    }

    private static JsonObject ManifestToNode(Manifest manifest) =>
        JsonSerializer.SerializeToNode(manifest, WriteJsonOptions) as JsonObject ?? [];

    private static Manifest NodeToManifest(JsonObject manifest) =>
        manifest.Deserialize<Manifest>(JsonOptions) ?? new Manifest();

    private static string SerializeManifestNode(JsonObject manifest) =>
        manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Reflects the values a create wrote back onto the caller's manifest object.</summary>
    private static void CopyManifestValues(JsonObject written, Manifest target)
    {
        var result = NodeToManifest(written);
        target.Spec = result.Spec;
        target.Created = result.Created;
        target.Modified = result.Modified;
        target.EntryPoint = result.EntryPoint;
        target.Mode = result.Mode;
    }

    /// <summary>
    /// Copies an entry unchanged: content, timestamp and external attributes (so a symbolic link stays
    /// what it was, §14.1).
    /// </summary>
    private static void CopyEntry(ZipArchiveEntry sourceEntry, ZipArchive destinationArchive, string? newName = null)
    {
        var destinationEntry = destinationArchive.CreateEntry(newName ?? EntryPath(sourceEntry), CompressionLevel.Optimal);
        destinationEntry.LastWriteTime = sourceEntry.LastWriteTime;
        destinationEntry.ExternalAttributes = sourceEntry.ExternalAttributes;
        using var destination = destinationEntry.Open();
        CopyEntryData(sourceEntry, destination); // a corrupt source fails the update, never copies silently
    }

    private static void WriteFileEntry(ZipArchive archive, string archivePath, string localFilePath)
    {
        var entry = archive.CreateEntry(archivePath, CompressionLevel.Optimal);
        using var entryStream = entry.Open();

        if (IsTextFile(archivePath))
        {
            var content = File.ReadAllText(localFilePath, Encoding.UTF8);
            content = NormaliseLf(content);
            var bytes = Encoding.UTF8.GetBytes(content);
            entryStream.Write(bytes, 0, bytes.Length);
            return;
        }

        using var fileStream = File.OpenRead(localFilePath);
        fileStream.CopyTo(entryStream);
    }

    private static Manifest CloneManifest(Manifest manifest)
    {
        var json = JsonSerializer.Serialize(manifest, WriteJsonOptions);
        return JsonSerializer.Deserialize<Manifest>(json, JsonOptions)
            ?? throw new InvalidOperationException("Manifest clone failed.");
    }

    private static string SerializeManifest(Manifest manifest) =>
        JsonSerializer.Serialize(manifest, WriteJsonOptions);

    private static void EnsureCanonicalManifest(Manifest manifest, ManifestUpdateOptions? options = null)
    {
        options ??= new ManifestUpdateOptions();

        manifest.Spec ??= new ManifestSpec();
        manifest.Spec.Name ??= MdzSpec.SpecName;
        manifest.Spec.Version ??= MdzSpec.SpecVersion;

        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        if (options.SetCreatedIfMissing && string.IsNullOrWhiteSpace(manifest.Created))
            manifest.Created = now;

        if (options.RefreshModified)
            manifest.Modified = now;
    }

    private static void ApplyManifestMetadata(Manifest manifest, ManifestEditableMetadata? metadata)
    {
        if (metadata is null)
            return;

        if (metadata.Title is not null) manifest.Title = metadata.Title;
        if (metadata.Author is not null)
        {
            manifest.Author = metadata.Author;
            manifest.Authors = [metadata.Author];
        }
        if (metadata.Description is not null) manifest.Description = metadata.Description;
        if (metadata.Keywords is not null) manifest.Keywords = metadata.Keywords;
        if (metadata.Language is not null) manifest.Language = metadata.Language;
        if (metadata.License is not null) manifest.License = metadata.License;
        if (metadata.Version is not null) manifest.Version = metadata.Version;
        if (metadata.Cover is not null) manifest.Cover = metadata.Cover;
        if (metadata.Mode is not null) manifest.Mode = metadata.Mode;
        if (metadata.EntryPoint is not null) manifest.EntryPoint = metadata.EntryPoint;
    }

    /// <summary>The JSON-level counterpart of <see cref="ApplyManifestMetadata(Manifest, ManifestEditableMetadata?)"/>: other fields are untouched.</summary>
    private static void ApplyManifestMetadata(JsonObject manifest, ManifestEditableMetadata? metadata)
    {
        if (metadata is null)
            return;

        if (metadata.Title is not null) manifest["title"] = metadata.Title;
        if (metadata.Author is not null)
        {
            manifest["author"] = JsonSerializer.SerializeToNode(metadata.Author, WriteJsonOptions);
            manifest["authors"] = new JsonArray(JsonSerializer.SerializeToNode(metadata.Author, WriteJsonOptions));
        }
        if (metadata.Description is not null) manifest["description"] = metadata.Description;
        if (metadata.Keywords is not null) manifest["keywords"] = JsonSerializer.SerializeToNode(metadata.Keywords, WriteJsonOptions);
        if (metadata.Language is not null) manifest["language"] = metadata.Language;
        if (metadata.License is not null) manifest["license"] = metadata.License;
        if (metadata.Version is not null) manifest["version"] = metadata.Version;
        if (metadata.Cover is not null) manifest["cover"] = metadata.Cover;
        if (metadata.Mode is not null) manifest["mode"] = metadata.Mode;
        if (metadata.EntryPoint is not null) manifest["entryPoint"] = metadata.EntryPoint;
    }

    private static Manifest? BuildManifestFromOptions(string rootName, MdzPackOptions options)
    {
        var hasManifestOption = options.MapFiles
            || !string.IsNullOrWhiteSpace(options.Title)
            || !string.IsNullOrWhiteSpace(options.Mode)
            || !string.IsNullOrWhiteSpace(options.EntryPoint)
            || !string.IsNullOrWhiteSpace(options.Language)
            || !string.IsNullOrWhiteSpace(options.Author)
            || !string.IsNullOrWhiteSpace(options.Description)
            || !string.IsNullOrWhiteSpace(options.DocVersion);

        if (!hasManifestOption)
            return null;

        // No default language: an omitted language is unspecified (§6.2).
        return CreateManifest(new ManifestEditableMetadata
        {
            Title = string.IsNullOrWhiteSpace(options.Title) ? rootName : options.Title,
            Mode = string.IsNullOrWhiteSpace(options.Mode) ? null : options.Mode,
            EntryPoint = string.IsNullOrWhiteSpace(options.EntryPoint) ? null : options.EntryPoint,
            Language = string.IsNullOrWhiteSpace(options.Language) ? null : options.Language,
            Author = string.IsNullOrWhiteSpace(options.Author) ? null : new ManifestAuthor { Name = options.Author },
            Description = string.IsNullOrWhiteSpace(options.Description) ? null : options.Description,
            Version = string.IsNullOrWhiteSpace(options.DocVersion) ? null : options.DocVersion,
        });
    }

    private static string BuildGeneratedIndex(IEnumerable<string> markdownPaths, string? title)
    {
        var pageTitle = string.IsNullOrWhiteSpace(title) ? "Index" : title.Trim();
        var lines = new List<string> { $"# {pageTitle}", string.Empty };
        var sorted = markdownPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();

        if (sorted.Count == 0)
        {
            lines.Add("No Markdown files were found.");
            return string.Join('\n', lines);
        }

        foreach (var path in sorted)
        {
            var fileName = Path.GetFileName(path);
            var encoded = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
            lines.Add($"- [{fileName}](<{encoded}>)");
        }

        lines.AddRange([string.Empty, "---", string.Empty, "Generated by `mdz-core`", string.Empty, "More info: [mdzip.org](https://mdzip.org)"]);
        return string.Join('\n', lines);
    }

    private static bool MatchesAnyFilter(string path, IReadOnlyList<string> filters)
    {
        var effectiveFilters = filters.Count == 0 ? ["**/*", "*"] : filters;
        return effectiveFilters.Any(filter => GlobMatch(path, filter));
    }

    private static bool GlobMatch(string path, string pattern)
    {
        var regex = "^" + Regex.Escape(pattern.Replace('\\', '/'))
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", @"[^/]*")
            .Replace(@"\?", @"[^/]")
            + "$";
        return Regex.IsMatch(path, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string SanitiseArchivePath(string path)
    {
        var parts = NormaliseArchivePath(path)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(SanitisePathSegment)
            .Where(part => !string.IsNullOrWhiteSpace(part));
        var sanitised = string.Join('/', parts);
        return string.IsNullOrWhiteSpace(sanitised) ? "_" : sanitised;
    }

    private static string SanitisePathSegment(string segment)
    {
        var builder = new StringBuilder(segment.Length);
        foreach (var c in segment)
        {
            if (c is '\0' || (c >= '\u0001' && c <= '\u001F') || c == '\u007F'
                || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(c);
            }
        }

        var output = builder.ToString().Trim();
        if (string.IsNullOrWhiteSpace(output))
            return "_";
        return output is "." or ".." ? output.Replace('.', '_') : output;
    }

    private static string MakeUniqueArchivePath(string candidate, ISet<string> usedPaths)
    {
        if (usedPaths.Add(candidate))
            return candidate;

        var slash = candidate.LastIndexOf('/');
        var dir = slash >= 0 ? candidate[..(slash + 1)] : string.Empty;
        var name = slash >= 0 ? candidate[(slash + 1)..] : candidate;
        var dot = name.LastIndexOf('.');
        var baseName = dot >= 0 ? name[..dot] : name;
        var extension = dot >= 0 ? name[dot..] : string.Empty;

        var index = 2;
        while (true)
        {
            var next = $"{dir}{baseName}-{index}{extension}";
            if (usedPaths.Add(next))
                return next;

            index++;
        }
    }

    private static void WriteManifestEntry(ZipArchive archive, string manifestJson)
    {
        var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
        using var stream = manifestEntry.Open();
        var normalised = NormaliseLf(manifestJson);
        var bytes = Encoding.UTF8.GetBytes(normalised);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void CreateAtomic(string outputPath, Action<ZipArchive> writeArchive)
    {
        var outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDir))
            Directory.CreateDirectory(outputDir);

        var tempPath = Path.Combine(
            outputDir ?? Directory.GetCurrentDirectory(),
            $".{Path.GetFileName(outputPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                writeArchive(archive);
            }

            if (File.Exists(outputPath))
                File.Delete(outputPath);

            File.Move(tempPath, outputPath);
        }
        catch
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Reads the central directory directly, for what <see cref="ZipArchive"/> doesn't expose: encrypted
    /// entries (<c>ERR_ZIP_ENCRYPTED</c>) and compression methods other than 0 and 8 (<c>ERR_ZIP_INVALID</c>, §4).
    /// </summary>
    private static void ScanCentralDirectory(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        const uint EndOfCentralDirectorySignature = 0x06054B50;
        const uint CentralDirectoryHeaderSignature = 0x02014B50;
        const int EocdMinSize = 22;
        const int MaxCommentLength = 65535;

        var scanSize = (int)Math.Min(stream.Length, EocdMinSize + MaxCommentLength);
        if (scanSize < EocdMinSize)
            return;

        var tail = new byte[scanSize];
        stream.Seek(-scanSize, SeekOrigin.End);
        _ = stream.Read(tail, 0, tail.Length);

        var eocdOffsetInTail = -1;
        for (var i = tail.Length - EocdMinSize; i >= 0; i--)
        {
            if (BitConverter.ToUInt32(tail, i) == EndOfCentralDirectorySignature)
            {
                eocdOffsetInTail = i;
                break;
            }
        }

        if (eocdOffsetInTail < 0)
            return;

        var centralDirectoryOffset = BitConverter.ToUInt32(tail, eocdOffsetInTail + 16);
        var totalEntries = BitConverter.ToUInt16(tail, eocdOffsetInTail + 10);
        if (centralDirectoryOffset == 0xFFFFFFFF || totalEntries == 0xFFFF)
            return; // ZIP64: ZipArchive reads it; nothing more to check here.

        stream.Seek(centralDirectoryOffset, SeekOrigin.Begin);

        for (var i = 0; i < totalEntries; i++)
        {
            if (reader.ReadUInt32() != CentralDirectoryHeaderSignature)
                return;

            _ = reader.ReadUInt16(); // version made by
            _ = reader.ReadUInt16(); // version needed
            var generalPurposeBitFlag = reader.ReadUInt16();
            var compressionMethod = reader.ReadUInt16();
            _ = reader.ReadUInt16(); // mod time
            _ = reader.ReadUInt16(); // mod date
            _ = reader.ReadUInt32(); // crc32
            _ = reader.ReadUInt32(); // compressed size
            _ = reader.ReadUInt32(); // uncompressed size

            var fileNameLength = reader.ReadUInt16();
            var extraLength = reader.ReadUInt16();
            var commentLength = reader.ReadUInt16();

            _ = reader.ReadUInt16(); // disk number start
            _ = reader.ReadUInt16(); // internal attrs
            _ = reader.ReadUInt32(); // external attrs
            _ = reader.ReadUInt32(); // local header offset

            var name = Encoding.UTF8.GetString(reader.ReadBytes(fileNameLength));
            stream.Seek(extraLength + commentLength, SeekOrigin.Current);

            if ((generalPurposeBitFlag & 0x0001) != 0)
                throw MdzSpec.Error("ERR_ZIP_ENCRYPTED", "Encrypted ZIP entries are not supported.");
            if (compressionMethod is not 0 and not 8)
            {
                throw MdzSpec.Error(
                    "ERR_ZIP_INVALID",
                    $"entry '{name}' uses compression method {compressionMethod}; MDZip allows 0 (stored) and 8 (DEFLATE) (§4).");
            }
        }
    }
}

/// <summary>
/// Detailed information about a single archive entry: a file, or a stored folder entry
/// (<paramref name="IsDirectory"/>, <paramref name="Path"/> ending in <c>/</c>, sizes 0).
/// </summary>
/// <param name="Path">The stored path; a folder entry's ends in <c>/</c>.</param>
/// <param name="Size">Uncompressed size in bytes; 0 for a folder.</param>
/// <param name="CompressedSize">Compressed size in bytes; 0 for a folder.</param>
/// <param name="LastModified">The entry's ZIP timestamp, as UTC.</param>
/// <param name="IsDirectory">True for a folder entry.</param>
/// <param name="IsMarkdown">True for a Markdown file (<c>.md</c>, <c>.markdown</c>).</param>
/// <param name="IsImage">True for a file with a known image extension.</param>
public record ArchiveEntry(
    string Path,
    long Size,
    long CompressedSize,
    DateTime LastModified,
    bool IsDirectory = false,
    bool IsMarkdown = false,
    bool IsImage = false);

/// <summary>
/// Inferred archive path tree node for navigation and inspection.
/// </summary>
public sealed record PathTreeNode(
    string Name,
    string Path,
    bool IsDirectory,
    List<PathTreeNode> Children);

/// <summary>
/// One local file write to apply to an archive path.
/// </summary>
/// <summary>How a reference is written: Markdown syntax, an HTML tag, or a reference definition.</summary>
public enum MdzReferenceKind
{
    /// <summary>A Markdown image or link: <c>![alt](path)</c> or <c>[text](path)</c>.</summary>
    Markdown,

    /// <summary>A raw HTML image or link: <c>&lt;img src="path"&gt;</c> or <c>&lt;a href="path"&gt;</c>.</summary>
    Html,

    /// <summary>
    /// The link reference definition (<c>[id]: path</c>) that a reference-style image or link
    /// (<c>![alt][id]</c>, <c>[text][id]</c>) uses; the target and span are the definition's
    /// destination.
    /// </summary>
    ReferenceDefinition,
}

/// <summary>An image a Markdown document shows or a link it makes, as found by <see cref="MdzArchive.FindReferences"/>.</summary>
/// <param name="Kind">Markdown syntax, an HTML tag, or the reference definition a reference-style image or link uses.</param>
/// <param name="IsImage">True for an image; false for a link. A definition is an image when at least one image uses it.</param>
/// <param name="Target">The target, unresolved, with Markdown backslash escapes removed.</param>
/// <param name="TargetStart">UTF-16 offset in the Markdown of the target as written.</param>
/// <param name="TargetLength">Length of the target as written.</param>
public sealed record MdzReference(
    MdzReferenceKind Kind,
    bool IsImage,
    string Target,
    int TargetStart,
    int TargetLength);

/// <summary>One file to write into an archive, for <see cref="MdzArchive.UpdateFiles"/>.</summary>
/// <param name="ArchivePath">The entry's path inside the archive, <c>/</c>-separated.</param>
/// <param name="LocalPath">The local file whose bytes are written.</param>
public sealed record ArchiveWriteSpec(string ArchivePath, string LocalPath);

/// <summary>
/// Summary returned after an archive mutation.
/// </summary>
public sealed record ArchiveMutationResult(
    Manifest? Manifest,
    string? ResolvedEntryPoint,
    IReadOnlyList<string> ArchivePaths);

/// <summary>
/// Local file candidate for rich archive packaging.
/// </summary>
public sealed record MdzPackInputFile(string ArchivePath, string LocalPath);

/// <summary>
/// File selected for archive output after filtering, mapping, and de-duplication.
/// </summary>
public sealed record MdzSelectedFile(
    string ArchivePath,
    string OriginalPath,
    string LocalPath);

/// <summary>
/// Packaging controls for rich archive builds.
/// </summary>
/// <remarks>
/// When <see cref="MapFiles"/> or any of the metadata options (<see cref="Title"/> to
/// <see cref="DocVersion"/>) is set, the manifest is generated from them and an input
/// <c>manifest.json</c> is skipped. Otherwise the input's own <c>manifest.json</c> is used, or a
/// minimal one.
/// </remarks>
public sealed class MdzPackOptions
{
    /// <summary>
    /// When no entry point resolves, generate an <c>index.md</c> listing the Markdown files and make it
    /// the entry point.
    /// </summary>
    public bool CreateIndex { get; set; }

    /// <summary>
    /// Rename input paths that break the spec's path rules instead of skipping them, and record each
    /// Markdown file's original path and a title in the manifest's <c>files</c> list.
    /// </summary>
    public bool MapFiles { get; set; }

    /// <summary>
    /// Glob patterns an input path must match to be included (<c>*</c> within a folder, <c>**</c>
    /// across folders, <c>?</c> one character). Default: everything.
    /// </summary>
    public List<string> Filters { get; set; } = ["**/*", "*"];

    /// <summary>The manifest <c>title</c>. Default: the root name passed to the build.</summary>
    public string? Title { get; set; }

    /// <summary>The manifest <c>mode</c>: <c>document</c> or <c>project</c>. Default: <c>document</c>.</summary>
    public string? Mode { get; set; }

    /// <summary>The manifest <c>entryPoint</c>: the archive path of the main Markdown file.</summary>
    public string? EntryPoint { get; set; }

    /// <summary>The manifest <c>language</c>, a BCP 47 tag such as <c>en</c>.</summary>
    public string? Language { get; set; }

    /// <summary>The author's name, written as the manifest's <c>author.name</c>.</summary>
    public string? Author { get; set; }

    /// <summary>The manifest <c>description</c>.</summary>
    public string? Description { get; set; }

    /// <summary>The document's own version, written as the manifest's <c>version</c>.</summary>
    public string? DocVersion { get; set; }
}

/// <summary>
/// Packaging warnings and counters.
/// </summary>
public sealed record MdzPackWarnings(
    int InvalidPathCount,
    int SanitizedPathCount,
    IReadOnlyDictionary<string, int> SkippedByReason,
    IReadOnlyList<string> Messages,
    bool UnresolvedEntry);

/// <summary>
/// Result returned after building a rich archive.
/// </summary>
public sealed record MdzPackBuildResult(
    Manifest? Manifest,
    string? ResolvedEntryPoint,
    IReadOnlyList<string> ArchivePaths,
    IReadOnlyList<MdzSelectedFile> Selected,
    MdzPackWarnings Warnings);

/// <summary>
/// Controls orphaned asset analysis.
/// </summary>
public sealed class MdzOrphanedAssetsOptions
{
    /// <summary>
    /// Which Markdown files count as using images: <c>entrypoint</c> (default) scans only the entry
    /// point; <c>all-markdown</c> scans every Markdown file.
    /// </summary>
    public string ScanMode { get; set; } = "entrypoint";

    /// <summary>The document to scan in <c>entrypoint</c> mode. Default: the archive's resolved entry point.</summary>
    public string? EntryPoint { get; set; }
}

/// <summary>
/// One image reference that could not be counted as a valid asset reference.
/// </summary>
public sealed record MdzOrphanedAssetReferenceIssue(
    string SourcePath,
    string Reference,
    string Reason);

/// <summary>
/// Result returned by orphaned asset analysis.
/// </summary>
public sealed record MdzOrphanedAssetsResult(
    IReadOnlyList<string> ScannedMarkdownPaths,
    IReadOnlyList<string> AssetPaths,
    IReadOnlyList<string> ReferencedAssetPaths,
    IReadOnlyList<string> OrphanedAssetPaths,
    IReadOnlyList<MdzOrphanedAssetReferenceIssue> UnresolvedReferences);

/// <summary>Controls for <see cref="MdzArchive.Validate(string, MdzValidateOptions?)"/>.</summary>
public sealed class MdzValidateOptions
{
    /// <summary>
    /// Also check that every image a Markdown document uses is in the archive (a warning per
    /// missing image). This reads every Markdown file, so it costs time on large archives.
    /// Default <see langword="true"/>. <see cref="MdzArchive.OpenWorkspace(string, MdzOpenWorkspaceOptions?)"/> skips it.
    /// </summary>
    public bool CheckImages { get; set; } = true;
}

/// <summary>
/// Options for opening an archive as a workspace.
/// </summary>
public sealed class MdzOpenWorkspaceOptions
{
    /// <summary>Also run <see cref="MdzArchive.FindOrphanedAssets(string, MdzOrphanedAssetsOptions?)"/> and fill <see cref="MdzWorkspace.OrphanedAssets"/>.</summary>
    public bool IncludeOrphanedAssetAnalysis { get; set; }

    /// <summary>The orphan analysis's <see cref="MdzOrphanedAssetsOptions.ScanMode"/>: <c>entrypoint</c> (default) or <c>all-markdown</c>.</summary>
    public string OrphanedAssetScanMode { get; set; } = "entrypoint";
}

/// <summary>
/// One Markdown document in a workspace.
/// </summary>
public sealed record MdzWorkspaceDocument(
    string Path,
    string Title,
    string Text,
    bool IsEntryPoint);

/// <summary>
/// One non-Markdown asset in a workspace.
/// </summary>
public sealed record MdzWorkspaceAsset(
    string Path,
    string FileName,
    long ByteSize,
    string MimeType,
    string Kind,
    bool IsPreviewable,
    byte[] Bytes);

/// <summary>
/// Normalized archive workspace for app/editor hosts.
/// </summary>
public sealed record MdzWorkspace(
    string? Title,
    string Mode,
    Manifest? Manifest,
    string? EntryPoint,
    IReadOnlyList<MdzWorkspaceDocument> Documents,
    IReadOnlyList<MdzWorkspaceAsset> Assets,
    ValidationResult Validation,
    MdzOrphanedAssetsResult? OrphanedAssets);

/// <summary>
/// Options for building an archive from a workspace.
/// </summary>
public sealed class MdzBuildWorkspaceOptions
{
    /// <summary>A name for the build, used as the title when nothing else gives one. Default: the title, or "MDZip Workspace".</summary>
    public string? RootName { get; set; }

    /// <summary>Manifest metadata to apply over the workspace's manifest; fields left null are kept.</summary>
    public ManifestEditableMetadata? Metadata { get; set; }

    /// <summary>The manifest <c>title</c>. Default: the workspace's title.</summary>
    public string? Title { get; set; }

    /// <summary>The manifest <c>mode</c>. Default: the workspace's mode.</summary>
    public string? Mode { get; set; }

    /// <summary>The manifest <c>entryPoint</c>. Default: the workspace's entry point, else its first document.</summary>
    public string? EntryPoint { get; set; }
}
