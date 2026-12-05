[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [string]$Repository,
    [string]$NotesFile,
    [switch]$ValidateOnly
)
$ErrorActionPreference = 'Stop'
$directory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$archives = @(Get-ChildItem -LiteralPath $directory -File -Filter 'SuzuEmojy-Windows-*-win-x64-system-runtime.zip')
if ($archives.Count -ne 1) { throw 'Expected exactly one stable system-runtime ZIP in the package directory.' }
$zip = $archives[0]
if ($zip.Name -cnotmatch '^SuzuEmojy-Windows-(2\.(0|[1-9]\d*)\.(0|[1-9]\d*))-win-x64-system-runtime\.zip$') {
    throw 'Expected a stable three-component version.'
}
$version = $Matches[1]
$checksum = Join-Path $directory ($zip.Name + '.sha256')
$sources = Join-Path $directory 'SuzuEmojy-FFmpeg-sources.tar'
foreach ($asset in @($zip.FullName, $checksum, $sources)) {
    $item = Get-Item -LiteralPath $asset
    if ($item.PSIsContainer -or $item.Length -eq 0 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Invalid release asset: $asset"
    }
}
$expected = ((Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $zip.Name)
if ((Get-Content -Raw -LiteralPath $checksum).Trim() -cne $expected) { throw 'ZIP checksum or filename mismatch.' }
# The package builder copies the corresponding-source tar beside the ZIP.
# Presence/format checks cannot prove a manually substituted tar matches the binary.
$tar = Get-Command tar.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
$entries = @(& $tar.Source -tf $sources)
if ($LASTEXITCODE -ne 0 -or $entries.Count -eq 0) { throw 'Invalid FFmpeg source archive.' }
$requiredEntries = @(
    '^dist/ffmpeg-minimal-downloads/ffmpeg-[^/]+\.tar\.xz$',
    '^dist/ffmpeg-minimal-downloads/libvpx-[^/]+\.tar\.gz$',
    '^dist/ffmpeg-minimal-downloads/zlib-[^/]+\.tar\.xz$',
    '^scripts/build_ffmpeg_minimal\.sh$',
    '^docs/ffmpeg-minimal\.md$',
    '^config\.h$'
)
foreach ($pattern in $requiredEntries) {
    if (!($entries -cmatch $pattern)) { throw "Missing expected FFmpeg source archive entry: $pattern" }
}
Write-Host "Validated v$version ZIP, checksum and FFmpeg source archive."
if ($ValidateOnly) { return }
if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw 'Specify -Repository owner/name.' }
if (-not $NotesFile -or !(Test-Path -LiteralPath $NotesFile -PathType Leaf)) { throw 'Specify -NotesFile.' }
$gh = Get-Command gh -CommandType Application -ErrorAction Stop | Select-Object -First 1
# Keep publication manual, and require a pre-existing matching tag.
& $gh.Source release create "v$version" $zip.FullName $checksum $sources --repo $Repository --draft --verify-tag --title "v$version" --notes-file $NotesFile
if ($LASTEXITCODE -ne 0) { throw 'Could not create the complete draft release; inspect any draft before publication.' }
