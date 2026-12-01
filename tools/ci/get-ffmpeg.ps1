# Makes the pinned FFmpeg build available to a CI job: the verified zip in -Dir,
# ffmpeg.exe and ffprobe.exe in -Dir\bin, and SMARTCUT_FFMPEG, SMARTCUT_FFMPEG_ZIP
# and PATH set for the steps that follow. The zip is reused when a cache restored it.
# The build is the one ffmpeg-pin.json (next to this script) names: the same one the app
# installs (FfmpegInstaller.Sources; a test keeps the two equal).
param(
    [Parameter(Mandatory)] [string] $Dir
)
$ErrorActionPreference = 'Stop'
$pin = Get-Content (Join-Path $PSScriptRoot 'ffmpeg-pin.json') -Raw -Encoding utf8 | ConvertFrom-Json
$zip = Join-Path $Dir 'ffmpeg.zip'
$bin = Join-Path $Dir 'bin'
New-Item -ItemType Directory -Force -Path $Dir, $bin | Out-Null

function Test-PinnedZip {
    (Test-Path $zip) -and ((Get-Item $zip).Length -eq [long] $pin.size) -and
        ((Get-FileHash $zip -Algorithm SHA256).Hash -eq $pin.sha256.ToUpperInvariant())
}

if (-not (Test-PinnedZip)) {
    Write-Host "下载 $($pin.url)"
    curl.exe --fail --location --retry 5 --retry-delay 5 --silent --show-error --output $zip $pin.url
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg 下载失败（curl 退出码 $LASTEXITCODE）" }
    if (-not (Test-PinnedZip)) { throw 'FFmpeg 大小或 SHA256 和 ffmpeg-pin.json 里固定的不一致' }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($entry in $archive.Entries) {
        if ($entry.Name -in @('ffmpeg.exe', 'ffprobe.exe')) {
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $bin $entry.Name), $true)
        }
    }
} finally {
    $archive.Dispose()
}
$ffmpeg = Join-Path $bin 'ffmpeg.exe'
& $ffmpeg -hide_banner -version | Select-Object -First 1
"SMARTCUT_FFMPEG=$ffmpeg" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
"SMARTCUT_FFMPEG_ZIP=$zip" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
$bin | Out-File -FilePath $env:GITHUB_PATH -Append -Encoding utf8
