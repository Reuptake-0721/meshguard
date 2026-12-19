[CmdletBinding()]
param(
    [ValidateSet('Start','Stop')][string]$Action = 'Start',
    [ValidateSet('Auto','LlamaCpp','LMStudio')][string]$Backend = 'Auto'
)
$ErrorActionPreference = 'Stop'
$lm = Join-Path $env:USERPROFILE '.lmstudio'
$backends = Join-Path $lm 'extensions\backends'
$folder = Join-Path (Split-Path -Parent $PSScriptRoot) 'MeshGuardReports\Model'
$stateFile = Join-Path $folder 'server.json'
$endpoint = 'http://127.0.0.1:1234'
$alias = 'meshguard'
$pattern = '^Qwen3[._-]?5[-_.]4B[-_.].*Q4_K_M.*\.gguf$'

function Get-MeshGuardArguments([string]$ModelPath) {
    '-m "{0}" -a meshguard --host 127.0.0.1 --port 1234 -c 4096 -np 1 -ngl 99 --reasoning off --no-webui --cors-origins http://127.0.0.1:1234 --sleep-idle-seconds 900' -f $ModelPath
}

function Test-MeshGuardReady {
    try {
        $reply = Invoke-RestMethod -Uri "$endpoint/v1/models" -UseBasicParsing -TimeoutSec 3 -MaximumRedirection 0
        return ($reply.data.id -ccontains $alias)
    } catch { return $false }
}

function Get-MeshGuardOwnedProcess {
    if (-not (Test-Path -LiteralPath $stateFile)) { return }
    $state = Get-Content -LiteralPath $stateFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $process = Get-Process -Id ([int]$state.pid) -ErrorAction SilentlyContinue
    if (-not $process) { return }
    # Pin the process handle before checking its identity so a reused PID cannot be stopped.
    [void]$process.Handle
    $live = Get-CimInstance Win32_Process -Filter ('ProcessId = {0}' -f $process.Id)
    $arguments = Get-MeshGuardArguments $state.model
    $commands = @(('"{0}" {1}' -f $state.exe, $arguments), ('{0} {1}' -f $state.exe, $arguments))
    if ($process.StartTime.ToUniversalTime().Ticks.ToString() -ne $state.startedUtcTicks -or
        $process.Path -ne $state.exe -or $live.ExecutablePath -ne $state.exe -or
        $live.ExecutablePath -notlike "$backends\llama.cpp-*\llama-server.exe" -or
        [IO.Path]::GetFileName($state.model) -notmatch $pattern -or $commands -cnotcontains $live.CommandLine.TrimEnd()) {
        throw '进程身份与启动记录不一致，未操作任何现有服务。'
    }
    return $process
}

function Start-MeshGuardLlama($Server, [string]$ModelPath) {
    $manifest = Get-Content -LiteralPath (Join-Path $Server.DirectoryName 'backend-manifest.json') -Encoding UTF8 -Raw | ConvertFrom-Json
    $vendorPaths = foreach ($name in $manifest.vendor_lib_package_names) {
        $path = Join-Path $backends "vendor\$name"
        if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "缺少运行库目录 $path" }
        $path
    }
    $oldPath = $env:PATH
    try {
        $env:PATH = (@($vendorPaths) + $oldPath) -join ';'
        $start = @{
            FilePath = $Server.FullName
            ArgumentList = (Get-MeshGuardArguments $ModelPath)
            WorkingDirectory = $Server.DirectoryName
            WindowStyle = 'Hidden'
            RedirectStandardOutput = (Join-Path $folder 'stdout.log')
            RedirectStandardError = (Join-Path $folder 'stderr.log')
            PassThru = $true
        }
        $child = Start-Process @start
    } finally { $env:PATH = $oldPath }
    @{
        pid = $child.Id
        startedUtcTicks = $child.StartTime.ToUniversalTime().Ticks.ToString()
        exe = $Server.FullName
        model = $ModelPath
    } | ConvertTo-Json | Set-Content -LiteralPath $stateFile -Encoding UTF8
    return $child
}

function Start-MeshGuardStudio {
    $lms = Join-Path $lm 'bin\lms.exe'
    if (-not (Test-Path -LiteralPath $lms) -or -not (Get-Process -Name 'LM Studio' -ErrorAction SilentlyContinue)) {
        throw '未找到可用的 llama-server。使用完整 LM Studio 时，请先打开应用，再用 -Backend LMStudio 启动。'
    }
    & $lms server start --bind 127.0.0.1 --port 1234
    if ($LASTEXITCODE) { throw 'LM Studio 本地服务启动失败。' }
    & $lms load qwen3.5-4b --identifier meshguard --context-length 4096 --ttl 900 --yes
    if ($LASTEXITCODE) { throw 'LM Studio 加载失败，请确认本机已有 Qwen3.5-4B。' }
    Write-Host '该服务由 LM Studio 管理，请在 LM Studio 内停止。'
}

[void][IO.Directory]::CreateDirectory($folder)
$lock = [IO.File]::Open((Join-Path $folder 'control.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if ($Action -eq 'Stop') {
        $owned = Get-MeshGuardOwnedProcess
        if (-not $owned) { Write-Host '没有本脚本启动的模型进程。其他服务保持不变。'; return }
        $owned.Kill()
        if (-not $owned.WaitForExit(10000)) { throw '进程尚未退出，已保留启动记录。' }
        Remove-Item -LiteralPath $stateFile
        Write-Host '已停止模检官启动的本地模型。'
        return
    }

    if (Test-MeshGuardReady) { Write-Host "模型已就绪 $endpoint/v1/models  ID meshguard（复用现有服务）"; return }
    $owned = Get-MeshGuardOwnedProcess
    if (-not $owned) {
        if (Get-NetTCPConnection -LocalPort 1234 -State Listen -ErrorAction SilentlyContinue) {
            throw '端口 1234 已占用，未发现 meshguard。请确认现有服务中的模型 ID。未停止或替换已有服务。'
        }
        $downloads = Join-Path $lm 'models'
        $settings = Join-Path $lm 'settings.json'
        if (Test-Path -LiteralPath $settings) {
            $custom = (Get-Content -LiteralPath $settings -Encoding UTF8 -Raw | ConvertFrom-Json).downloadsFolder
            if ($custom) { $downloads = $custom }
        }
        $models = @(Get-ChildItem -LiteralPath $downloads -Recurse -File -Filter '*.gguf' -ErrorAction SilentlyContinue | Where-Object { $_.Name -match $pattern })
        $server = Get-ChildItem -LiteralPath $backends -Directory -Filter 'llama.cpp-win-x86_64-nvidia-cuda12-avx2-*' -ErrorAction SilentlyContinue |
            Sort-Object { [version]($_.Name.Split('-')[-1]) } -Descending |
            ForEach-Object { Get-Item -LiteralPath (Join-Path $_.FullName 'llama-server.exe') -ErrorAction SilentlyContinue } |
            Select-Object -First 1
        if ($Backend -ne 'LMStudio' -and $server -and $models.Count -eq 1) {
            Write-Host "加载 $($models[0].Name) …"
            $owned = Start-MeshGuardLlama $server $models[0].FullName
        } elseif ($Backend -eq 'LlamaCpp' -or ($Backend -eq 'Auto' -and $server -and $models.Count -gt 1)) {
            throw '请确认本机有 CUDA 12 版 llama-server 和唯一一份 Qwen3.5-4B Q4_K_M GGUF 模型。'
        } else { Start-MeshGuardStudio }
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    do {
        if ($owned -and $owned.HasExited) { throw "模型进程已退出，请查看 $folder\stderr.log" }
        if (Test-MeshGuardReady) { Write-Host "模型已就绪 $endpoint/v1/models  ID meshguard"; return }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "120 秒内未确认模型就绪。未停止任何服务。日志目录 $folder"
} finally { $lock.Dispose() }
