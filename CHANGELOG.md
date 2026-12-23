# Changelog

## [Unreleased]

## [2.3.0] - 2026-12-22

### Added
- Open an archive once (mdzip-core#11): `MdzArchive.Open(path)`, `Open(bytes)` and
  `Open(stream, leaveOpen = false)` return a disposable `MdzArchive` with the read and check
  methods as instance methods, without the path: `List`, `ListDetailed`, `ListSpecialFiles`,
  `BuildPathTree`, `HasEntry`, `FindEntry`, `FindCaseOnlyMatch`, `ReadManifest`,
  `ResolveEntryPoint(Strict)`, `ResolveMode`, `ResolveLink`, `ReadText`, `ReadBytes`, `ReadBase64`,
  `ReadDataUri`, `FindOrphanedAssets`, `OpenWorkspace`, `Validate` and `Extract`. Opening runs the
  same container checks and resource limits as every static call, which now go through it. A
  stream that can't seek is read into memory first. Archives in memory (an upload, a download, a
  database blob) no longer need a temporary file. Methods that change an archive stay static.
  `MdzArchive` is now a sealed class rather than a static class; code that calls it needs no change.
- `MdzArchive.MoveFile(archivePath, oldPath, newPath)`: moves (renames) a file inside an archive in
  one atomic rewrite (mdzip-core#12). The manifest's `entryPoint`, `cover` and `files[].path` follow
  the file when they name it, so moving the main document keeps it the main document. The entry
  keeps its content, timestamp and attributes. The new path must pass the spec's path rules and
  must not name another file, even one that differs only in letter case (`ERR_DUPLICATE_PATH`), or
  a folder (`ERR_PATH_CONFLICT`); a case-only rename of the same file is allowed. `manifest.json`
  can't be moved. Links in Markdown documents aren't rewritten. On failure the archive is
  unchanged.
- `MdzArchive.FindReferences(markdown)`: the images a Markdown document shows and the links it
  makes, as `MdzReference` records in source order. Each has its `Kind` (`Markdown`, `Html` or
  `ReferenceDefinition`), `IsImage`, its `Target` and the target's position as written
  (`TargetStart`, `TargetLength`), so a caller can rewrite targets in place. It reads Markdown
  images and links (`![alt](path)`, `[text](path)`, including `[![badge](b.svg)](url)`), HTML
  `<img src>` and `<a href>`, and reference-style images and links (`![alt][id]`, `[text][id]`,
  and the `[]` and shortcut forms), which are returned as the link reference definition they use
  (`[id]: path "title"`) with the span of its destination, once per definition. A definition is
  an image when at least one image uses it. Definitions follow CommonMark: labels match
  case-insensitively, the first definition wins, a definition can't interrupt a paragraph, and
  footnotes (`[^1]:`) are skipped. Autolinks and bare URLs aren't returned. `FindOrphanedAssets`
  and `Validate` use the images only, so a link to an image file doesn't count as using it.
- `FindOrphanedAssets` and `Validate` count reference-style images, so an image used only through
  a reference definition is no longer reported as orphaned, and a missing one is reported. Core-js
  doesn't read reference-style images yet.
- `Validate` warns about each image a Markdown document uses that isn't in the archive
  (mdzip-core#4), for example `index.md uses image "images/gone.png", which is not in the
  archive.`, with a "Did you mean …?" suggestion when only the letter case differs. Once per image
  per document; web, `data:` and outside-the-archive images aren't checked, nor are images in code
  examples. A warning, not an error: the spec doesn't make a broken image non-conforming. The text
  is the same as core-js's.
- `Validate(archivePath, MdzValidateOptions)`: `CheckImages = false` skips the image check, which
  reads every Markdown file. `OpenWorkspace` skips it, as in core-js, so its validation is
  unchanged.

- The package ships XML documentation (`MDZip.Core.xml` beside the DLL for each target), so
  IntelliSense and other editors show the API's descriptions (mdzip-core#5). Every public type
  and member now has one: the option classes, `ValidationResult` and the manifest model's
  properties were documented for this.

### Changed
- `ListDetailed` now lists stored folder entries as well as files (mdzip-core#7 audit, G2), so an
  empty folder in an archive can be found. A folder row has `IsDirectory = true`, its stored path
  ending in `/` (`docs/`, the form `UpdateFiles` takes in `removals`) and sizes 0. Folders that
  only appear in file paths aren't listed. `List` still lists files only. Code that treats every
  `ListDetailed` row as a file should skip `IsDirectory` rows.
- `ReadText` throws `InvalidDataException` when an entry isn't valid UTF-8 (spec §7.1;
  mdzip-core#7 audit, G3), instead of returning the text with U+FFFD in place of the bad bytes.
  `OpenWorkspace` and `FindOrphanedAssets`, which read documents with it, throw too. `ReadBytes`
  still returns the bytes for a caller that wants to decode them another way. A leading BOM is
  still dropped. `Validate`'s image check skips a document it can't decode.

### Fixed
- Editing an archive no longer drops its folder entries (`name/`), which spec §14.1 says an editor
  must keep. `UpdateFiles`, `AddFile`, `RemoveFile(s)`, `UpdateManifest` and `MoveFile` copy them
  unchanged; name one in `removals` (`"empty/"`) to remove it. Writing or moving a file to a path
  that is a folder entry now throws `ERR_PATH_CONFLICT` instead of dropping the folder
  (mdzip-core#7 audit, G1).
- A `manifest.json` that isn't valid UTF-8 is now invalid (`ERR_MANIFEST_INVALID`), as spec §6.4
  requires. It used to be read with replacement characters and pass validation. This applies to
  every read of an archive's manifest and to a manifest.json a caller supplies when creating or
  updating an archive. A UTF-8 BOM is still accepted (mdzip-core#7 audit, G4).
- `FindOrphanedAssets` (and `OpenWorkspace`'s orphaned-asset analysis) no longer counts image
  syntax inside code as an image (mdzip-core#6). Code spans, fenced code (backticks or tildes)
  and indented code are skipped, so an image shown only in a code example is reported as orphaned,
  and a missing path in a code example is no longer reported as not found. Markdown image syntax
  inside an HTML block is raw HTML and is skipped too, while an `<img src>` there still counts,
  as CommonMark and GitHub render them. This matches core-js 2.1.2 and 2.2.1.

## [2.2.1] - 2026-12-20

### Fixed
- `FindOrphanedAssets` (and `OpenWorkspace`'s orphaned-asset analysis) now reads image links whose
  path contains brackets, such as `![Plan](assets/bed%20layout%20(1).png)`. It used to stop at
  the first `)`, so it reported the picture as not found and counted the real file as orphaned.
  Bare link destinations now follow CommonMark: balanced brackets and backslash-escaped ones
  (`\(`, `\)`) are part of the path. Titles in single quotes or brackets are also accepted
  alongside double-quoted ones.

## [2.2.0] - 2026-12-07

Follows MDZip spec [1.2.2](https://github.com/mdzip-project/mdzip-spec/releases/tag/v1.2.2), which
renames the MIME type to `application/vnd.mdzip+zip`, with `application/vnd.mdzip` as an alias.
The format is unchanged, so archives are the same as before.

### Added
- The format's names on `MdzSpec` (spec §10): `FileExtension` (`mdz`), `MimeType`
  (`application/vnd.mdzip+zip`), `MimeTypeAliases` (`application/vnd.mdzip`, the name before
  spec 1.2.2) and `AppleTypeIdentifier` (`org.mdzip.mdz`).
- `MdzSpec.IsMimeType(mediaType)`: whether a media type names an MDZip archive. It accepts
  either name, in any letter case, with or without parameters such as `; charset=binary`.

### Changed
- `MdzSpec.SpecVersion` is `1.2.2`, so archives the library creates or edits record
  `spec.version` `1.2.2`.
- Spec fixtures synced to `v1.2.2` (the files are unchanged from `v1.2.1`).

## [2.1.0] - 2026-10-26

### Added
- Built-in ZIP-bomb limits (§13.1, issue #9): opening rejects an archive with more than
  100,000 entries, an entry over 1 GiB, more than 4 GiB in total, or an entry over 1 MiB
  compressed more than 1000:1, with `ERR_LIMIT_EXCEEDED`. The limits are public constants on
  `MdzArchive` (`MaxEntries`, `MaxEntryUncompressedBytes`, `MaxTotalUncompressedBytes`,
  `MaxCompressionRatio`) and are not configurable.
- Spec fixtures synced to `v1.2.1`, with tests for T-018 (ZIP-bomb limits).

### Fixed
- Reading an entry whose declared size was smaller than its data returned the first bytes as
  if the entry were intact (issue #10). Every read (`ReadText`, `ReadBytes` and the reads built
  on them, `Extract`, manifest reads and the entry copies in `UpdateFiles`) now stops at the
  declared size and verifies the CRC-32: data past the declared size is `ERR_LIMIT_EXCEEDED`;
  short, mismatched or undecompressable data is `ERR_ZIP_INVALID`. `Extract` deletes a file it
  couldn't write completely.

## [2.0.1] - 2026-10-14

### Fixed
- `UpdateFiles` (and so `AddFile`/`RemoveFile`) and `UpdateManifest` now record the current
  entry point in a manifest that has no `entryPoint`. Before, adding a second root Markdown
  file to such an archive failed with `ERR_ENTRYPOINT_UNRESOLVED`, because discovery became
  ambiguous (§14.1: producers write `entryPoint`; a modification keeps the entry point on the
  same file).

## [2.0.0] - 2026-10-14

Implements MDZip spec **1.2.0** (issue #3) and runs all of its shared fixtures,
synced to the `v1.2.0` tag. A major version because several changes alter
behaviour callers may rely on; see the README's "Spec 1.2.0 behaviour" section.

### Migrating from 1.x
- Path lookups (`HasEntry`, `FindEntry`, `Read*`, `RemoveFile(s)`) are
  case-sensitive. Use the exact stored path; `FindCaseOnlyMatch` can suggest it.
- Every read can throw `ERR_ZIP_ENCRYPTED`, `ERR_ZIP_INVALID`,
  `ERR_DUPLICATE_PATH` or `ERR_PATH_CONFLICT`.
- Archives written by `Create`, `CreateFromFiles`, `BuildArchive`,
  `BuildWorkspace` and the mutation methods always contain `manifest.json`.
- Mutations can throw `ERR_ENTRYPOINT_CHANGED`; set `entryPoint` in the manifest
  to move the entry point on purpose.
- `ReadManifest` leaves out descriptive fields with invalid values instead of
  failing; an invalid manifest throws `ERR_MANIFEST_INVALID` (an
  `InvalidOperationException`), not `JsonException`.
- A manifest `entryPoint` that isn't a Markdown file, or names a missing file,
  is an error: no fallback to `index.md`.
- `spec.name` is written as `mdzip-spec` and `spec.version` as `1.2.0`
  (was `markdownzip-spec` / `1.1.0-draft`); no default `language`.
- Non-Markdown text files keep their line endings when written.

### Added
- `MdzSpec`: `PathProblem`, `EntrySetProblem`, `SamePath`, `FindPath`,
  `IsSupportFile`, `ResolveEntryPoint`, `ParseManifest` (reports duplicate
  members), `CheckManifest`, `ErrorCode`, `PathComparer`.
- `MdzLinks.ResolveLink` (§9.3–9.6: links inside, out of and into archives,
  trust boundary, embeds) and `MdzArchive.ResolveLink`.
- `MdzArchive.ResolveEntryPointStrict`, `ListSpecialFiles`, `FindCaseOnlyMatch`;
  `PathValidator.GetProblem`; `UpdateFiles(..., dropSpecialFiles)`.
- Tests for the shared fixtures: manifest cases (T-012), entry sets (T-013),
  path matching (T-009), link resolution (T-011), round trips (P-004, P-005)
  and the archive cases (T-014, T-015, T-017, P-008); a marker test that the
  fixtures match `SPEC-FIXTURES.json`.

### Changed
- Entry point resolution follows §5.5 (support files set aside; invalid vs.
  missing `entryPoint`; no silent fallback).
- Path validation rejects empty and `.` segments (`ERR_PATH_INVALID`).
- Manifest validation follows §6.4 (critical vs. descriptive fields, RFC 3339
  timestamps, semver.org `spec.version`, `null` is a wrong type).
- Mutations edit the manifest as JSON, so unknown and nested fields survive
  (§6.3); copied entries keep their timestamps and attributes (§14.1).
- Paths are written in NFC.
