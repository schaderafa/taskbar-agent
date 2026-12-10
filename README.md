# Taskbar Agent

Dynamic Island minimalista na barra de tarefas do **Windows 10 e Windows 11**, inspirada na Apple Touch Bar — pensada para substituir popups intrusivos de IDEs e agentes de IA com calma visual.

## Instalação

### 1. Instalador nativo do Windows (Recomendado)
Baixe **`TaskbarAgent-Setup-<versão>.exe`** na página de [**Releases**](https://github.com/schaderafa/taskbar-agent/releases/latest) e execute:
- Não exige privilégios de administrador (instala em `%LocalAppData%\TaskbarAgent\app`).
- Não exige `.NET` pré-instalado (pacote self-contained `win-x64`).
- Detecta automaticamente os apps instalados (**Antigravity, Claude, VS Code, Cursor, Windsurf, ChatGPT, JetBrains, Zed, Windows Terminal**) e pergunta se você deseja substituir os popups de notificação do Windows (com opção **Selecionar todos** e restauração automática ao desinstalar).
- Cria atalho oficial no **Menu Iniciar**, conecta hooks automaticamente e suporta **atualização automática em 1 clique** pelo próprio painel.

### 2. Instalação rápida via PowerShell (1 linha)
```powershell
irm https://raw.githubusercontent.com/schaderafa/taskbar-agent/main/scripts/install.ps1 | iex
```

## Recursos

- **Calma visual (Calm Technology)**: permanece **totalmente imóvel** quando ocioso ou enquanto o agente está pensando/editando; anima apenas quando **sua ação é necessária** (`Aprovação!`, `Erro` fatal) ou durante o aviso breve de conclusão em segundo plano (3,5s), limpando automaticamente assim que você volta para a IDE.
- **Minimalismo estilo Touch Bar**: painel adaptativo compacto sem barra de abas, sem tooltips flutuantes, atalho global `Ctrl+Alt+Space` e modo *Só com agente ativo*.
- **Identidade visual automática**: reconhece a IDE/agente ativo no momento (Antigravity, Claude Code, Gemini CLI, Codex, VS Code, Cursor, Windsurf, JetBrains, Godot, Zed, Terminal) e exibe apenas ferramentas e projetos realmente abertos ou instalados.
- **Hooks leves em tempo real (`TaskbarAgent.Hook.exe`)**: integração em 1 clique para **Antigravity**, **Claude Code** (incluindo `PermissionRequest`), **Gemini CLI** e **Codex CLI**, com despertar automático do app quando um agente inicia.
- **Substituição reversível de popups do Windows**: silencia toasts nativos dos apps escolhidos via registro do usuário (`HKCU`) com backup automático e restauração em 1 clique (ou automática ao desinstalar).

## Compilar a partir do código-fonte

```powershell
dotnet build TaskbarAgent.sln -c Release
.\scripts\install.ps1 -StartWithWindows -ConnectHooks
```

Compila automaticamente em **`net10.0-windows`** quando o `.NET 10 SDK` está instalado e faz fallback para **`net8.0-windows`** em máquinas com `.NET 8 SDK`.
