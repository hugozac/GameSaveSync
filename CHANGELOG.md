# Changelog

## 0.3.0 — Fase 3: sincronização automática — em teste
- Novo `gss-agent.exe` (sem janela) e comandos `gss agent install|status|log|start|stop|uninstall` e `gss watch`.
- Deteção de jogos abertos/fechados pelo executável dentro da pasta de instalação; nunca sincroniza um jogo aberto.
- Envio automático após fechar o jogo; sincronização geral ao iniciar, ao acordar da suspensão e de 5 em 5 minutos.
- Repetição com pausas crescentes quando a rede falha.
- Atalho por assinatura de ficheiros (nome, tamanho, data): as verificações frequentes não voltam a ler saves que não mudaram.

## 0.2.0 — Fase 2: cloud (OneDrive)
- Validado em Windows real entre um PC fixo e uma ROG Ally (jogar, gravar, `gss sync` nas duas).
- Login Microsoft com OAuth 2.0 + PKCE (browser) ou código de dispositivo (`--device-code`); sem bibliotecas externas.
- Acesso limitado à pasta privada da aplicação no OneDrive (`Files.ReadWrite.AppFolder`); token cifrado com DPAPI.
- `gss sync`: envia, restaura ou deteta conflitos por jogo; nunca sobrescreve sem guardar uma cópia de segurança.
- Descoberta de jogos já guardados por outra máquina.
- Retenção das últimas N versões também na cloud.
- Correção: os nomes dos snapshots passam a ter milissegundos, para a ordem alfabética ser cronológica.

## 0.1.0 — Fase 1: núcleo local
- Validado em Windows real: backup num PC fixo e restauro numa ROG Ally (jogo fora da Steam, via pasta partilhada do OneDrive).
- Importação e cache do manifesto do Ludusavi (download condicional com ETag).
- Deteção de jogos: Steam, GOG, Epic, registo do Windows e pastas definidas pelo utilizador.
- Matching jogo → manifesto por IDs de loja, nome (com normalização de versões/edições), alias e pasta.
- Scan de saves com placeholders, wildcards (`*`, `?`, `**`), tags `save`/`config` e exclusões por jogo.
- Backup em ZIP com versões, deteção de alterações e hashes SHA-256.
- Restauro com backup de segurança e verificação de integridade.
- CLI `gss` com assistente de primeira execução (`gss setup`).
