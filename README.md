# MDZip.Core
Core .NET library for working with `.mdz` archives.

> Formerly published as `mdzip-core`. The package was renamed to
> `MDZip.Core` starting with version 1.4.0 to match the `MDZip.*`
> NuGet ID scheme; `mdzip-core` is deprecated but remains listed for
> back-compat.

`MDZip.Core` provides APIs to:
- create `.mdz` archives from folders or explicit file mappings
- extract archives safely
- list archive contents
- read `manifest.json`
- resolve the archive entry point
- validate archives against path and manifest rules

## Package Info
- Package ID: `MDZip.Core`
- Target frameworks: `.NET 8`, `.NET 10`
- Output assembly: `MDZip.Core.dll`
- Main namespace: `MDZip.Core`

## Installation (NuGet.org)
Install the package from NuGet.org:

```bash
dotnet add package MDZip.Core
```

## Quick Start
```csharp
using MDZip.Core;
using MDZip.Core.Models;

// Create from a directory
MdzArchive.Create(
    outputPath: "book.mdz",
    sourceDirectory: "content",
    manifest: new Manifest
    {
        Title = "My Document",
        EntryPoint = "index.md"
    }); // spec.version, mode and timestamps are filled in

// Validate
var result = MdzArchive.Validate("book.mdz");
Console.WriteLine(result.IsValid);

// List entries
var files = MdzArchive.List("book.mdz");

// Add or replace a file in-place
MdzArchive.AddFile("book.mdz", "assets/notes.txt", "local-notes.txt");

// Remove a file in-place
MdzArchive.RemoveFile("book.mdz", "assets/old-image.png");

// Extract
MdzArchive.Extract("book.mdz", "out");

// Open once for several reads: from a path, a byte array or a stream (an upload, a download)
using var archive = MdzArchive.Open(uploadStream);
var entry = archive.ResolveEntryPointStrict();
var markdown = archive.ReadText(entry);
```

## Public API
Every method is static on `MdzArchive` and takes the archive's file path first: it opens the archive, does one thing and closes it.

To read an archive several times, or one that isn't a file, open it once with `MdzArchive.Open(path)`, `Open(bytes)` or `Open(stream, leaveOpen = false)` and call the same read and check methods on it without the path (`archive.ReadText(entry)`, `archive.Validate()`, `archive.OpenWorkspace()`). Opening runs the same container checks and resource limits. An open archive is read-only and not thread-safe: dispose it when done. A stream that can't seek is read into memory first. Methods that change an archive rewrite its file, so they stay static and take the path.

Read:
- `ResolveEntryPoint(archivePath)` → the main document's path, or `null`; `ResolveEntryPointStrict(archivePath)` throws with the reason instead
- `ResolveMode(archivePath)` → `"document"` or `"project"`
- `ReadManifest(archivePath)`
- `ReadText(archivePath, entryPath)` (throws `InvalidDataException` if the entry isn't valid UTF-8), `ReadBytes(...)`, `ReadBase64(...)`, `ReadDataUri(archivePath, entryPath, fallbackMime = null)`
- `List(archivePath)` (files), `ListDetailed(archivePath)` (files and stored folder entries, `IsDirectory` set, paths ending in `/`), `ListSpecialFiles(archivePath)`, `BuildPathTree(...)`
- `HasEntry(archivePath, entryPath)`, `FindEntry(...)`, `FindCaseOnlyMatch(...)`
- `ResolveLink(archivePath, document, link, host = null, archiveHostPath = "archive.mdz", use = "navigate")` (see below)
- `FindReferences(markdown)` → the images and links in a document's Markdown, each with its target's position, so it can be rewritten in place
- `OpenWorkspace(archivePath, options = null)`: documents and assets as one model, for editors
- `InferMimeType(path)`, `ClassifyAssetKind(path)`, `IsPreviewableAsset(path)`

Create:
- `Create(outputPath, sourceDirectory, manifest = null)`
- `CreateFromFiles(outputPath, files, manifest = null)`: `files` are `(ArchivePath, LocalPath)` pairs
- `BuildArchive(outputPath, files, rootName, options)`, `BuildWorkspace(outputPath, workspace, options = null)`
- `CreateManifest(metadata = null)`

Change an existing archive (entries you don't touch and unknown manifest fields are kept):
- `UpdateFiles(archivePath, writes, removals = null, manifest = null, dropSpecialFiles = false)`: `writes` are `ArchiveWriteSpec(ArchivePath, LocalPath)`
- `AddFile(archivePath, entryPath, localFilePath)`, `RemoveFile(archivePath, entryPath)`, `RemoveFiles(archivePath, entryPaths)`
- `MoveFile(archivePath, oldPath, newPath)`: renames a file, keeping its content and timestamp, and updates the manifest's `entryPoint`, `cover` and `files` when they name it (links in documents aren't rewritten)
- `UpdateManifest(archivePath, metadata, options = null)`, `SplitManifestMetadata(manifest)`
- `FindOrphanedAssets(archivePath, options = null)`: images no document uses

Check and extract:
- `Validate(archivePath)`, `Validate(archivePath, options)` (`CheckImages = false` skips the missing-image check), `ValidateManifest(manifestJson)`, `GetValidationStatus(result)`
- `Extract(archivePath, destinationDirectory)`

The spec's rules are public too: `MdzSpec` (paths, entry point, manifest checks, `ErrorCode`) and `MdzLinks.ResolveLink`.

## Show a document with its images
Image paths are relative to the document that uses them. Resolve each one with `ResolveLink`, using `use: "embed"`:

```csharp
var entry = MdzArchive.ResolveEntryPointStrict("notes.mdz");
var markdown = MdzArchive.ReadText("notes.mdz", entry);

// For each image src in the document (Markdown and HTML <img> alike):
var target = MdzArchive.ResolveLink("notes.mdz", entry, src, use: "embed");
if (target.Kind == "internal")
    src = MdzArchive.ReadDataUri("notes.mdz", target.Entry!);
```

Percent-encoding in `src` (`my%20photo.png`) is decoded for you. `Kind` is one of:

| `Kind` | Meaning | Fields |
|---|---|---|
| `internal` | An entry in this archive | `Entry`, `Fragment` |
| `url` | A URL with a scheme, such as `https:`, `data:` or `mailto:` | |
| `host` | A file outside the archive (needs a `host` that knows where the archive is) | `Path`, `Fragment` |
| `archive` | An entry in another `.mdz` (needs a `host`) | `Archive`, `Entry`, `Fragment` |
| `unresolved` | Not found, invalid (for example `/abs.png`), or outside the trust boundary | `Reason` |

`use` is `"navigate"` (the default) for links the user follows, or `"embed"` for resources the document loads by itself, such as images. Embeds that leave the archive are `unresolved` unless the host allows outside resources (spec §9.6).

## Spec 1.2 behaviour

Version 2.3.0 implements MDZip spec [1.2.2](https://github.com/mdzip-project/mdzip-spec/releases/tag/v1.2.2) (2.0.0 implemented 1.2.0; the format is the same) and runs its shared fixtures (`tests/mdzip-core.Tests/Fixtures`, synced with `mdzip-spec/tools/sync-fixtures.mjs --ref v1.2.2`). Things to know when upgrading from 1.x:

- **Paths are case-sensitive** after Unicode NFC normalization (§5.4.1): `Index.md` no longer finds `index.md`. `MdzArchive.FindCaseOnlyMatch` suggests the near match after a failed lookup.
- **Every read checks the container first**: encrypted entries (`ERR_ZIP_ENCRYPTED`), compression methods other than stored/DEFLATE (`ERR_ZIP_INVALID`), two entries equal after NFC (`ERR_DUPLICATE_PATH`) and a file that is also a directory (`ERR_PATH_CONFLICT`) throw.
- **ZIP-bomb limits** (§13.1): opening rejects an archive with more than `MdzArchive.MaxEntries` (100,000) entries, an entry over `MaxEntryUncompressedBytes` (1 GiB), more than `MaxTotalUncompressedBytes` (4 GiB) in total, or an entry over 1 MiB compressed more than `MaxCompressionRatio` (1000:1), with `ERR_LIMIT_EXCEEDED`. The limits are fixed.
- **Reads are verified**: every read, extraction and update copy stops at the entry's declared size and checks its CRC-32. Data that runs past the declared size is `ERR_LIMIT_EXCEEDED`; data that is short, fails the checksum or won't decompress is `ERR_ZIP_INVALID`. Extraction deletes a file it couldn't write completely.
- **Symbolic link entries** are skipped and never followed: they're not listed, can't be read or extracted, are listed by `ListSpecialFiles` and reported by `Validate`. Mutations keep them unless `dropSpecialFiles: true`.
- **Entry point** (§5.5): `manifest.entryPoint` (invalid → `ERR_ENTRYPOINT_INVALID`, missing file → `ERR_ENTRYPOINT_MISSING`, never a fallback); else root `index.md`; else the single root Markdown file once support files (README, AGENTS, LICENSE, CHANGELOG, CONTRIBUTING) are set aside. `ResolveEntryPoint` returns null when there is none; `ResolveEntryPointStrict` says why.
- **Manifests** (§6.4): an invalid critical field (`spec`, `spec.version`, `mode`, `entryPoint`) is an error; an invalid descriptive field is ignored — left out of `ReadManifest` and reported as a `Validate` warning. `null` counts as a wrong type.
- **Producers always write `manifest.json`** with `spec.version` `1.2.2`, `entryPoint` and `mode`. Edits (`AddFile`, `RemoveFile`, `UpdateFiles`, `UpdateManifest`) keep every existing manifest field, nested unknown ones included, add a manifest to an archive without one, and throw `ERR_ENTRYPOINT_CHANGED` if a change would move the entry point.
- **Line endings**: only Markdown files and `manifest.json` are normalized to LF when written (§12.2).
- **Errors** are `InvalidOperationException`s whose message starts with the spec code; `MdzSpec.ErrorCode(ex)` reads it.
- **File type** (§10): send or label `.mdz` files as `MdzSpec.MimeType` (`application/vnd.mdzip+zip`), and check incoming types with `MdzSpec.IsMimeType`, which also accepts the older `application/vnd.mdzip`. On Apple platforms the type identifier is `MdzSpec.AppleTypeIdentifier` (`org.mdzip.mdz`).
- The rules are public too: `MdzSpec` (paths, entry point, manifest checks) and `MdzLinks.ResolveLink` (links inside, out of and into archives, §9.3–9.6).

## Development
Build locally:

```bash
dotnet restore src/mdzip-core/mdzip-core.csproj
dotnet build src/mdzip-core/mdzip-core.csproj --configuration Release
```

Pack locally:

```bash
dotnet pack src/mdzip-core/mdzip-core.csproj --configuration Release -o out
```
