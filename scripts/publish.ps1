param(
    [switch]$SelfContained,
    [string]$OutputDir = "dist\win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\MCPilotUI.App\MCPilotUI.App.csproj"
$resolvedOut = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repoRoot $OutputDir }
$selfContainedFlag = if ($SelfContained.IsPresent) { "true" } else { "false" }

Write-Host "Publishing MCPilotUI (win-x64, SelfContained=$selfContainedFlag) to $resolvedOut ..."

if (Test-Path $resolvedOut) {
    Remove-Item -LiteralPath $resolvedOut -Recurse -Force
}
New-Item -ItemType Directory -Path $resolvedOut -Force | Out-Null

& dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained $selfContainedFlag `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:PublishTrimmed=false `
    -p:DebugType=none `
    -o $resolvedOut

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Get-ChildItem -LiteralPath $resolvedOut -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force

$exePath = Join-Path $resolvedOut "MCPilotUI.exe"
if (-not (Test-Path $exePath)) {
    throw "Expected output executable was not produced: $exePath"
}

$sha = [System.Security.Cryptography.SHA256]::Create()
try {
    $fs = [System.IO.File]::OpenRead($exePath)
    try {
        $hashBytes = $sha.ComputeHash($fs)
    } finally {
        $fs.Dispose()
    }
} finally {
    $sha.Dispose()
}

$hash = ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
$shaFile = "$exePath.sha256"
[System.IO.File]::WriteAllText($shaFile, "$hash  MCPilotUI.exe`n", (New-Object System.Text.UTF8Encoding($false)))

$sizeMb = [Math]::Round((Get-Item $exePath).Length / 1MB, 2)
Write-Host "Published: $exePath ($sizeMb MB)"
Write-Host "SHA-256:   $hash ($shaFile)"
