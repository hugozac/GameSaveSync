<p align="center"><img src="docs/logo.png" alt="GameSaveSync — cloud gaming saves" width="320"></p>

# GameSaveSync

🇬🇧 [English version](README.en.md)

Gestor de **saves de jogos** para Windows, pensado para quem joga em mais do que um PC
(por exemplo um PC fixo e uma consola portátil como a ROG Ally) e tem jogos **fora da Steam**
(GOG, Epic, repacks, jogos portáteis…), onde não existe Steam Cloud.

> 🤖 **Aviso: esta aplicação foi criada com ajuda de Inteligência Artificial.**
> O código foi escrito em conjunto com o assistente [Claude](https://claude.ai) (Anthropic) e
> revisto/testado pelo autor. Usa por tua conta e risco e **mantém sempre cópias dos saves que
> te importam**. Contribuições e revisões de código são bem-vindas.

## Estado do projeto

| Fase | Estado | O quê |
|------|--------|-------|
| 1. Núcleo local | ✅ Validado | Deteção de jogos, procura de saves, backup e restauro (linha de comandos `gss`) |
| 2. Cloud | ✅ Validado (OneDrive) | Login com conta Microsoft e sincronização entre máquinas (`gss cloud login`, `gss sync`) |
| 3. Sincronização automática | 🚧 Em teste | Agente em segundo plano (`gss-agent`): deteta quando abres/fechas jogos e sincroniza sozinho |
| 4. Interface | 🚧 Em teste | Biblioteca com capas, estado dos jogos, resolução de conflitos e restauro de versões (`gss ui`), ícone na bandeja e notificações |
| 5. Polimento | ⏳ Por fazer | Google Drive, instalador com atualizações automáticas, mais jogos reconhecidos |

Há uma interface gráfica (fase 4, em teste), a linha de comandos (`gss`) e o agente em segundo plano. A fase 1 (backup/restauro local) foi validada entre um PC fixo e uma ROG Ally;
a sincronização direta com o OneDrive (fase 2) também foi validada em Windows real, entre as mesmas duas
máquinas: jogar, gravar, fechar o jogo, `gss sync` numa e na outra.

## O que já faz

- **Analisa o PC** e encontra jogos instalados: Steam, GOG, Epic, entradas do registo do Windows
  (onde os instaladores/repacks se registam) e pastas que indiques (ex.: `D:\Games`).
- **Descobre onde ficam os saves** usando o [manifesto do Ludusavi](https://github.com/mtkennerly/ludusavi-manifest)
  (base de dados aberta com os caminhos de saves de dezenas de milhares de jogos), em vez de adivinhar.
- **Mostra o que encontrou** para escolheres que jogos queres guardar.
- **Não guarda definições gráficas**: só ficheiros marcados como `save` no manifesto. Os marcados apenas
  como `config` ficam de fora, por isso o PC fixo e a Ally podem ter definições diferentes.
  Também podes excluir ficheiros por jogo (`gss config exclude`).
- **Backups com versões**: cada backup é um ZIP com data e máquina de origem; só cria uma nova versão
  se algo mudou e mantém as últimas N (por defeito 10).
- **Portável entre máquinas**: os caminhos ficam guardados como *placeholders*
  (`<winDocuments>`, `<winAppData>`, `<base>`…), por isso um backup feito num PC restaura-se
  noutro mesmo com utilizador ou pasta de instalação diferentes.
- **Restauro seguro**: antes de restaurar guarda os saves atuais num snapshot de segurança e verifica
  a integridade (SHA-256) de cada ficheiro.
- Suporta também **chaves de registo** (HKCU) usadas por alguns jogos (ex.: Unity).

## Como usar

Requisitos: Windows 10/11 e [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (para compilar).

```powershell
dotnet build -c Release
cd src\GameSaveSync.Cli\bin\Release\net8.0

.\gss.exe setup                      # assistente: analisa o PC e deixa-te escolher
.\gss.exe scan --deep --all          # lista tudo o que foi encontrado
.\gss.exe scan --folder D:\Games     # indica uma pasta extra com jogos
.\gss.exe backup                     # backup dos jogos marcados
.\gss.exe list "Hades"               # ver versões de um jogo
.\gss.exe restore "Hades"            # restaurar a última versão
.\gss.exe help                       # todos os comandos
```

Executáveis para usar no dia a dia (junta o `gss.exe` e o `gss-agent.exe` **na mesma pasta**):

```powershell
dotnet publish src\GameSaveSync.Cli   -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
dotnet publish src\GameSaveSync.Agent -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

Sem o runtime .NET 8 instalado (por exemplo na Ally), troca `--self-contained false` por `--self-contained true`
(os ficheiros ficam maiores, ~70 MB cada).

Os dados (configuração, manifesto, backups) ficam em `%LOCALAPPDATA%\GameSaveSync`.
Podes mudar a pasta dos backups com `gss config backup-root <pasta>`.


## Cloud (OneDrive)

A app fala diretamente com o OneDrive através do Microsoft Graph e **só tem acesso à sua própria pasta**
(`OneDrive › Aplicações › <nome da app registada>`); não vê o resto dos teus ficheiros.

### Configuração (uma vez)

1. Em <https://entra.microsoft.com> › *Identidade* › *Registos de aplicações* › **Novo registo**:
   - Nome: `GameSaveSync`
   - Tipos de conta: *Contas em qualquer diretório organizacional e contas Microsoft pessoais*
   - URI de redirecionamento: tipo **Cliente público (móvel e ambiente de trabalho)** com o valor `http://localhost`
2. No registo criado: *Autenticação* › ativar **Permitir fluxos de clientes públicos** › Guardar.
3. *Permissões de API* › Adicionar › Microsoft Graph › Delegadas › **Files.ReadWrite.AppFolder**.
4. Copia o **ID da Aplicação (cliente)** e, em cada máquina:

```powershell
gss config cloud-client-id <o-id-copiado>
gss cloud login                 # abre o browser
gss cloud login --device-code   # alternativa: mostra um código para escreveres noutro dispositivo
gss sync
```

O ID da aplicação não é um segredo (é um identificador público). O token de sessão fica guardado
no teu utilizador do Windows, cifrado com DPAPI.

### Como a sincronização decide

Em cada jogo, a app compara o estado atual dos saves, o estado da última sincronização nesta máquina
e a versão mais recente na cloud:

| Aqui mudou | Cloud mudou | O que acontece |
|:---:|:---:|---|
| não | não | Nada (já está igual) |
| sim | não | Envia os saves desta máquina |
| não | sim | Restaura os da cloud (guardando antes uma cópia de segurança) |
| sim | sim | **Conflito**: não mexe em nada; resolve com `gss sync --keep-local` ou `--keep-cloud` |

Numa máquina nova, `gss sync` descobre os jogos que a outra máquina já guardou e restaura-os se o jogo
estiver instalado (ou se os saves não dependerem da pasta de instalação).
A cloud guarda só as últimas N versões por jogo (`gss config max-snapshots`).
Os relógios das duas máquinas devem estar certos (a "versão mais recente" usa a data do backup).

## Sincronização automática (agente)

O `gss-agent.exe` corre em segundo plano, **sem janela**, e trata de sincronizar por ti:

```powershell
gss agent install     # arranca com o Windows e inicia já
gss agent status      # estado: jogos abertos, última atividade, avisos
gss agent log         # últimas linhas do registo
gss agent stop        # (ou start / uninstall)
gss watch             # o mesmo agente, mas nesta janela (para experimentar)
```

O que faz, por esta ordem de prioridade:

- **Nunca mexe num jogo que está aberto.** Deteta o jogo pelos processos cujo executável está dentro da sua pasta
  de instalação (por isso o jogo tem de estar marcado com a pasta de instalação conhecida: `gss setup` / `gss track`).
- **Quando fechas um jogo**, espera uns segundos (para acabar de gravar) e envia os saves novos.
- **Ao iniciar sessão no Windows, ao acordar da suspensão e de 5 em 5 minutos**, sincroniza os jogos que não estão
  abertos. Assim os saves da outra máquina já cá estão antes de abrires o jogo.
- Se a rede falhar, tenta de novo com pausas cada vez maiores (20 s, 40 s, … até 5 min).
- Em caso de **conflito** não sobrescreve nada: fica registado (`gss agent status`) e resolves com
  `gss sync --keep-local` ou `--keep-cloud`.
- Só sincroniza jogos já marcados nesta máquina. Jogos novos vindos da outra máquina continuam a precisar de um
  `gss sync` manual uma vez (para escolheres tu o que trazer).

Limite conhecido: se acabaste de fechar um jogo na outra máquina há menos de uns minutos e abres já este, o save
mais recente ainda pode não ter chegado (não é seguro trocar ficheiros com o jogo já a arrancar). Nesse caso, no fim
da sessão o agente avisa de conflito em vez de perder progresso.

O agente é leve: verifica os processos de 3 em 3 segundos e só lê os ficheiros de save quando a data ou o tamanho mudam.

## Interface

![GameSaveSync](docs/screenshot.png)

*(Exemplo com dados fictícios e capas de exemplo.)*

```powershell
gss ui                    # abre a interface numa janela própria (arranca o agente se for preciso)
```

`gss agent install` cria também o atalho **GameSaveSync** no menu Iniciar (abre a interface sem janela de consola).

- **Biblioteca com capas**: uma capa por jogo, com o estado (a jogar, a sincronizar, sincronizado, conflito, erro…).
  As capas dos jogos da Steam vêm da CDN pública da Steam; para jogos de outras lojas podes configurar uma chave
  gratuita da [SteamGridDB](https://www.steamgriddb.com). As imagens ficam em cache local.
- **Painel do jogo**: último backup, versões guardadas, **sincronizar**, **fazer backup**, **restaurar uma versão**
  (guarda antes uma cópia de segurança) e **resolver conflitos** com dois botões.
- **Adicionar jogos**: analisa o PC e mostra os jogos com saves, **separados por plataforma** (Steam, GOG, Epic, repacks/outros,
  só saves). Nada vem pré-selecionado: cada separador tem um botão **Selecionar todos / Limpar seleção**, os separadores mostram
  quantos há marcados e cada capa tem um indicador da plataforma.

![Adicionar jogos](docs/add-games.png)
- **Primeiro arranque**: guia-te para colar o ID da aplicação Microsoft e iniciar sessão (inclusive com código,
  para a Ally), sem tocar na linha de comandos.
- **Tema retro** inspirado no logo: azul-marinho, rosa, roxo e ciano em néon, grelha em perspetiva no fundo, bordas pixeladas e
  fontes de PC antigo (Press Start 2P nos títulos e botões, VT323 no texto), todas embutidas na app (funciona sem internet).
  O efeito de linhas de ecrã (CRT) pode ser desligado em **Config**, e respeita a preferência do Windows por menos animações.
- **Português ou inglês**: em **Config › Idioma** escolhes Português, English ou Automático (a língua do Windows). Vale para a
  interface, o ícone da bandeja e as notificações; a linha de comandos (`gss`) continua em português. Também se muda com
  `gss config language <pt|en|auto>`.
- Adapta-se a ecrãs pequenos (ROG Ally) e funciona com rato, toque e teclado.

Como funciona: o agente serve a página em `http://localhost:47625/` (só neste PC; se a porta estiver ocupada, usa outra) e
`gss ui` abre-a em modo "aplicação" com o Edge ou o Chrome (sem barra de endereço). Só aceita pedidos feitos para
`localhost`, e qualquer ação exige um token aleatório que só a própria página conhece, para que nenhum site aberto no
browser consiga mandar a app fazer nada.

### Ícone e bandeja do sistema

O ícone da app (disquete) aparece no `gss.exe`, no `gss-agent.exe`, no atalho do menu Iniciar e na janela da interface.
Quando o agente corre em segundo plano (`gss-agent.exe`) fica também um **ícone na bandeja do Windows** (junto ao relógio):

- clicar abre a interface; botão direito: **Abrir GameSaveSync**, **Sincronizar agora**, **Sair**;
- o Windows mostra uma notificação quando há um **conflito** de saves ou quando um save mais recente é trazido da cloud.

O ícone da bandeja ainda não foi validado em Windows real: se não aparecer, o agente continua a funcionar
(`gss agent log` diz porquê).

## Instalar noutra máquina (ex.: ROG Ally)

Uma máquina nova só precisa do **`gss-agent.exe`** (o `gss.exe` é opcional, para a linha de comandos):

1. **.NET 8 Runtime.** Os executáveis publicados com `--self-contained false` (os de ~1,3 MB) precisam dele instalado:
   `winget install Microsoft.DotNet.Runtime.8` (escolhe «.NET Runtime», x64). Para não instalares nada, publica com
   `--self-contained true` (ficheiros de ~70 MB).
2. Copia o `gss-agent.exe` para uma pasta fixa (ex.: `C:\GameSaveSync`) e abre-o. Se o Windows avisar «O Windows protegeu o
   seu PC» (acontece com ficheiros copiados de outro PC e sem assinatura), escolhe **Mais informações › Executar mesmo assim**,
   ou em Propriedades do ficheiro marca **Desbloquear**.
3. Aparece o ícone na bandeja: **clica nele** para abrir a interface (ou corre `gss-agent.exe --ui`).
4. A base de dados de jogos **descarrega-se sozinha** na primeira vez (uns 18 MB; a interface mostra o progresso).
5. Na interface: cola o **ID da aplicação Microsoft** (o mesmo do outro PC) e inicia sessão (na Ally, usa **«Usar código»**).
6. Os jogos guardados na outra máquina aparecem como **«Na cloud»**: abre cada um e carrega em **«Trazer para este PC»**
   (o jogo tem de estar instalado; a app encontra a pasta sozinha).
7. Em **Config**, liga **«Iniciar com o Windows»** (cria também o atalho no menu Iniciar).

## Estrutura

```
src/GameSaveSync.Core    Biblioteca: manifesto, deteção, caminhos, scan, backup/restauro, cloud, agente e servidor da interface
                         (a página está em src/GameSaveSync.Core/Ui/Web/index.html)
src/GameSaveSync.Cli     Aplicação de linha de comandos (gss)
src/GameSaveSync.Agent   Agente em segundo plano, sem janela (gss-agent)
tests/GameSaveSync.SmokeTests   Testes automáticos sem dependências (dotnet run)
```

Como corre um backup: `detetar jogos → cruzar com o manifesto → expandir placeholders e wildcards →
filtrar por tags (save) e exclusões → comprimir em ZIP com hash → manter as últimas N versões`.

## Testes

```powershell
dotnet run --project tests/GameSaveSync.SmokeTests -c Release
```

Cobrem normalização de nomes, matching, globs, importação do manifesto, backup, deteção de alterações,
restauro entre "duas máquinas", proteção contra caminhos maliciosos, a lógica de sincronização
(envio, restauro, conflitos, retenção) com uma cloud simulada, os pedidos ao OneDrive/login com HTTP simulado, o motor de sincronização automática (jogo aberto/fechado,
suspensão, falhas de rede, instância única) e a API da interface (segurança dos pedidos, capas, backup/sincronização/restauro).
Validado em Windows real com um jogo fora da Steam (repack): backup no PC fixo e restauro numa ROG Ally,
com o progresso intacto. O backup de chaves de registo **ainda não foi validado em Windows real**:
reporta qualquer problema nas issues.

## Plataformas e deteção

A plataforma de cada jogo (Steam, GOG, Epic, repacks/outros) vem de onde ele foi encontrado:

- **Steam**: bibliotecas do Steam (`appmanifest_*.acf`). **GOG**: registo do GOG. **Epic**: manifestos do launcher
  (`...\Epic\EpicGamesLauncher\Data\Manifests`), o `LauncherInstalled.dat` e, como reforço, a pasta `.egstore` que a Epic
  cria dentro de cada jogo.
- **Repacks / outros**: o que aparece no «Adicionar ou remover programas» do Windows ou nas pastas que indicares.

Se um jogo aparecer na plataforma errada, `gss detect <nome>` mostra tudo o que foi detetado e a origem de cada um.

## Limitações conhecidas

- Alguns jogos misturam definições e progresso no mesmo ficheiro: nesses casos usa `gss config exclude`.
- Jogos que não estão no manifesto não são reconhecidos automaticamente (usa `gss map` para os ligar
  a uma entrada existente).
- Registo: só `HKEY_CURRENT_USER` por agora.
- Cada backup é enviado/descarregado inteiro (sem sincronização por diferenças); para saves normais é irrelevante.
- Não apaga ficheiros ao restaurar (só escreve os que estão no backup).

## Créditos e licenças

- Código: [MIT](LICENSE).
- Dados de saves: [Ludusavi manifest](https://github.com/mtkennerly/ludusavi-manifest), derivado da
  [PCGamingWiki](https://www.pcgamingwiki.com/). O manifesto é descarregado em tempo de execução e
  **não** é distribuído neste repositório; consulta as licenças originais antes de redistribuir.
- YAML: [YamlDotNet](https://github.com/aaubry/YamlDotNet) (MIT).
- Fontes: [Press Start 2P](https://fonts.google.com/specimen/Press+Start+2P) e [VT323](https://fonts.google.com/specimen/VT323),
  licença SIL Open Font License 1.1 (textos em `assets/fonts/`).
