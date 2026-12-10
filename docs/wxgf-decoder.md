# WXGF decoding

WXGF contains separately length-delimited HEVC color and JBIG opacity records.
It is not an Annex-B file: its dimensions and opacity payload can contain false
start codes. Strip the container records, decode the color stream, then combine
each displayed frame with its own opacity plane and container duration. Empty
color records do not mean the displayed frame or its opacity can be discarded.
Palette mode low bits `1` (256 colors) include a per-frame palette selector;
low bits `3` (128 colors) do not. Version 2 durations are milliseconds in the
nonextended layout; only the extended layout uses 10 ms units. Confusing either
field shifts subsequent record lengths or changes playback speed.
The optional checksum footer is not another frame. Single-frame WXGF is saved
as PNG, animated WXGF as GIF using the existing transparent GIF encoder.

`scripts/build_jbig_decoder.ps1` builds `suzu-jbig.dll` from the pinned upstream
JBIG-KIT 2.1 source archive, SHA-256
`de7106b6bfaf495d6865c7dd7ac6ca1381bd12e0d81405ea81e7f2167263d932`.
The source is from https://www.cl.cam.ac.uk/~mgk25/jbigkit/ .
JBIG-KIT is Copyright 1995-2014 Markus Kuhn, licensed GPL-2.0-or-later;
SuzuEmojy's GPL-3.0 distribution uses the later-version option. The Windows
build includes the upstream source archive and COPYING alongside the DLL.
The adapter source is `native/jbig/suzu_jbig.c`; no WeChat DLL is distributed
or needed for this image conversion. Existing FFmpeg decodes only HEVC color.

Local diagnostic media remains under ignored `dist/` directories. Do not commit
WeChat media, account paths, messages or keys. `--wechat-format-replay` exercises
drag import, duplicate import, encrypted-cache scanning, detail and export, and
compares decoded opacity pixels and the GIF timeline to the source records.

Native emoji drops also supply the original sent-file MD5 as `ResourceId`.
Before reading or transcoding the WXGF payload, `WeChatOriginalMatch` compares
that ID with actual library file bytes and existing current-revision Windows
GIF send-cache bytes. An exact unique match stages the unchanged original for
the ordinary import/deduplication/category pipeline. It does not rewrite library
hashes, infer identity from display names, generate send caches, or merge by
visual similarity. Distinct originals sharing a lossy send cache are ambiguous
and continue through normal decoding. Hash memoization is file-revision-aware
and confined to the service lifetime; changed source files cannot reuse stale
send caches. Without a matching original or send cache, conversion is still
necessary and cannot reconstruct the original GIF bytes from lossy WXGF.

Standard WPF file/bitmap drops are not intercepted for account resolution or
cache decryption. When the warm current message also provides a unique original
resource ID, that identity is attached to the single standard import command;
the context is cleared immediately after the synchronous OLE Drop returns.
Missing IDs and unmatched IDs keep ordinary image import. Matched originals use
their existing byte identity in shared ingest, including historical one-frame
GIFs which otherwise clean to PNG. Mixed private batches still commit once.
Opt-in drag diagnostics report each identity decision and before/after payload
format, byte length and MD5, without media bytes or keys.

`--wechat-original-replay <repo> <pairs> <output>` checks local original GIF /
WXGF pairs against an isolated library: each return must be skipped as a
duplicate, retain its original bytes, and apply the target category without
reading or decrypting WeChat data. The sample pairs stay outside Git.
`--wechat-original-existing-replay <repo> <pairs> <library-copy> <output>` does
the same using an existing disposable library copy without seeding originals.
It skips missing originals explicitly and never repairs or changes the source
library. Both replay modes cover private drops and standard import with identity.

Android static images need a separate exact identity: Android Suzu converts a
static PNG/JPEG/WebP to a one-frame GIF before sending it. That GIF's MD5 is
neither the original PNG MD5 nor the MD5 of WeChat's lossy WXGF/PNG return.
`AndroidStaticGifIdentity` reproduces Android's reserve-color selection,
NeuQuant training/mapping, transparency remapping and 254-byte LZW subblocks.
The Windows sender and historical v1 identities are unchanged. Once a private
one-frame WXGF has been decrypted, or a standard file supplies static dimensions,
`WeChatOriginalMatch` reconstructs only same-size static candidates and requires
the generated GIF MD5 to equal the native resource ID. A returned one-frame GIF
also supplies dimensions, but existing GIF originals are never reencoded as
Android static candidates. Different source files producing the same lossy GIF
are ambiguous and do not select an arbitrary source.

Candidate dimensions and generated identities are cached by absolute source path
and file revision for this service lifetime. Nothing is written to the original
files or historical hash indexes. There is no dependency on an Android send-cache
file, no entire-library transcoding, and no perceptual identity inference. Missing
native IDs, absent originals and unmatched encoder outputs use normal import.
Decoder/color-space differences across platforms can prevent an exact match;
they never authorize approximate merging.

`--wechat-android-static-replay <repo> <original> <returned> <resource-id> <output>`
requires the reconstructed sent GIF to have the actual captured ID, then verifies
private WXGF, standard PNG and untranscoded standard GIF imports against an
isolated original. It checks duplicate counts, categories, unchanged originals,
ordinary import without identity, and cold/warm matching of the existing library
read-only. `--wechat-android-existing-replay` accepts the same arguments plus a
disposable library copy, verifies real shared ingest there, and hashes all
preexisting image files before/after. Never pass a formal user library to this
write-capable replay. Media, captured IDs and account data remain outside Git.
