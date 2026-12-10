# Product

<!-- impeccable:product-schema 1 -->

## Platform

windows

## Users

Desenvolvedores Windows (Windows 10 e Windows 11) que operam múltiplos agentes de IA, CLIs locais e IDEs em paralelo ao longo do dia — incluindo tanto power users focados em velocidade e atalhos quanto novos usuários descobrindo o utilitário pela primeira vez (distribuição pública / open-source).

Situações principais de uso:
- Acompanhar discretamente, direto na barra de tarefas, quando um agente de IA está pensando, executando ferramentas, aguardando resposta/permissão ou concluiu uma tarefa — sem precisar alternar janelas o tempo todo.
- Saltar em 1 clique para a janela exata do agente ou IDE que pede atenção.
- Disparar prompts rápidos contra CLIs locais instalados (Claude Code, Gemini CLI, Codex CLI) já ancorados na pasta do projeto ativo, sem abrir terminal manualmente.
- Descobrir, iniciar ou focar apenas as ferramentas e projetos realmente presentes na máquina, e conectar hooks em tempo real em 1 clique com segurança.

## Product Purpose

O **Taskbar Agent** é uma Dynamic Island minimalista nativa na barra de tarefas do Windows 10 e Windows 11 que unifica o estado ao vivo de agentes de IA e IDEs com um flyout rápido de controle, chat multi-projeto e lançador local.

Sucesso significa:
- Percepção periférica sem distração: um olhar na barra informa quem está ativo, o estado real e qual projeto está em foco.
- Zero fricção para agir: focar janelas, alternar sessões, enviar um prompt no projeto certo ou conectar hooks exige o mínimo de cliques e funciona integralmente por teclado.
- Clareza imediata na primeira execução: qualquer dev Windows entende o valor em segundos, sabe o que está conectado e nunca encontra becos sem saída quando nenhum CLI ou app está aberto.

## Positioning

Diferente de dashboards web pesados, apps Electron ou notificações invasivas do sistema, o Taskbar Agent vive nativamente dentro da própria barra de tarefas do Windows (horizontal ou vertical, claro ou escuro, Win10 e Win11) como um utilitário WPF puro, leve e sem dependências externas — refletindo apenas o que está de fato instalado e aberto na máquina, com identidade autêntica por marca (Claude Code, Gemini CLI, Codex, ChatGPT, Antigravity, VS Code, Cursor, Godot, JetBrains, etc.) e ponte local de hooks (`127.0.0.1:47821`) com backup automático seguro.

## Operating Context

- **Ambiente**: Windows 10 e Windows 11, barra de tarefas na borda inferior, superior, esquerda ou direita, com suporte a tema Claro/Escuro automático, Auto-Hide, ocultação em tela cheia e múltiplos DPIs.
- **Superfícies**:
  1. **Ilha da Barra de Tarefas (`IslandWindow`)**: indicador persistente em 3 tiers de largura (`136px` compacto em repouso, `242–268px` em atividade/peek/aprovação urgente, `154px` pós-peek com contador `"1 aviso"`), clicável, rolável (mouse wheel), dispensável (botão do meio) e reposicionável (`Alt+Arrastar`), acoplado acima da `Shell_TrayWnd` com suporte a cobrir o widget de Clima/Notícias no Windows 10.
  2. **Flyout Adaptativo (`FlyoutWindow`)**: painel com altura adaptativa ao conteúdo (`Avisos | Chat | Ferramentas` + `Configurações`) ancorado rente à barra no Windows 10 ou flutuante no Windows 11, com prévia opcional por hover (WCAG 1.4.13) e chat multi-turno (`--resume` / `stream-json`) por projeto.
  3. **Ícone da Bandeja (`TrayIconService`)**: acesso de fallback com ícone dinâmico pela marca ativa, realinhamento e controle de visibilidade.
- **Integrações locais**: detecção automática de processos/janelas/CWDs abertos (via PEB), fila de avisos com timestamps monotônicos e sons sutis opcionais (`SoundService`), bridge HTTP local (`http://127.0.0.1:47821/event`, `/hook`, `/notify`, `/sessions`, `/health`), helper nativo ultra-rápido `TaskbarAgent.Hook.exe` (Antigravity, Claude Code, Gemini CLI, Codex CLI) e script auxiliar `scripts/notify-island.ps1`.

## Capabilities and Constraints

- **Stack confirmada**: WPF puro em `.NET 10` (`net10.0-windows`), zero WebViews, zero dependências externas de UI.
- **Regra "Só o que está instalado"**: exibir estritamente CLIs, apps desktop, IDEs e hooks presentes na máquina — nunca listar itens cinzas/bloqueados ou propagandas de ferramentas ausentes.
- **Idioma**: 100% em Português do Brasil (PT-BR) consistente em rótulos, estados, tooltips, atalhos, mensagens de erro, confirmações e onboarding.
- **Integração nativa ao Windows**: preservar adaptação automática ao Windows 10 e Windows 11, modos Claro/Escuro, barra horizontal e vertical, Auto-Hide, ocultação em tela cheia e posicionamento automático/manual.
- **Identidade por marca**: preservar os mascotes vetoriais/pixel animados distintos por CLI, app de IA e IDE.
- **Hooks seguros**: conexão/desconexão em 1 clique com backup automático (`.taskbaragent.bak`) antes de alterar arquivos de configuração do usuário, sempre informando resultado e eventual erro.
- **Arquitetura de informação**: abas, rótulos e organização do Flyout podem ser evoluídos livremente para reduzir fricção e carga cognitiva.

## Brand Commitments

- **Nome**: Taskbar Agent.
- **Voz e tom**: direto, técnico na medida certa, confiante e útil em PT-BR — sem jargão desnecessário, sem humor forçado e sem texto de preenchimento.
- **Ativo de identidade**: catálogo próprio de mascotes vetoriais/pixel (`MascotView.xaml` + `BrandCatalog`) com animação sutil que comunica estado real.

## Evidence on Hand

- Código-fonte completo em `src/TaskbarAgent/` e helper nativo `src/TaskbarAgent.Hook/` (Windows, Controls, Models, Services, Native, Utils).
- Verificador visual nativo (`TaskbarAgent.exe --verify-renders <dir>`), suíte E2E interativa automatizada (`TaskbarAgent.exe --e2e-human <dir>`) e autoteste (`TaskbarAgent.exe --self-test`).
- Helper de notificação local em `scripts/notify-island.ps1` e launcher `Launch-TaskbarAgent.cmd`.
- Ausências reais: não há telemetria externa, contas de usuário, serviços em nuvem próprios ou depoimentos/métricas de marketing (não fabricar).

## Product Principles

1. **Periférico em repouso, decisivo sob atenção**: na barra de tarefas o app se funde ao shell quando está pronto e só eleva contraste/movimento quando há trabalho em curso, pedido de permissão ou erro.
2. **Verdade local acima de vitrine**: mostrar apenas sessões reais, ferramentas instaladas e projetos existentes; estados vazios ensinam o próximo passo concreto em vez de simular dados.
3. **Um gesto para o fluxo principal**: focar uma janela, alternar sessões, enviar um prompt no projeto certo ou conectar um hook deve exigir o mínimo de etapas e ter acelerador de teclado para power users.
4. **Feedback honesto e recuperável**: toda ação assíncrona, erro de CLI, falha de hook ou exclusão informa o que aconteceu, preserva contexto e oferece recuperação clara.
5. **Acessibilidade e ergonomia de desktop nativo**: foco de teclado visível, ordem lógica de Tab, nomes acessíveis para leitores de tela e alvos clicáveis confortáveis em todos os estados.

## Accessibility & Inclusion

- Navegação completa por teclado em todo o Flyout (abas, seletor de projeto, lista de sessões, chat, ferramentas, configurações e switches) com indicador de foco visível compatível com temas Claro e Escuro.
- Contraste mínimo WCAG AA (≥ 4.5:1 para texto normal, ≥ 3:1 para elementos gráficos/foco) em ambos os temas (Claro e Escuro) e em todas as cores de marca.
- `AutomationProperties.Name` e `AutomationProperties.HelpText` descritivos em todos os botões de ícone, controles e estados dinâmicos.
- Nunca depender apenas de cor para comunicar estado (sempre combinar texto, ícone/forma e contraste).
