param(
    [ValidateSet("claude", "antigravity", "gemini", "chatgpt", "codex", "ide")]
    [string]$Provider = "ide",

    [ValidateSet("idle", "ready", "thinking", "working", "runningtool", "waitinginput", "done", "error")]
    [string]$State = "working",

    [string]$Headline = "",
    [string]$Message = "Active task",
    [string]$Project = (Split-Path -Leaf (Get-Location)),
    [int]$Port = 47821,
    [string[]]$Run
)

if ($Run -and $Run.Count -gt 0) {
    $hook10 = Join-Path $PSScriptRoot "..\src\TaskbarAgent\bin\Release\net10.0-windows\TaskbarAgent.Hook.exe"
    $hook8  = Join-Path $PSScriptRoot "..\src\TaskbarAgent\bin\Release\net8.0-windows\TaskbarAgent.Hook.exe"
    $hookExe = if (Test-Path $hook10) { $hook10 } elseif (Test-Path $hook8) { $hook8 } else { $null }
    if ($hookExe) {
        & $hookExe --run @Run
        exit $LASTEXITCODE
    }
}

$payload = @{
    provider = $Provider
    state    = $State
    headline = $Headline
    message  = $Message
    project  = $Project
    cwd      = (Get-Location).Path
} | ConvertTo-Json -Compress

try {
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/event" -ContentType "application/json" -Body $payload -TimeoutSec 2 | Out-Null
} catch {
    # Fallback to atomic file inbox if HTTP port is unavailable or sandboxed
    try {
        $inbox = Join-Path $env:LOCALAPPDATA "TaskbarAgent\inbox"
        New-Item -ItemType Directory -Force -Path $inbox | Out-Null
        $id = "$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())_$([Guid]::NewGuid().ToString('N'))"
        $tmp = Join-Path $inbox "$id.tmp"
        $dst = Join-Path $inbox "$id.json"
        Set-Content -Path $tmp -Value $payload -Encoding utf8 -NoNewline
        Move-Item -Path $tmp -Destination $dst -Force
    } catch { }
}
