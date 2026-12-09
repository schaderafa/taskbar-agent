# Taskbar Agent

Dynamic Island minimalista na barra de tarefas do **Windows 10 e Windows 11**, inspirada na Touch Bar e no widget nativo da barra de tarefas.

## Recursos

- **Na barra de tarefas**: mascotes vetoriais/pixel animados (**Claude**, **Gemini**, **ChatGPT/Codex**, **IDEs**) com adaptação automática ao tema do Windows (Claro/Escuro e cor de destaque), Windows 10/11, barra horizontal ou vertical, Auto-Hide e ocultação em tela cheia.
- **Detecção automática do que está aberto**: reconhece janelas abertas de IDEs (Antigravity, VS Code, Cursor, Windsurf, Visual Studio, JetBrains, Godot, Zed, Sublime), apps de IA, abas de ChatGPT/Claude/Gemini no navegador e CLIs ativos no terminal/Node.
- **Só o que está instalado**: exibe apenas os CLIs, Apps, IDEs e hooks realmente presentes na máquina.
- **Chat multi-projeto**: converse diretamente pelos CLIs locais instalados dentro da pasta do projeto selecionado, com animação ao vivo na barra.
- **Hooks em tempo real**: conexão em 1 clique para hooks dos CLIs instalados + bridge local `http://127.0.0.1:47821/event` e helper [notify-island.ps1](scripts/notify-island.ps1).

## Executar

```powershell
dotnet build TaskbarAgent.sln -c Release
.\Launch-TaskbarAgent.cmd
```

Requer `.NET 10 SDK` (Windows).
