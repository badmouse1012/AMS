# ============================================================
#  生成 GitHub Release 用的自包含 zip
#  用法：在项目根目录执行  .\make-release.ps1 -Tag v0.1beta
#  产物：release\AMS-<Tag>-win-x64.zip
#  自包含发布：用户无需安装 .NET 10 Runtime
# ============================================================
param(
    [Parameter(Mandatory = $true)][string]$Tag
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$release = Join-Path $root "release"
$stage = Join-Path $env:TEMP "AMS-release-$Tag"
$zip = Join-Path $release "AMS-$Tag-win-x64.zip"

Write-Host "清理暂存目录 ..." -ForegroundColor Cyan
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $release, $stage | Out-Null

Write-Host "dotnet publish (self-contained) ..." -ForegroundColor Cyan
dotnet publish -c Release -r win-x64 --self-contained true -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败：退出码 $LASTEXITCODE" }

Copy-Item (Join-Path $root "README.md") $stage -Force
Copy-Item (Join-Path $root "LICENSE") $stage -Force

Write-Host "压缩 ..." -ForegroundColor Cyan
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -CompressionLevel Optimal
Remove-Item $stage -Recurse -Force

$mb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "完成: $zip ($mb MB)" -ForegroundColor Green
