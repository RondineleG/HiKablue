# HiKablue — ledger de execução do programa Gambs

> Retomada multi-agente. Estado vive no git. Protocolo: `Gambs.Plan`
> `PASSAGEM-DE-SESSAO.md` + Issue #10.

## Estado atual

| Campo | Valor |
|---|---|
| Fase atual | **Pós-MVP** → release assinado + aceite em redes reais |
| Último SHA | clone `main` 26/12 — conferir HEAD real |
| Branch | `feat/<slug>`/`fix/<slug>` — um branch + um PR por issue |
| Idioma | código, commits e PRs em **inglês**; ebook trilingue é exceção |
| Livro | manter as 3 edições do ebook alinhadas a cada milestone |
| Merge | **não mergear automaticamente** — PR fica aberto para validação do maintainer |
| Próxima ação | Release assinado + branch protection + aceite em redes reais autorizadas |
| Bloqueios | domínio/TLS/backup externo; credenciais de lab |
| Dependência viva | Norand.Agent já consome WireGuard via spec `hikablue-controlled-network` — mudanças aqui afetam o Norand |

## Backlog

- [x] M0–Post-MVP validados em lab (Rust engine + Go agent + .NET control + WireGuard)
- [x] Ebook "Journey of my VPN" en/es/pt-BR
- [x] Monitoramento Grafana/Prometheus em lab
- [ ] Release assinado (code signing)
- [ ] Branch protection nos repos
- [ ] Aceite em redes reais autorizadas (não-lab)
- [ ] Publicação comercial/educacional

## Convenções

- Três componentes: engine Rust, agent Go, control .NET.
- Go toolchain instalado 26/12 (go1.27.5); Rust 1.101.
- WireGuard é o transporte do peer temporário do Norand (ADR/spec
  `hikablue-controlled-network`) — contrato de sessão é sensível.

## F0-ADR-HK00 · 28/12/2026

[ADR-0003](../../.agc/adr/0003-service-identity.md) separates node and
product identity. HK-2 remains gated by HK-1. No live network acceptance.
