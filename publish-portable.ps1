param(
    [ValidateSet("win-x86", "win-x64", "all")]
    [string]$Runtime = "win-x86",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not $SkipTests) {
    Write-Host "Running unit tests..." -ForegroundColor Cyan
    dotnet test "$root\SendReceipt.slnx" -c Release
    if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
}

$runtimes = if ($Runtime -eq "all") { @("win-x86", "win-x64") } else { @($Runtime) }

foreach ($rid in $runtimes) {
    $outDir = Join-Path $root "dist\$rid"
    if (Test-Path $outDir) {
        Remove-Item $outDir -Recurse -Force
    }

    Write-Host "Publishing self-contained single-file SendReceipt.exe for $rid..." -ForegroundColor Cyan
    dotnet publish "$root\SendReceipt\SendReceipt.csproj" `
        -c Release `
        -r $rid `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:PublishReadyToRun=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=embedded `
        -o $outDir

    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $rid." }

    New-Item -ItemType Directory -Force (Join-Path $outDir "SENT RECEIPTS") | Out-Null
    New-Item -ItemType Directory -Force (Join-Path $root "SENT RECEIPTS") | Out-Null

    $exePath = Join-Path $outDir "SendReceipt.exe"
    $sizeMb = [Math]::Round((Get-Item $exePath).Length / 1MB, 2)
    Write-Host "Published standalone EXE: $exePath ($sizeMb MB)" -ForegroundColor Green
}
