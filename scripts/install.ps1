<#
.SYNOPSIS
Instala o Taskbar Agent em uma pasta estável (%LocalAppData%\TaskbarAgent\app),
cria atalho no Menu Iniciar e opcionalmente ativa início com o Windows.
#>
[CmdletBinding()]
param(
    [switch]$StartWithWindows,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'

$installDir = Join-Path $env:LOCALAPPDATA "TaskbarAgent\app"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir

# Pause hook auto-wake briefly while replacing binaries so Hook.exe never races the installer
$dataDir = Join-Path $env:LOCALAPPDATA "TaskbarAgent"
New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
Set-Content -Path (Join-Path $dataDir "autowake.lock") -Value "installing" -NoNewline

# Stop any running instance cleanly before replacing binaries
Stop-Process -Name TaskbarAgent -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

# Resolve source binaries: either portable zip beside script or freshly compiled Release build
$sourceDir = $null
if (Test-Path (Join-Path $scriptDir "TaskbarAgent.exe")) {
    $sourceDir = $scriptDir
} else {
    $sln = Join-Path $repoRoot "TaskbarAgent.sln"
    if (Test-Path $sln) {
        Write-Host "Compilando Taskbar Agent em Release..." -ForegroundColor Cyan
        dotnet build $sln -c Release --nologo
        $net10 = Join-Path $repoRoot "src\TaskbarAgent\bin\Release\net10.0-windows"
        $net8  = Join-Path $repoRoot "src\TaskbarAgent\bin\Release\net8.0-windows"
        if (Test-Path (Join-Path $net10 "TaskbarAgent.exe")) { $sourceDir = $net10 }
        elseif (Test-Path (Join-Path $net8 "TaskbarAgent.exe")) { $sourceDir = $net8 }
    }
}

if (-not $sourceDir) {
    throw "Não foi possível localizar TaskbarAgent.exe para instalar."
}

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Copy-Item (Join-Path $sourceDir "*") -Destination $installDir -Recurse -Force

$exePath = Join-Path $installDir "TaskbarAgent.exe"
$hookPath = Join-Path $installDir "TaskbarAgent.Hook.exe"

# Create Start Menu shortcut
try {
    $startMenu = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
    $lnkPath = Join-Path $startMenu "Taskbar Agent.lnk"
    $ws = New-Object -ComObject WScript.Shell
    $sc = $ws.CreateShortcut($lnkPath)
    $sc.TargetPath = $exePath
    $sc.WorkingDirectory = $installDir
    $sc.Description = "Taskbar Agent — Dynamic Island minimalista na barra de tarefas"
    $sc.Save()
    Write-Host "Atalho criado no Menu Iniciar." -ForegroundColor Green
} catch {
    Write-Warning "Não foi possível criar atalho no Menu Iniciar: $_"
}

if ($StartWithWindows) {
    Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "TaskbarAgent" -Value "`"$exePath`""
    Write-Host "Início automático com o Windows ativado." -ForegroundColor Green
}

Write-Host "Taskbar Agent instalado em: $installDir" -ForegroundColor Green
Write-Host "Hook helper estável:        $hookPath" -ForegroundColor DarkGray

if (-not $NoLaunch) {
    Start-Process -FilePath $exePath -WorkingDirectory $installDir
}
