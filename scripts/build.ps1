param(
    [switch]$EnableAja,
    [switch]$EnableDeckLink,
    [switch]$SkipUI,
    [switch]$RunTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tc = "$env:USERPROFILE\.local\broadcast-toolchain"

# Add portable toolchain to PATH if present (falls back to system MSVC/CMake/dotnet on build servers)
foreach ($p in @("$tc\cmake\bin", "$tc\ninja", "$tc\llvm-mingw\bin", "$tc\dotnet")) {
    if (Test-Path $p) { $env:PATH = "$p;$env:PATH" }
}

$buildDir = Join-Path $root "build"
$cmakeArgs = @("-S", $root, "-B", $buildDir, "-DCMAKE_BUILD_TYPE=Release")

if (Get-Command ninja -ErrorAction SilentlyContinue) {
    $cmakeArgs += @("-G", "Ninja")
}
if ((Get-Command clang++ -ErrorAction SilentlyContinue) -and -not (Get-Command cl -ErrorAction SilentlyContinue)) {
    $cmakeArgs += @("-DCMAKE_CXX_COMPILER=clang++")
}
if ($EnableAja) { $cmakeArgs += "-DENABLE_AJA=ON" }
if ($EnableDeckLink) { $cmakeArgs += "-DENABLE_DECKLINK=ON" }

Write-Host "=== Configuring C++20 Broadcast Engine ===" -ForegroundColor Cyan
cmake @cmakeArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== Building C++20 Broadcast Engine ===" -ForegroundColor Cyan
cmake --build $buildDir --parallel
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($RunTests) {
    Write-Host "=== Running Broadcast Engine Verification Suite ===" -ForegroundColor Cyan
    & (Join-Path $buildDir "BroadcastEngineTests.exe")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (-not $SkipUI) {
    $uiProj = Join-Path $root "ui\BroadcastControlUI\BroadcastControlUI.csproj"
    if (Test-Path $uiProj) {
        Write-Host "=== Building C# (.NET 8) WPF BroadcastControlUI ===" -ForegroundColor Cyan
        dotnet build $uiProj -c Release
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

Write-Host "=== BUILD SUCCESSFUL ===" -ForegroundColor Green
