<#
    发布 VisionFlow NuGet 包（V1.0）到 nuget.org 或私有源。

    用法：
      1) 在 https://www.nuget.org/account/apikeys 创建 API Key（Scope 选 Push new packages and package versions，Glob 填 VisionFlow.*）
      2) 设置环境变量后执行：
           $env:NUGET_API_KEY = "你的Key"
           .\publish-nuget.ps1
      3) 也可直接传参：
           .\publish-nuget.ps1 -ApiKey "你的Key"

    可选参数：
      -Source       目标源，默认 nuget.org v3 索引
      -Directory    包目录，默认 artifacts\nuget
      -SkipDuplicate 忽略已存在的版本（便于重复执行）
#>
param(
    [string]$ApiKey = $env:NUGET_API_KEY,
    [string]$Source = "https://api.nuget.org/v3/index.json",
    [string]$Directory = "",
    [switch]$SkipDuplicate
)

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Directory)) {
    $Directory = Join-Path $PSScriptRoot "artifacts\nuget"
}

if ([string]::IsNullOrWhiteSpace($ApiKey)) {
    Write-Host "未检测到 NuGet API Key（-ApiKey 或环境变量 NUGET_API_KEY）。" -ForegroundColor Yellow
    Write-Host "请先到 https://www.nuget.org/account/apikeys 创建 Key，然后重新执行本脚本。" -ForegroundColor Yellow
    exit 1
}

if (-not (Test-Path $Directory)) {
    Write-Host "包目录不存在：$Directory" -ForegroundColor Red
    exit 1
}

$packages = Get-ChildItem -Path $Directory -Filter *.nupkg |
    Where-Object { $_.Name -notlike "*.symbols.nupkg" } |
    Sort-Object Name

if ($packages.Count -eq 0) {
    Write-Host "在 $Directory 下没有找到 .nupkg 文件，请先执行打包。" -ForegroundColor Red
    exit 1
}

Write-Host "准备发布 $($packages.Count) 个包到 $Source" -ForegroundColor Cyan

$failed = 0
foreach ($package in $packages) {
    Write-Host "推送 $($package.Name) ..." -ForegroundColor Cyan
    $arguments = @("nuget", "push", $package.FullName, "--api-key", $ApiKey, "--source", $Source)
    if ($SkipDuplicate) {
        $arguments += "--skip-duplicate"
    }

    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        $failed++
        Write-Host "推送失败：$($package.Name)（退出码 $LASTEXITCODE）" -ForegroundColor Red
    }
}

if ($failed -eq 0) {
    Write-Host "全部发布完成。" -ForegroundColor Green
    exit 0
}

Write-Host "有 $failed 个包发布失败。" -ForegroundColor Red
exit 1