param([string]$OutputDirectory = "", [string]$Compiler = "gcc")
$ErrorActionPreference = 'Stop'
$suzuRoot = Split-Path -Parent $PSScriptRoot
if (!$OutputDirectory) { $OutputDirectory = Join-Path $suzuRoot 'dist/jbig-decoder' }
$suzuOutput = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$suzuDownloads = (New-Item -ItemType Directory -Force -Path (Join-Path $suzuRoot 'dist/jbig-download')).FullName
$suzuArchive = Join-Path $suzuDownloads 'jbigkit-2.1.tar.gz'
if (!(Test-Path -LiteralPath $suzuArchive)) {
    & curl.exe -fL --retry 2 --max-time 60 'https://www.cl.cam.ac.uk/~mgk25/jbigkit/download/jbigkit-2.1.tar.gz' -o $suzuArchive
    if ($LASTEXITCODE -ne 0) { throw 'Could not download JBIG-KIT.' }
}
if ((Get-FileHash -LiteralPath $suzuArchive).Hash -ne 'DE7106B6BFAF495D6865C7DD7AC6CA1381BD12E0D81405EA81E7F2167263D932') { throw 'Unexpected JBIG-KIT SHA-256.' }
& tar -xf $suzuArchive -C $suzuDownloads
if ($LASTEXITCODE -ne 0) { throw 'Could not extract JBIG-KIT.' }
$suzuSource = Join-Path $suzuDownloads 'jbigkit-2.1/libjbig'
Push-Location -LiteralPath $suzuOutput
try {
    & $Compiler -m64 -std=c11 -O2 -static -shared -s '-Wl,--exclude-all-symbols' "-I$suzuSource" (Join-Path $suzuRoot 'native/jbig/suzu_jbig.c') (Join-Path $suzuSource 'jbig.c') (Join-Path $suzuSource 'jbig_ar.c') -o suzu-jbig.dll
    if ($LASTEXITCODE -ne 0) { throw 'Could not build JBIG decoder.' }
} finally { Pop-Location }
Copy-Item -LiteralPath $suzuArchive -Destination $suzuOutput
Copy-Item -LiteralPath (Join-Path $suzuDownloads 'jbigkit-2.1/COPYING') -Destination (Join-Path $suzuOutput 'JBIG-KIT-COPYING.txt')
Get-Item -LiteralPath (Join-Path $suzuOutput 'suzu-jbig.dll')
