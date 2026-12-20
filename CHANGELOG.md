# Changelog

## 0.6.0 — Inglês
- A aplicação pode ser usada em **português ou inglês** (ou na língua do Windows): interface, mensagens do agente, ícone da
  bandeja e notificações. Escolhe-se em Config › Idioma ou com `gss config language <pt|en|auto>`. Por defeito mantém-se o português.
- A página e o servidor partilham a mesma língua (o servidor traduz as mensagens que a página mostra), e o código do
  login por código passa a vir em separado (já não se depende do texto da mensagem).
- Testes: todas as mensagens existem nas duas línguas com os mesmos marcadores; troca de língua pela API; e verificação
  no browser de que a interface em inglês não deixa texto em português.
- README em inglês (`README.en.md`).

## 0.5.2
- O agente descarrega e mantém em dia a base de dados de jogos sozinho (antes era preciso `gss manifest update`):
  uma máquina nova só precisa do `gss-agent.exe`. A interface mostra o progresso, e um botão «Tentar de novo» se falhar.
- «Iniciar com o Windows» (e atalho no menu Iniciar) passa a poder ligar-se nas Config da interface, sem a linha de comandos.
- Passo a passo para instalar noutra máquina no README.

## 0.5.1
- Correção: jogos da Epic Games apareciam como «Repacks / outros». A deteção da Epic passa a ler os manifestos do launcher
  (com caminhos normalizados, sem extras/DLC nem instalações incompletas), o `LauncherInstalled.dat` e a pasta `.egstore`.
- Quando o mesmo jogo é encontrado por duas vias, fica a origem mais fiável (Steam, GOG e Epic antes de «Registo» e «Pasta»).
- A plataforma dos jogos já marcados corrige-se sozinha na próxima análise.
- Novo comando `gss detect [texto]` para ver o que foi detetado e de onde.

## 0.5.0 — Tema retro
- Nova aparência baseada no logo: cores néon sobre azul-marinho, grelha em perspetiva, bordas pixeladas, janelas com barra de título.
- Fontes retro embutidas na aplicação (Press Start 2P + VT323, licença OFL); a página continua a não usar nada externo.
- O logo e o emblema aparecem no cabeçalho e no ecrã de primeiro arranque.
- Opção «Efeito CRT» nas definições; as animações respeitam «reduzir movimento» do Windows.

## 0.4.1
- Ícone da app (disquete) no `gss.exe`, no `gss-agent.exe`, no atalho do menu Iniciar e na janela da interface (favicon).
- Ícone na bandeja do Windows para o agente: abrir, sincronizar agora, sair; notificações de conflito e de saves trazidos da cloud.
- «Adicionar jogos»: separadores por plataforma (Steam, GOG, Epic, repacks/outros, só saves) com «Selecionar todos / Limpar»
  em cada um, «Limpar tudo» no rodapé e nada pré-selecionado por defeito.
- Indicador da plataforma nas capas (diálogo e biblioteca); a plataforma fica guardada ao marcar o jogo.
- Logo do projeto no README.

## 0.4.0 — Fase 4: interface — em teste
- Interface web local servida pelo agente (`gss ui`, atalho no menu Iniciar, `gss-agent.exe --ui`), aberta numa janela própria.
- Biblioteca com capas (CDN da Steam, SteamGridDB opcional, cache local), estados por jogo, painel de detalhes.
- Sincronizar, fazer backup, restaurar versões, resolver conflitos, marcar/desmarcar jogos e analisar o PC pela interface.
- Configuração do OneDrive (ID da aplicação e login, incluindo por código) feita pela interface.
- Segurança: só localhost, verificação do Host e da origem, token por sessão nas ações, política de conteúdo restritiva.
- Correção: um backup manual enviado durante a sincronização passa a ser reportado como enviado (antes dizia «já está igual»).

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
