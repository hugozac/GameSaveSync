# GameSaveSync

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
| 4. Interface | ⏳ Por fazer | Biblioteca com capas, estado dos jogos, ícone na bandeja e notificações |
| 5. Polimento | ⏳ Por fazer | Google Drive, instalador com atualizações automáticas, mais jogos reconhecidos |

Ainda **não há interface gráfica**; tudo se faz na linha de comandos (`gss`) ou pelo agente em segundo plano. A fase 1 (backup/restauro local) foi validada entre um PC fixo e uma ROG Ally;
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

## Estrutura

```
src/GameSaveSync.Core    Biblioteca: manifesto, deteção, resolução de caminhos, scan, backup/restauro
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
(envio, restauro, conflitos, retenção) com uma cloud simulada, os pedidos ao OneDrive/login com HTTP simulado, e o motor de sincronização automática (jogo aberto/fechado,
suspensão, falhas de rede, instância única).
Validado em Windows real com um jogo fora da Steam (repack): backup no PC fixo e restauro numa ROG Ally,
com o progresso intacto. O backup de chaves de registo **ainda não foi validado em Windows real**:
reporta qualquer problema nas issues.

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
