[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$Version,

    [Parameter(Mandatory = $false)]
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'

$Version = $Version.Trim()
if ($Version -match '[\\/:*?"<>|\s]') {
    throw "Invalid Version value: '$Version'"
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$ProjectPath = Join-Path $RepoRoot 'src\GeminiQuotaOverlay\GeminiQuotaOverlay.csproj'
if (-not (Test-Path $ProjectPath)) {
    throw "Project file not found: $ProjectPath"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot 'dist'
} elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path (Get-Location).Path $OutputDir
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$OutputDir = (Resolve-Path -Path $OutputDir).Path

Add-Type -AssemblyName System.IO.Compression.FileSystem

$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("gemini-quota-overlay-pkg-" + [Guid]::NewGuid().ToString('N'))
$StandaloneDir = Join-Path $TempRoot 'standalone'
$FrameworkDir = Join-Path $TempRoot 'framework-dependent'

$StandaloneZipName = "GeminiQuotaOverlay-$Version-win-x64-standalone.zip"
$FrameworkZipName = "GeminiQuotaOverlay-$Version-win-x64-framework-dependent.zip"
$StandaloneZipPath = Join-Path $OutputDir $StandaloneZipName
$FrameworkZipPath = Join-Path $OutputDir $FrameworkZipName
$SumsPath = Join-Path $OutputDir 'SHA256SUMS.txt'

function Publish-And-Zip {
    param(
        [string]$SelfContainedArg,
        [string]$StagingDir,
        [string]$ZipPath,
        [string]$Label
    )

    New-Item -ItemType Directory -Path $StagingDir -Force | Out-Null
    Write-Host "Publishing $Label (win-x64, self-contained=$SelfContainedArg)..."
    dotnet publish $ProjectPath -c Release -r win-x64 --self-contained $SelfContainedArg -o $StagingDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish ($Label) failed with exit code $LASTEXITCODE"
    }

    # Remove debug symbols and XML doc comments
    Get-ChildItem -Path $StagingDir -Include '*.pdb', '*.xml' -File -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

    if (Test-Path $ZipPath) {
        Remove-Item -Path $ZipPath -Force
    }

    Write-Host "Creating archive: $ZipPath"
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $StagingDir,
        $ZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )
}

try {
    Publish-And-Zip -SelfContainedArg 'true' -StagingDir $StandaloneDir -ZipPath $StandaloneZipPath -Label 'standalone'
    Publish-And-Zip -SelfContainedArg 'false' -StagingDir $FrameworkDir -ZipPath $FrameworkZipPath -Label 'framework-dependent'

    $archivePaths = @($StandaloneZipPath, $FrameworkZipPath)
    $sumLines = New-Object System.Collections.Generic.List[string]
    foreach ($zip in $archivePaths) {
        $hash = (Get-FileHash -Path $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        $name = Split-Path -Leaf $zip
        $sumLines.Add("$hash  $name")
    }

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($SumsPath, ($sumLines -join "`n") + "`n", $utf8NoBom)

    Write-Host ''
    Write-Host 'Release artifacts created:'
    foreach ($zip in $archivePaths) {
        $info = Get-Item -Path $zip
        Write-Host ("  {0} ({1:N2} MB)" -f $info.Name, ($info.Length / 1MB))
    }
    Write-Host "  SHA256SUMS.txt"
}
finally {
    if (Test-Path $TempRoot) {
        Remove-Item -Path $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
