# .NET baseline contract audit

Audit for [mdzip-core#7](https://github.com/mdzip-project/mdzip-core/issues/7): the required operations R1–R7 of the [core library contract](https://github.com/mdzip-project/.github/blob/main/docs/core-contract.md) (draft 0.1), mapped to MDZip.Core's public API.

- Audited: `main` at `7fef243` (2026-12-22), after #14–#20. Not released then; the audit's fixes (G1–G4) shipped in 2.3.0.
- Evidence: the public API, and tests that run through it. The spec fixtures (v1.2.2, synced into `tests/mdzip-core.Tests/Fixtures/`) run in `Spec12FixtureTests`, `ResourceLimitFixtureTests`, `FixtureArchiveTests`, `EntryPointFixtureTests` and `PathValidationFixtureTests`.
- Not yet possible: the shared baseline fixtures and adapters of [mdzip-spec#9](https://github.com/mdzip-project/mdzip-spec/issues/9) don't exist. The contract says a source audit alone isn't acceptance evidence, so this is the mapping (acceptance step 1), not acceptance.

## Summary

| ID | Status | Gaps |
|---|---|---|
| R1 Open/read | Met | — |
| R2 Inspect | Met (G2, G3 fixed) | Folder entries couldn't be listed (G2). `ReadText` turned invalid UTF-8 into U+FFFD without saying so (G3). |
| R3 Resolve links | Met | — |
| R4 Validate | Met (G4 fixed) | A manifest that wasn't valid UTF-8 passed validation; spec §6.4 says it MUST be `ERR_MANIFEST_INVALID`. |
| R5 Create | Met | — |
| R6 Modify | Met (G1 fixed) | Every rewrite dropped stored folder entries. |
| R7 Safety | Met | — |

## Mapping

### R1 Open/read an archive

- Supported inputs: a file path on every static method; `MdzArchive.Open(path)`, `Open(byte[])` and `Open(Stream, leaveOpen)` for an archive opened once (#11).
- No manifest: allowed for reading; mode defaults to `document` (`FixtureArchiveTests`, `minimal.mdz`; `ReadInspectParityTests.ResolveMode_ReturnsManifestModeOrDocumentDefault`).
- Malformed or unsupported input: `InvalidOperationException` whose message starts with a spec code, read with `MdzSpec.ErrorCode(ex)`: `ERR_ZIP_INVALID`, `ERR_ZIP_ENCRYPTED`, `ERR_DUPLICATE_PATH`, `ERR_PATH_CONFLICT`, `ERR_LIMIT_EXCEEDED`. A missing file is `FileNotFoundException`. Tests: `Spec12FixtureTests` (`archive-cases`, `entry-set-cases`, `unsupported-compression`), `OpenArchiveTests`.
- Bytes are available without parsing ZIP: `ReadBytes`, `ReadText`.
- Native adaptations: synchronous API; `Open` returns an `IDisposable` that isn't thread-safe; a stream that can't seek is read into memory.

### R2 Inspect entries and metadata

- Enumerate stored paths: `ListDetailed` lists files and stored folder entries, telling them apart with `ArchiveEntry.IsDirectory` (G2); `List` lists files only; `BuildPathTree` infers folders from file paths (`BaselineContractTests.ListDetailed_IncludesFolderEntries_AndListDoesNot`).
- Exact case/NFC lookup: `HasEntry`, `FindEntry` (files and stored folder entries); `FindCaseOnlyMatch` only suggests, never opens. Tests: `ReadInspectParityTests.HasEntry_AndFindEntry_AreCaseSensitiveWithDirectoryFallback`, `Spec12FixtureTests` (`path-matching-cases`).
- Read bytes and UTF-8 text: `ReadBytes`, `ReadText`. A missing entry is `FileNotFoundException` (`ERR_NOT_FOUND`); a folder is rejected (`ReadInspectParityTests.ReadText_RejectsDirectoriesAndMissingEntries`). Invalid UTF-8 is `InvalidDataException` (G3; `BaselineContractTests.TextThatIsNotUtf8_Throws`).
- Manifest, entry point, mode: `ReadManifest` (unknown fields in `Manifest.AdditionalFields`), `ResolveEntryPoint` / `ResolveEntryPointStrict`, `ResolveMode`. Tests: `Spec12FixtureTests` (`manifest-cases`), `EntryPointFixtureTests`.

### R3 Resolve an archive link

- `ResolveLink(archivePath, document, link, host = null, …)` and `MdzLinks.ResolveLink`. Returns `MdzLinkTarget` with `Kind` (`internal`, `host`, `archive`, `url` or `unresolved`), `Entry`, `Fragment` and `Reason`.
- Without a host, links leaving the archive are `unresolved` / `no-host-location`, as the spec requires. Host resolution (§9.4–9.6) is supported through `IMdzLinkHost`: an optional extension.
- Tests: `Spec12FixtureTests` runs `link-resolution-cases.json`.

### R4 Validate and expose errors

- `Validate(archivePath)` / `archive.Validate()` → `ValidationResult { IsValid, Errors, Warnings }`. Messages start with the spec code where one applies; `MdzSpec.ErrorCode` reads it from an exception. `ValidateManifest(json)` checks a manifest alone (optional).
- Covers ZIP, path, symlink, manifest (critical fields as errors, descriptive fields and duplicate members as warnings), `cover` and entry point. Unsupported `spec.version` major is `ERR_VERSION_UNSUPPORTED` (`ValidationParityTests`, `SpecConformanceTests`).
- Open-time rejection: the instance `Validate` documents that container problems throw from `Open`; the static `Validate` turns them into errors.
- The missing-image warning (#4) is the image-analysis extension, not format validation; `MdzValidateOptions.CheckImages = false` turns it off.
- A manifest.json that isn't valid UTF-8 is `ERR_MANIFEST_INVALID`, whether read from an archive or a caller's file (G4, `BaselineContractTests`).

### R5 Create an archive

- From files on disk: `Create(outputPath, sourceDirectory, manifest)`, `CreateFromFiles(outputPath, (ArchivePath, LocalPath) pairs, manifest)`, `BuildArchive`.
- From named content in memory: `BuildWorkspace(outputPath, workspace)` with `MdzWorkspaceDocument.Text` and `MdzWorkspaceAsset.Bytes`. This is the workspace extension used as the baseline route; it works, but asks for fields (MIME type, kind, title) a caller creating an archive doesn't need.
- Metadata, including application provenance: any `Manifest` field, `Manifest.Producer.Application` included, which survives later edits (`BaselineContractTests.ApplicationProvenance_IsWrittenAndKept`); written manifests get `spec.version`, timestamps, `entryPoint` and `mode`. Paths are validated and stored in NFC; text is written as UTF-8 with LF line endings. Tests: `PackagerParityTests`, `Spec12FixtureTests` (`create-filter-cases`, `round-trip`).
- Output: the file at `outputPath`, written atomically (temporary file, then move); an existing file is replaced.

### R6 Modify an existing archive

- Add/replace/remove: `AddFile`, `RemoveFile`, `RemoveFiles`, `UpdateFiles` (one atomic rewrite); move: `MoveFile` (#12). Metadata: `UpdateManifest(archivePath, metadata)`.
- Unchanged files keep path and bytes; symbolic links are kept unless `dropSpecialFiles`. Unknown manifest fields survive, nested ones included (`ManifestEditingParityTests`, `MoveFileTests`).
- Entry point kept: a change that would move it throws `ERR_ENTRYPOINT_CHANGED` unless the manifest sets it explicitly (`ArchiveMutationTests`).
- Failed operations leave the original untouched and no temporary file behind (`ArchiveMutationTests.UpdateFiles_MissingRemovalDoesNotModifyArchive`, `MoveFileTests.RejectedMoves_LeaveTheArchiveUnchanged`).
- Folder entries are kept by every rewrite and removed only when named, with their trailing `/`, in `removals`; a file written where a folder is throws `ERR_PATH_CONFLICT` (G1, `BaselineContractTests`).

### R7 Safety

- Paths: `PathValidator` / `MdzSpec.PathProblem` (`PathValidationFixtureTests`, `path-validation-cases`); `Extract` refuses traversal.
- Duplicate and conflicting entries, unsupported compression, encryption: rejected on open (`entry-set-cases`, `unsupported-compression`).
- Unsupported versions: `ERR_VERSION_UNSUPPORTED`.
- Symbolic links: never listed, read, followed or extracted; reported by `Validate` (`symlink-entries`).
- Built-in limits (§13.1): `MaxEntries`, total uncompressed size and compression ratio checked on open; reads stop at the declared size and verify CRC-32 (`ResourceLimitFixtureTests`, T-018). Fixed defaults, documented as public constants; not configurable (optional extension).
- T-016 (hostile content) is for rendering consumers; a library that doesn't render skips it.

## Gaps

### G1 — Rewrites drop stored folder entries (R6) — fixed

`UpdateFiles`, `AddFile`, `RemoveFile(s)`, `UpdateManifest` and `MoveFile` copy file and symbolic-link entries, but not folder entries (`name/`). An archive with an empty folder entry `empty/` loses it on any edit. Spec §14.1 item 4 says an editor MUST preserve every entry it doesn't intend to change, and R6 names directory entries explicitly.

Fixed: every rewrite copies folder entries unchanged (path, timestamp, attributes); `removals` can name one (`empty/`) to drop it. The rewritten entry set is checked, so a file written or moved where a folder entry is throws `ERR_PATH_CONFLICT` instead of quietly dropping the folder.

### G2 — Folder entries can't be listed (R2) — fixed

`List` and `ListDetailed` return files only, and `BuildPathTree` infers folders from file paths, so a stored empty folder is invisible unless the caller already knows its name (`HasEntry("empty")` finds it). R2 asks to enumerate stored paths and tell files from folders. `ArchiveEntry.IsDirectory` exists but is never true in a listing.

Fixed: `ListDetailed` includes stored folder entries with `IsDirectory = true`, their stored path ending in `/` (the form `removals` takes) and sizes 0. `List` still lists files only. Callers that treat every `ListDetailed` row as a file need to skip `IsDirectory` rows; inside the library, `FindOrphanedAssets` and `OpenWorkspace` already did.

### G3 — `ReadText` replaces invalid UTF-8 silently (R2) — fixed

`ReadText` decodes with replacement, so invalid bytes come back as U+FFFD with no error. R2 asks for a documented failure. Spec §7.1 says Markdown MUST be UTF-8; it doesn't say what a reader does with a file that isn't. Python's `read_text` raises; core-js also replaces.

Fix (behaviour choice): either throw (a new code, or `ERR_ZIP_INVALID`-style message) or keep replacing and document it. Throwing is stricter; replacing keeps viewers showing a slightly broken file.

Fixed by throwing: `ReadText` decodes strictly and throws `InvalidDataException` naming the entry. The spec has no error code for this, so none is invented. `OpenWorkspace` and `FindOrphanedAssets` throw too; `ReadBytes` still returns the bytes; a BOM is still dropped. `Validate`'s image check skips a document it can't decode. core-js still replaces, which is a difference between the cores until it changes too.

### G4 — A manifest that isn't valid UTF-8 passes validation (R4, spec §6.4) — fixed

The manifest is decoded with the same replacing decoder, so invalid bytes inside a JSON string become U+FFFD and the manifest parses. Spec §6.4: a manifest that is not valid UTF-8 is invalid and the consumer MUST report `ERR_MANIFEST_INVALID`. Reproduced with `"title": "A\xFFB"`: `Validate` returns `IsValid = true`.

Fixed: manifest.json is decoded strictly everywhere it is read (`ReadManifest`, `ResolveEntryPoint`, `Validate`, the rewrites, and a manifest.json a caller supplies to `Create`, `CreateFromFiles` or `UpdateFiles`); invalid bytes are `ERR_MANIFEST_INVALID`. A BOM is still accepted.

## Not gaps

The contract makes these optional or runtime choices; nothing to change:

- Exception types: `InvalidOperationException` / `FileNotFoundException` with a code read by `MdzSpec.ErrorCode`, instead of a typed exception.
- No dedicated application-provenance option: `Manifest.Producer.Application` is enough.
- Extensions present: image analysis (`FindReferences`, `FindOrphanedAssets`, missing-image warnings), workspace model, asset helpers (MIME, kind, previewability, Base64, data URI), packaging conveniences, path tree and case suggestions, host link resolution.
- Extension absent: configurable resource limits.
