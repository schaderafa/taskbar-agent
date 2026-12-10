# Taskbar Agent

Dynamic Island minimalista na barra de tarefas do **Windows 10 e Windows 11**, inspirada na Apple Touch Bar — feita para substituir popups intrusivos de IDEs e agentes de IA com calma visual.

## Instalação

### Instalador nativo do Windows (Recomendado)
Baixe **`TaskbarAgent-Setup-<versão>.exe`** na página de [**Releases**](https://github.com/schaderafa/taskbar-agent/releases/latest) e execute:
- Sem privilégios de administrador (instala em `%LocalAppData%\TaskbarAgent\app`) e sem precisar instalar `.NET`.
- Detecta automaticamente os apps instalados (**Antigravity, Claude, VS Code, Cursor, Windsurf, ChatGPT, JetBrains, Zed, Windows Terminal**) e pergunta quais notificações do Windows você deseja substituir (com opção **Selecionar todos** e restauração automática ao desinstalar).
- Cria atalho no **Menu Iniciar**, conecta hooks automaticamente e verifica atualizações com integridade **SHA-256**.

### Instalação rápida via PowerShell
```powershell
irm https://raw.githubusercontent.com/schaderafa/taskbar-agent/main/scripts/install.ps1 | iex
```

## Recursos

- **Calma visual**: permanece imóvel quando ocioso ou enquanto o agente está pensando/editando; anima apenas quando sua ação é necessária (`Aprovação!`, `Erro` fatal) ou durante o aviso breve de conclusão em segundo plano (3,5s), limpando automaticamente ao voltar para a IDE.
- **Minimalismo estilo Touch Bar**: painel adaptativo compacto sem barra de abas, sem tooltips flutuantes, atalho global `Ctrl+Alt+Space` e modo *Só com agente ativo*.
- **Identidade visual automática**: acompanha a IDE ou agente ativo no momento e exibe apenas ferramentas e projetos realmente abertos ou instalados.
- **Hooks em tempo real**: integração em 1 clique para **Antigravity**, **Claude Code**, **Gemini CLI** e **Codex CLI**, com despertar automático quando um agente inicia.
- **Privacidade e segurança**: comunicação local restrita a `127.0.0.1`, zero telemetria, alterações de notificação 100% reversíveis no registro do usuário (`HKCU`) e validação HTTPS + SHA-256 nas atualizações.

## Licença

[MIT](LICENSE)
