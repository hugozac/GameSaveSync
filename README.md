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
| 1. Núcleo local | ✅ Em teste | Deteção de jogos, procura de saves, backup e restauro (linha de comandos `gss`) |
| 2. Cloud | ⏳ Por fazer | Login com conta Microsoft (OneDrive) / Google e sincronização entre máquinas |
| 3. Interface | ⏳ Por fazer | Biblioteca com capas, assistente de primeira execução, ícone na bandeja |
| 4. Polimento | ⏳ Por fazer | Monitor de processos (backup ao fechar o jogo), conflitos, instalador e atualizações |

Ainda **não há sincronização na cloud nem interface gráfica**: nesta fase o projeto faz backups
locais e permite validar a deteção de saves.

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

Executável único (sem precisares do SDK nas outras máquinas, só do runtime .NET 8):

```powershell
dotnet publish src\GameSaveSync.Cli -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

Os dados (configuração, manifesto, backups) ficam em `%LOCALAPPDATA%\GameSaveSync`.
Podes mudar a pasta dos backups com `gss config backup-root <pasta>`.

## Estrutura

```
src/GameSaveSync.Core    Biblioteca: manifesto, deteção, resolução de caminhos, scan, backup/restauro
src/GameSaveSync.Cli     Aplicação de linha de comandos (gss)
tests/GameSaveSync.SmokeTests   Testes automáticos sem dependências (dotnet run)
```

Como corre um backup: `detetar jogos → cruzar com o manifesto → expandir placeholders e wildcards →
filtrar por tags (save) e exclusões → comprimir em ZIP com hash → manter as últimas N versões`.

## Testes

```powershell
dotnet run --project tests/GameSaveSync.SmokeTests -c Release
```

Cobrem normalização de nomes, matching, globs, importação do manifesto, backup, deteção de alterações,
restauro entre "duas máquinas" e proteção contra caminhos maliciosos.
A deteção via registo do Windows e o backup de chaves de registo **ainda não foram validados em
Windows real**: reporta qualquer problema nas issues.

## Limitações conhecidas

- Alguns jogos misturam definições e progresso no mesmo ficheiro: nesses casos usa `gss config exclude`.
- Jogos que não estão no manifesto não são reconhecidos automaticamente (usa `gss map` para os ligar
  a uma entrada existente).
- Registo: só `HKEY_CURRENT_USER` por agora.
- Não apaga ficheiros ao restaurar (só escreve os que estão no backup).

## Créditos e licenças

- Código: [MIT](LICENSE).
- Dados de saves: [Ludusavi manifest](https://github.com/mtkennerly/ludusavi-manifest), derivado da
  [PCGamingWiki](https://www.pcgamingwiki.com/). O manifesto é descarregado em tempo de execução e
  **não** é distribuído neste repositório; consulta as licenças originais antes de redistribuir.
- YAML: [YamlDotNet](https://github.com/aaubry/YamlDotNet) (MIT).
