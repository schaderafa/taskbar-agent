# Política de Segurança

## Modelo de Segurança do Taskbar Agent

- **Escopo do usuário (sem Admin/UAC)**: o aplicativo e o instalador operam exclusivamente em `%LocalAppData%\TaskbarAgent` e `HKCU` (`asInvoker` / `PrivilegesRequired=lowest`).
- **Comunicação estritamente local**: a ponte de eventos escuta exclusivamente em `127.0.0.1` (loopback) e fila local em `%LocalAppData%\TaskbarAgent\inbox`.
- **Atualizações verificadas**: downloads de atualização exigem `https://` de domínios oficiais do GitHub, validação de integridade **SHA-256** contra `SHA256SUMS.txt` e proteção contra Zip-Slip / path traversal.
- **Zero telemetria**: nenhum dado de código, prompt ou uso é enviado para servidores externos.

## Reportar Vulnerabilidades

Caso encontre qualquer problema de segurança, abra um aviso privado via **GitHub Security Advisories** neste repositório em vez de publicar detalhes em uma issue aberta.
