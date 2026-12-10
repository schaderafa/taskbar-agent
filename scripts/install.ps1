<#
.SYNOPSIS
Instala o Taskbar Agent em %LocalAppData%\TaskbarAgent\app, cria atalho no Menu Iniciar,
conecta hooks de agentes detectados e opcionalmente ativa início com o Windows.
Funciona tanto localmente no repositório quanto via 1-linha:
  irm https://raw.githubusercontent.com/schaderafa/taskbar-agent/main/scripts/install.ps1 | iex
#>
[CmdletBinding()]
param(
    [switch]$StartWithWindows,
    [switch]$ConnectHooks,
    [string]$ReplaceNotifications = "",
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'

$dataDir = Join-Path $env:LOCALAPPDATA "TaskbarAgent"
$installDir = Join-Path $dataDir "app"
$lockFile = Join-Path $dataDir "autowake.lock"
$scriptDir = if ($MyInvocation.MyCommand.Path) { Split-Path -Parent $MyInvocation.MyCommand.Path } else { $null }
$repoRoot = if ($scriptDir) { Split-Path -Parent $scriptDir } else { $null }

New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
Set-Content -Path $lockFile -Value "installing" -NoNewline

$tempExtract = $null
try {
    Stop-Process -Name "TaskbarAgent", "TaskbarAgent.Hook" -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 350

    # 1. Resolve source binaries (beside script, local repo build, or latest GitHub Release ZIP)
    $sourceDir = $null
    if ($scriptDir -and (Test-Path (Join-Path $scriptDir "TaskbarAgent.exe"))) {
        $sourceDir = $scriptDir
    } elseif ($repoRoot -and (Test-Path (Join-Path $repoRoot "TaskbarAgent.sln"))) {
        Write-Host "Compilando Taskbar Agent em Release..." -ForegroundColor Cyan
        dotnet build (Join-Path $repoRoot "TaskbarAgent.sln") -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "Falha ao compilar TaskbarAgent.sln" }
        $net10 = Join-Path $repoRoot "src\TaskbarAgent\bin\Release\net10.0-windows"
        $net8  = Join-Path $repoRoot "src\TaskbarAgent\bin\Release\net8.0-windows"
        if (Test-Path (Join-Path $net10 "TaskbarAgent.exe")) { $sourceDir = $net10 }
        elseif (Test-Path (Join-Path $net8 "TaskbarAgent.exe")) { $sourceDir = $net8 }
    } else {
        Write-Host "Baixando última versão do Taskbar Agent no GitHub Releases..." -ForegroundColor Cyan
        $release = Invoke-RestMethod -Uri "https://api.github.com/repos/schaderafa/taskbar-agent/releases/latest" -Headers @{ "User-Agent" = "TaskbarAgent-Installer" }
        $zipAsset = $release.assets | Where-Object { $_.name -like "*.zip" } | Select-Object -First 1
        if (-not $zipAsset) { throw "Nenhum pacote portátil (.zip) encontrado na última Release." }
        $tempExtract = Join-Path ([System.IO.Path]::GetTempPath()) ("TaskbarAgent_Install_" + [Guid]::NewGuid().ToString("N"))
        $zipPath = Join-Path $tempExtract "TaskbarAgent.zip"
        New-Item -ItemType Directory -Path $tempExtract -Force | Out-Null
        Invoke-WebRequest -Uri $zipAsset.browser_download_url -OutFile $zipPath -UseBasicParsing
        Expand-Archive -Path $zipPath -DestinationPath (Join-Path $tempExtract "app") -Force
        $sourceDir = Join-Path $tempExtract "app"
    }

    if (-not $sourceDir -or -not (Test-Path (Join-Path $sourceDir "TaskbarAgent.exe"))) {
        throw "Não foi possível localizar TaskbarAgent.exe para instalar."
    }

    New-Item -ItemType Directory -Path $installDir -Force | Out-Null
    Copy-Item (Join-Path $sourceDir "*") -Destination $installDir -Recurse -Force

    $exePath = Join-Path $installDir "TaskbarAgent.exe"
    $hookPath = Join-Path $installDir "TaskbarAgent.Hook.exe"

    # 2. Create Start Menu shortcut with official embedded icon
    try {
        $startMenu = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
        $lnkPath = Join-Path $startMenu "Taskbar Agent.lnk"
        $ws = New-Object -ComObject WScript.Shell
        $sc = $ws.CreateShortcut($lnkPath)
        $sc.TargetPath = $exePath
        $sc.WorkingDirectory = $installDir
        $sc.IconLocation = "$exePath,0"
        $sc.Description = "Taskbar Agent — Dynamic Island minimalista na barra de tarefas"
        $sc.Save()
        Write-Host "Atalho criado no Menu Iniciar: Taskbar Agent" -ForegroundColor Green
    } catch {
        Write-Warning "Não foi possível criar atalho no Menu Iniciar: $_"
    }

    if ($StartWithWindows) {
        Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "TaskbarAgent" -Value "`"$exePath`""
        Write-Host "Início automático com o Windows ativado." -ForegroundColor Green
    }

    # 3. Apply optional hooks / notification choices cleanly via installed binary
    if ($ConnectHooks -or -not [string]::IsNullOrWhiteSpace($ReplaceNotifications) -or $StartWithWindows) {
        $cliArgs = @("--apply-install-choices")
        if (-not [string]::IsNullOrWhiteSpace($ReplaceNotifications)) {
            $cliArgs += @("--replace-notifications", $ReplaceNotifications)
        }
        if ($StartWithWindows) {
            $cliArgs += @("--start-with-windows", "true")
        }
        if ($ConnectHooks) {
            $cliArgs += "--connect-hooks"
        }
        Start-Process -FilePath $exePath -ArgumentList $cliArgs -WorkingDirectory $installDir -Wait | Out-Null
    }

    Write-Host "Taskbar Agent instalado em: $installDir" -ForegroundColor Green
    Write-Host "Hook helper estável:        $hookPath" -ForegroundColor DarkGray
}
finally {
    Remove-Item $lockFile -Force -ErrorAction SilentlyContinue
    if ($tempExtract -and (Test-Path $tempExtract)) {
        Remove-Item $tempExtract -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not $NoLaunch) {
    Start-Process -FilePath (Join-Path $installDir "TaskbarAgent.exe") -WorkingDirectory $installDir
}
