# 从「千问生成的透明 webm」重新导出启动动画帧序列
# 用法： .\make-frames.ps1
#   可选： .\make-frames.ps1 -Source "D:\path\to\other.webm"
param(
    [string]$Source = "D:\Documents\qwen-agent\pp7hvuwjyv\default\合成6_透明背景.webm",
    [string]$Ffmpeg = "C:\DSH\_tmp_ff\ffmpeg.exe",
    [double]$Start = 1.2,
    [double]$Duration = 3.2,
    [int]$Fps = 24,
    [int]$Width = 930
)

$ErrorActionPreference = "Stop"
$outDir = Join-Path $PSScriptRoot "app\splashframes"

if (-not (Test-Path $Ffmpeg)) { throw "找不到 ffmpeg: $Ffmpeg" }
if (-not (Test-Path $Source)) { throw "找不到源视频: $Source" }

Write-Host "清理旧帧 ..." -ForegroundColor Cyan
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

Write-Host "导出 $Width 宽 / $Fps fps ..." -ForegroundColor Cyan
# -c:v libvpx-vp9 解码，才能拿到 VP9 的 alpha 辅助流
& $Ffmpeg -y -hide_banner -loglevel error `
    -c:v libvpx-vp9 `
    -ss $Start -t $Duration -i $Source `
    -vf "fps=$Fps,scale=$Width:-2,format=rgba" `
    -pix_fmt rgba `
    "$outDir\f%03d.png"

$frames = Get-ChildItem $outDir -Filter *.png
$mb = [math]::Round((($frames | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host "完成：$($frames.Count) 帧，共 $mb MB" -ForegroundColor Green
Write-Host "接着跑 .\build.ps1 重新打包" -ForegroundColor Gray
