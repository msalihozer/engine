param(
    [string]$OutputDir = "$PSScriptRoot\..\test_clips"
)

$ErrorActionPreference = 'Stop'
$ffmpeg = "$PSScriptRoot\..\third_party\ffmpeg\bin\ffmpeg.exe"
if (-not (Test-Path $ffmpeg)) {
    throw "FFmpeg not found at $ffmpeg"
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

function Make-XdcamClip($name, $durationSec, $color, $toneHz) {
    $out = Join-Path $OutputDir $name
    Write-Host "Generating broadcast 1080i50 XDCAM HD422 50Mbps MXF: $out ($durationSec s)..." -ForegroundColor Cyan
    & $ffmpeg -y -hide_banner -loglevel error `
        -f lavfi -i "smptehdbars=size=1920x1080:rate=25" `
        -f lavfi -i "sine=frequency=${toneHz}:sample_rate=48000" `
        -t $durationSec `
        -c:v mpeg2video -profile:v 0 -level:v 2 -pix_fmt yuv422p `
        -b:v 50M -minrate 50M -maxrate 50M -bufsize 17825792 `
        -g 12 -bf 2 -flags +ildct+ilme+cgop -top 1 -sc_threshold 1000000000 `
        -color_primaries bt709 -color_trc bt709 -colorspace bt709 `
        -filter_complex "[1:a]volume=-18dB,asplit=8[a0][a1][a2][a3][a4][a5][a6][a7]" `
        -map 0:v -map "[a0]" -map "[a1]" -map "[a2]" -map "[a3]" -map "[a4]" -map "[a5]" -map "[a6]" -map "[a7]" `
        -c:a pcm_s24le -ar 48000 `
        -timecode "10:00:00:00" `
        -f mxf $out
}

Make-XdcamClip "01_ANA_HABER_JENERIK.mxf" 10 "blue" 1000
Make-XdcamClip "02_REKLAM_SPOT_A.mxf" 8 "green" 800
Make-XdcamClip "03_TANITIM_KLIP_B.mxf" 12 "red" 1200

Write-Host "Sample 1080i50 MXF clips ready in: $OutputDir" -ForegroundColor Green
Get-ChildItem $OutputDir *.mxf | Select-Object Name, Length | Format-Table -AutoSize
