[CmdletBinding()]
param(
    [string]$Editor = $env:UNITY_EDITOR,
    [switch]$ManifestOnly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Editor) {
    $Editor = Join-Path $env:ProgramFiles 'Unity\Hub\Editor\2022.3.22f1\Editor\Unity.exe'
}
if (-not (Test-Path -LiteralPath $Editor -PathType Leaf)) {
    throw 'Pass -Editor with the full path to Unity.exe (2022.3.22f1).'
}

$work = Join-Path $root ('Temp\MeshGuardQA-' + [Guid]::NewGuid().ToString('N'))
$assets = Join-Path $work 'Assets'
$packages = Join-Path $work 'Packages'
New-Item -ItemType Directory -Path $assets, $packages | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'Assets\MeshGuard'), (Join-Path $root 'Assets\MeshGuard.meta') -Recurse -Destination $assets
Copy-Item -LiteralPath (Join-Path $root 'ProjectSettings') -Recurse -Destination $work
Copy-Item -LiteralPath (Join-Path $root 'Packages\manifest.json') -Destination $packages
$embedded = Join-Path $root 'Packages\com.whinarn.unitymeshsimplifier'
if (-not $ManifestOnly -and (Test-Path -LiteralPath $embedded)) {
    Copy-Item -LiteralPath $embedded -Recurse -Destination $packages
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'MeshGuardRegression.cs') -Destination (Join-Path $assets 'MeshGuard\Editor')
New-Item -ItemType File -Path (Join-Path $work 'MeshGuardTestOnly') | Out-Null
$log = Join-Path $work 'regression.log'
$arguments = @('-batchmode', '-quit', '-projectPath', ('"{0}"' -f $work),
    '-executeMethod', 'MoJianGuan.MeshGuardRegression.Run', '-logFile', ('"{0}"' -f $log))
Write-Output "Isolated Unity project: $work"
$oldTest = $env:MESHGUARD_TEST_RESULT
$oldVisual = $env:MESHGUARD_VISUAL_RESULT
try {
    $env:MESHGUARD_TEST_RESULT = Join-Path $work 'legacy.json'
    $env:MESHGUARD_VISUAL_RESULT = Join-Path $work 'visual.json'
    $process = Start-Process -FilePath $Editor -ArgumentList $arguments -WindowStyle Hidden -PassThru
} finally {
    $env:MESHGUARD_TEST_RESULT = $oldTest
    $env:MESHGUARD_VISUAL_RESULT = $oldVisual
}
if (-not $process.WaitForExit(300000)) {
    throw "Unity has not exited in 300 s (PID $($process.Id)). Check $log"
}
$markers = Select-String -LiteralPath $log -Pattern '^MESHGUARD_' | ForEach-Object { $_.Line }
$markers
if ($process.ExitCode -ne 0 -or -not ($markers -match '^MESHGUARD_REGRESSION_PASS ')) {
    throw "Regression failed (exit $($process.ExitCode)). Check $log"
}
Write-Output "Reports: $work\Regression"
