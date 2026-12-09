param(
    [ValidateSet("claude", "gemini", "chatgpt", "codex", "ide")]
    [string]$Provider = "ide",

    [ValidateSet("idle", "ready", "thinking", "working", "runningtool", "waitinginput", "done", "error")]
    [string]$State = "working",

    [string]$Headline = "",
    [string]$Message = "Active task",
    [string]$Project = (Split-Path -Leaf (Get-Location)),
    [int]$Port = 47821
)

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
    # TaskbarAgent not running; exit silently so hooks never disrupt CLI workflows.
}
