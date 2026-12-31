[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$ProjectPath = Join-Path $RepoRoot 'src\GeminiQuotaOverlay\GeminiQuotaOverlay.csproj'
$ReleaseDir = Join-Path $RepoRoot 'release'
$ExePath = Join-Path $ReleaseDir 'GeminiQuotaOverlay.exe'

if (-not (Test-Path $ProjectPath)) {
    throw "Project file not found: $ProjectPath"
}

Write-Host '[1/4] Stopping running GeminiQuotaOverlay instance (official Gemini.exe untouched)...'
$overlayProcs = @(Get-CimInstance Win32_Process -Filter "Name='GeminiQuotaOverlay.exe'" -ErrorAction SilentlyContinue)
foreach ($op in $overlayProcs) {
    $proc = Get-Process -Id $op.ProcessId -ErrorAction SilentlyContinue
    if ($proc) {
        $closed = $proc.CloseMainWindow()
        if (-not $closed -or -not $proc.WaitForExit(3000)) {
            Stop-Process -Id $op.ProcessId -ErrorAction SilentlyContinue
            $proc.WaitForExit(5000) | Out-Null
        }
    }
}

$dataMarker = Join-Path $RepoRoot 'data\webview2'
for ($i = 0; $i -lt 16; $i++) {
    $remOverlay = @(Get-CimInstance Win32_Process -Filter "Name='GeminiQuotaOverlay.exe'" -ErrorAction SilentlyContinue)
    $remWv = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf($dataMarker, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 })
    if ($remOverlay.Count -eq 0 -and $remWv.Count -eq 0) {
        break
    }
    Start-Sleep -Milliseconds 500
}

Write-Host "[2/4] Publishing Release (win-x64, framework-dependent) to $ReleaseDir ..."
dotnet publish $ProjectPath -c Release -r win-x64 --self-contained false -o $ReleaseDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Get-ChildItem -Path $ReleaseDir -Include '*.pdb', '*.xml' -File -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

if (-not (Test-Path $ExePath)) {
    throw "Published executable not found: $ExePath"
}

Write-Host "[3/4] Launching $ExePath detached via Win32_Process.Create ..."
$launchResult = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
    CommandLine      = "`"$ExePath`""
    CurrentDirectory = $ReleaseDir
}
if ($launchResult.ReturnValue -ne 0) {
    throw "Win32_Process.Create failed with ReturnValue=$($launchResult.ReturnValue)"
}

Start-Sleep -Seconds 3

Write-Host '[4/4] Verifying running instance...'
$running = @(Get-CimInstance Win32_Process -Filter "Name='GeminiQuotaOverlay.exe'" -ErrorAction SilentlyContinue)
if ($running.Count -ne 1) {
    throw "Expected 1 running GeminiQuotaOverlay.exe instance, found $($running.Count)."
}

$active = $running[0]
if (-not [string]::Equals($active.ExecutablePath, $ExePath, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Running executable path mismatch. Expected '$ExePath', got '$($active.ExecutablePath)'."
}

Write-Host ("Success: PID={0}, Path={1}" -f $active.ProcessId, $active.ExecutablePath)
