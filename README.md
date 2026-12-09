# Taskbar Agent

Dynamic Island minimalista na barra de tarefas do **Windows 10 e Windows 11**, inspirada na Touch Bar e no widget nativo da barra de tarefas.

## Recursos

- **Visual nativo Windows 10 e Windows 11**: mascotes vetoriais/pixel animados (**Claude**, **Antigravity**, **Gemini**, **ChatGPT/Codex**, **IDEs**) com adaptação automática ao tema do Windows (Claro/Escuro e cor de destaque), cobertura automática do widget de Clima/Notícias no Windows 10, indicador inferior da barra de tarefas, badge circular no mascote, timer ao vivo (`12s`), barra horizontal ou vertical, Auto-Hide e ocultação em tela cheia.
- **Detecção automática com deduplicação**: reconhece janelas abertas de IDEs (Antigravity, VS Code, Cursor, Windsurf, Visual Studio, JetBrains, Godot, Zed, Sublime), apps de IA, abas de ChatGPT/Claude/Gemini no navegador e CLIs ativos no terminal/Node — associando automaticamente o `WindowHandle` às sessões de hooks para que **Focar** e duplo clique na barra funcionem sempre sem duplicatas.
- **Só o que está instalado**: exibe apenas os CLIs, Apps, IDEs e hooks realmente presentes na máquina.
- **Chat multi-projeto com memória**: converse diretamente pelos CLIs locais instalados dentro da pasta do projeto selecionado, com memória multi-turno (`--resume`), streaming em tempo real (`stream-json`) e feedback ao vivo das ferramentas na barra.
- **Hooks rápidos em tempo real (`TaskbarAgent.Hook`)**: executável auxiliar leve (~35ms) com transporte duplo (inbox em disco `%LocalAppData%\TaskbarAgent\inbox\` + bridge local `http://127.0.0.1:47821/event`), suporte em 1 clique para **Antigravity** (`hooks.json`), **Claude Code** (incluindo `PermissionRequest`), **Gemini CLI** e **Codex CLI**, além de [notify-island.ps1](scripts/notify-island.ps1) com wrapper `-Run <comando>`.
- **Sons sutis opcionais**: aviso discreto ao pedir aprovação, falhar ou concluir tarefas longas.

## Executar

```powershell
dotnet build TaskbarAgent.sln -c Release
.\Launch-TaskbarAgent.cmd
```

Compila automaticamente em **`net10.0-windows`** quando o `.NET 10 SDK` está instalado e faz fallback automático para **`net8.0-windows`** em máquinas com `.NET 8 SDK`.
