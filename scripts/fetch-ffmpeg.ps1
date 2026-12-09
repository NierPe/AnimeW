param(
    [string]$Destination = "tools"
)

$ErrorActionPreference = "Stop"

$tempRoot = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$zipPath = Join-Path $tempRoot "ffmpeg-release-essentials.zip"
$extractDir = Join-Path $tempRoot "ffmpeg-release-essentials"

Write-Host "Descargando ffmpeg estático..."
$urls = @(
    "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
    "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip"
)
$downloaded = $false
foreach ($u in $urls) {
    try {
        Write-Host "Intentando $u ..."
        Invoke-WebRequest -Uri $u -OutFile $zipPath -UseBasicParsing
        $downloaded = $true
        break
    } catch {
        Write-Warning "Falló ${u}: $($_.Exception.Message)"
    }
}
if (-not $downloaded) {
    throw "No se pudo descargar ffmpeg desde ningún espejo."
}

if (Test-Path $extractDir) {
    Remove-Item $extractDir -Recurse -Force
}
Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

$binDir = Get-ChildItem $extractDir -Directory |
    ForEach-Object { Join-Path $_.FullName "bin" } |
    Where-Object { Test-Path (Join-Path $_ "ffmpeg.exe") } |
    Select-Object -First 1

if (-not $binDir) {
    throw "No se encontró ffmpeg.exe dentro del paquete descargado."
}

New-Item -ItemType Directory -Path $Destination -Force | Out-Null
Copy-Item (Join-Path $binDir "ffmpeg.exe") (Join-Path $Destination "ffmpeg.exe") -Force
Copy-Item (Join-Path $binDir "ffprobe.exe") (Join-Path $Destination "ffprobe.exe") -Force

Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
Remove-Item $extractDir -Recurse -Force -ErrorAction SilentlyContinue

$ffmpeg = Resolve-Path (Join-Path $Destination "ffmpeg.exe")
Write-Host "ffmpeg listo: $ffmpeg"
