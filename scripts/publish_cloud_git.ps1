param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'

# Git for Windows x64, HTTPS/Schannel only. No shell, credential manager, LFS, or user config.
$gitCommand = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$gitRoot = Split-Path -Parent (Split-Path -Parent $gitCommand)
$mingw = Join-Path $gitRoot 'mingw64'
$target = New-Item -ItemType Directory -Force -Path (Join-Path $Destination 'git')
foreach ($name in @('git.exe','libiconv-2.dll','libintl-8.dll','libpcre2-8-0.dll','libwinpthread-1.dll',
    'zlib1.dll','libcurl-4.dll','libbrotlidec.dll','libbrotlicommon.dll','libidn2-0.dll','libpsl-5.dll',
    'libssh2-1.dll','libzstd.dll','libunistring-5.dll')) {
    Copy-Item -LiteralPath (Join-Path $mingw "bin/$name") -Destination $target.FullName
}
Copy-Item -LiteralPath (Join-Path $mingw 'libexec/git-core/git-remote-https.exe') -Destination $target.FullName
$version = & $gitCommand --version
$notices = @("$version", "https://github.com/git-for-windows/git/releases", (Get-Content -LiteralPath (Join-Path $gitRoot 'LICENSE.txt') -Raw))
foreach ($dependency in @('brotli','curl','gettext-runtime','libiconv','libpsl','libssh2','libunistring','libwinpthread','pcre2','zlib','zstd')) {
    foreach ($license in Get-ChildItem -LiteralPath (Join-Path $mingw "share/licenses/$dependency") -File -Recurse) {
        $notices += "$dependency / $($license.Name)"
        $notices += Get-Content -LiteralPath $license.FullName -Raw -Encoding UTF8
    }
}
[IO.File]::WriteAllLines((Join-Path $target.FullName 'LICENSE.txt'), [string[]]$notices, [Text.Encoding]::UTF8)
