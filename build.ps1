# ============================================================
#  AMS 一键构建：编译 → 发布 → 签名
#  用法（在 C:\DSH\AMS 下）：
#     .\build.ps1              正常构建 + 签名
#     .\build.ps1 -Clean       先清掉旧产物（保留 data / 启动器）
#     .\build.ps1 -NoSign      只构建不签名
# ============================================================
param(
    [switch]$Clean,
    [switch]$NoSign
)

$ErrorActionPreference = "Stop"
$root  = $PSScriptRoot
$dist  = Join-Path $root "dist"
$exe   = Join-Path $dist "AMS.exe"
$keep  = @("data", "start.bat", "sign.ps1")

Write-Host ""
Write-Host "AMS build" -ForegroundColor White
Write-Host "输出目录: $dist" -ForegroundColor DarkGray
Write-Host ""

# ---------- 0. 确保没有实例占用 exe ----------
$running = Get-Process AMS -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "[0/4] 结束正在运行的 AMS ..." -ForegroundColor Yellow
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 1200
}

# ---------- 1. 清理 ----------
if ($Clean) {
    Write-Host "[1/4] 清理旧产物（保留 data / start.bat / sign.ps1）" -ForegroundColor Cyan
    if (Test-Path $dist) {
        Get-ChildItem $dist | Where-Object { $keep -notcontains $_.Name } |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
} else {
    Write-Host "[1/4] 跳过清理（加 -Clean 可清）" -ForegroundColor DarkGray
}

# ---------- 2. 发布 ----------
Write-Host "[2/4] dotnet publish ..." -ForegroundColor Cyan
Push-Location $root
try {
    dotnet publish -c Release -r win-x64 --self-contained false -o $dist |
        Select-String "error|错误|->" | ForEach-Object { "      $_" }
    $publishExit = $LASTEXITCODE
} finally {
    Pop-Location
}
if ($publishExit -ne 0) { throw "发布失败：dotnet publish 退出码 $publishExit" }
if (-not (Test-Path $exe)) { throw "发布失败：找不到 $exe" }
$size = [math]::Round((Get-Item $exe).Length / 1KB)
Write-Host "      AMS.exe  $size KB" -ForegroundColor Green

# ---------- 3. 签名 ----------
Write-Host "[3/4] 签名 ..." -ForegroundColor Cyan
if ($NoSign) {
    Write-Host "      跳过（-NoSign）" -ForegroundColor DarkGray
} else {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
            Where-Object { $_.Subject -like "*CN=AMS Studio*" } |
            Select-Object -First 1

    if (-not $cert) {
        Write-Host "      没找到证书，新建一个 ..." -ForegroundColor Yellow
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject "CN=AMS Studio" `
            -KeyUsage DigitalSignature `
            -FriendlyName "AMS Code Signing" `
            -CertStoreLocation "Cert:\CurrentUser\My" `
            -NotAfter (Get-Date).AddYears(5)
        Write-Host "      提示：需要把证书导入受信任根，SmartScreen 才会认（见 sign.ps1）" -ForegroundColor Yellow
    }

    # 时间戳服务偶尔不可达，那就不带时间戳（签名本身仍有效）
    $signed = $false
    try {
        Set-AuthenticodeSignature -FilePath $exe -Certificate $cert `
            -TimestampServer "http://timestamp.digicert.com" -HashAlgorithm SHA256 | Out-Null
        $signed = $true
    } catch {
        try {
            Set-AuthenticodeSignature -FilePath $exe -Certificate $cert -HashAlgorithm SHA256 | Out-Null
            $signed = $true
        } catch {
            Write-Host "      签名失败: $($_.Exception.Message)" -ForegroundColor Red
        }
    }

    if ($signed) {
        $sig = Get-AuthenticodeSignature $exe
        $color = if ($sig.Status -eq "Valid") { "Green" } else { "Yellow" }
        Write-Host "      $($sig.Status)  $($sig.SignerCertificate.Subject)" -ForegroundColor $color
        if ($sig.Status -ne "Valid") {
            Write-Host "      （证书不在受信任根，双击仍可能被 SmartScreen 拦；用 start.bat 启动可绕过）" -ForegroundColor DarkGray
        }
    }
}

# ---------- 4. 刷新图标缓存 ----------
Write-Host "[4/4] 刷新图标缓存 ..." -ForegroundColor Cyan
ie4uinit.exe -show 2>$null

Write-Host ""
Write-Host "完成 " -NoNewline -ForegroundColor Green
Write-Host "$exe"
Write-Host "启动：桌面 AMS 快捷方式，或 $(Join-Path $dist 'start.bat')" -ForegroundColor DarkGray
Write-Host ""
