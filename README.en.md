<p align="center"><img src="docs/logo.png" alt="GameSaveSync — cloud gaming saves" width="320"></p>

# GameSaveSync

🇵🇹 [Versão em português](README.md)

Save-game manager for **Windows** for people who play on more than one PC (for example a desktop and an ROG Ally) and have
games **outside Steam** (GOG, Epic, repacks, portable games), where Steam Cloud doesn't exist.

> 🤖 **This application was made with the help of Artificial Intelligence.** The code was written together with
> [Claude](https://claude.ai) (Anthropic) and reviewed/tested by the author. Use it at your own risk and **always keep copies of
> the saves you care about**. Contributions and code reviews are welcome.

![GameSaveSync](docs/screenshot.png)

*(Example with fictional data and sample covers.)*

## What it does

- **Finds your games** (Steam, GOG, Epic, Windows installed programs — where repacks register — and folders you choose) and
  **where their saves are**, using the [Ludusavi manifest](https://github.com/mtkennerly/ludusavi-manifest).
- **Never backs up graphics settings**: only files tagged as `save`; the rest stays out, so each machine keeps its own settings.
- **Versioned backups** (ZIP, SHA-256 checked) with a safety copy before every restore.
- **Syncs through your own OneDrive** (a private app folder; it can't see your other files). If both machines changed the
  same game it reports a **conflict** and never overwrites anything.
- **Background agent** (`gss-agent.exe`): detects when you open/close a game, never touches a game that is running, uploads
  after you close it and syncs at sign-in, after sleep and every 5 minutes.
- **Retro-style interface** with game covers, a tray icon and Windows notifications. Language: **Portuguese or English**
  (Settings › Language); the command line stays in Portuguese.

## Quick start

Requires Windows 10/11 and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build.

```powershell
dotnet build -c Release
dotnet publish src\GameSaveSync.Cli   -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
dotnet publish src\GameSaveSync.Agent -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish

publish\gss.exe config language en     # interface in English
publish\gss.exe agent install          # starts with Windows, Start menu shortcut
publish\gss.exe ui                     # opens the interface
```

On a new machine you only need `gss-agent.exe` (plus the .NET 8 Runtime, or publish with `--self-contained true`):
open it, click the tray icon, paste your Microsoft application ID, sign in (use **“Use a code”** on handhelds) and bring the
games from the cloud. The game database downloads itself the first time.

### OneDrive setup (once)

1. In <https://entra.microsoft.com> › *App registrations* › **New registration**: name `GameSaveSync`, account types
   *any organizational directory and personal Microsoft accounts*, redirect URI of type **Public client / native** =
   `http://localhost`.
2. *Authentication* › enable **Allow public client flows**.
3. *API permissions* › Microsoft Graph › Delegated › **Files.ReadWrite.AppFolder**.
4. Copy the **Application (client) ID** and paste it in the interface (or `gss config cloud-client-id <id>`).

## How sync decides

| Changed here | Changed in the cloud | What happens |
|:---:|:---:|---|
| no | no | Nothing (already equal) |
| yes | no | Uploads this machine's saves |
| no | yes | Restores the cloud's (after a safety copy) |
| yes | yes | **Conflict**: nothing is touched; resolve it in the interface or with `--keep-local` / `--keep-cloud` |

## Project layout

```
src/GameSaveSync.Core    Library: manifest, detection, scan, backup/restore, cloud, agent, interface server
src/GameSaveSync.Cli     Command line (gss)
src/GameSaveSync.Agent   Windowless background agent (gss-agent)
tests/GameSaveSync.SmokeTests   Dependency-free tests (dotnet run)
```

## Credits and licences

- Code: [MIT](LICENSE).
- Save locations: [Ludusavi manifest](https://github.com/mtkennerly/ludusavi-manifest), derived from the
  [PCGamingWiki](https://www.pcgamingwiki.com/). It is downloaded at run time and **not** distributed in this repository;
  check the original licences before redistributing.
- YAML: [YamlDotNet](https://github.com/aaubry/YamlDotNet) (MIT). Fonts: Press Start 2P and VT323 (SIL OFL 1.1, see `assets/fonts/`).

See the Portuguese [README](README.md) for the full documentation (troubleshooting, platform detection, agent details).
