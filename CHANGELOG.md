# Changelog

## 0.1.0 — Fase 1: núcleo local (em desenvolvimento)
- Importação e cache do manifesto do Ludusavi (download condicional com ETag).
- Deteção de jogos: Steam, GOG, Epic, registo do Windows e pastas definidas pelo utilizador.
- Matching jogo → manifesto por IDs de loja, nome (com normalização de versões/edições), alias e pasta.
- Scan de saves com placeholders, wildcards (`*`, `?`, `**`), tags `save`/`config` e exclusões por jogo.
- Backup em ZIP com versões, deteção de alterações e hashes SHA-256.
- Restauro com backup de segurança e verificação de integridade.
- CLI `gss` com assistente de primeira execução (`gss setup`).
