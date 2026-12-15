<!-- chapter-id: ch07-full-tunnel-operation -->
# Capítulo 7 — Túnel completo WireGuard e operação do nó

`ch07-full-tunnel-operation` continua o [capítulo 6](ch06-wireguard-split-tunnel.md). O perfil IPv4 completo instala a rota padrão em uma tabela própria. O endpoint UDP e o endereço HTTPS fixado para o controle preservam seus caminhos originais. O cliente confirma ambos depois de aplicar a política. Quando a API usa nome de domínio, o cliente o resolve antes da ativação e o TLS continua verificando o nome.

## Leia as regras de rota e firewall

Na [política do cliente](../../engine-rust/src/bin/vpn_cli/wireguard_full.rs):

```rust
const TABLE: &str = "hikablue_client_full";
const ROUTES: &str = "51820";
const BYPASS_PRIORITY: &str = "1100";
const TUNNEL_PRIORITY: &str = "1101";
const PROTOCOL: &str = "211";
```

1. `TABLE` reúne as regras do cliente e uma cadeia que identifica o proprietário.
2. `ROUTES` guarda a rota padrão do WireGuard. A rota original continua na tabela principal.
3. `BYPASS_PRIORITY` trata primeiro os endereços IPv4 de controle e transporte.
4. `TUNNEL_PRIORITY` envia os demais pacotes IPv4 à tabela do túnel.
5. `PROTOCOL` marca as regras para a recuperação identificar os recursos criados.

O firewall permite o loopback local, bloqueia IPv6 fora da máquina e permite DNS no túnel para o servidor selecionado. O cliente cadastra esse servidor no `systemd-resolved` com o domínio raiz `~.`. A limpeza reverte o DNS do enlace e remove as regras próprias. Um registro privado e um bloqueio de arquivo permitem recuperar o enlace após encerramento forçado. Um nome temporário permite registrar o dono da interface antes de atribuir o nome configurado.

No nó de saída, [a política de encaminhamento](../../agent-go/wireguard_forwarding.go) monta os seletores:

```go
fromTunnel := fmt.Sprintf("iifname %q oifname %q ip saddr %s", tunnel, egress, pool)
toTunnel := fmt.Sprintf("iifname %q oifname %q ip daddr %s", egress, tunnel, pool)
```

1. O primeiro seletor exige que o tráfego da faixa VPN entre pelo WireGuard e saia pela interface configurada.
2. O segundo exige que o tráfego recebido saia pelo WireGuard rumo à mesma faixa. As regras limitam esse sentido a conexões estabelecidas ou relacionadas.

O nó mascara o tráfego de saída correspondente, bloqueia o restante do encaminhamento pelo túnel e limita o MSS de SYN e SYN-ACK. O perfil usa MTU interna de 1400 bytes. Com cabeçalhos comuns, o MSS TCP é de 1360 bytes e o payload UDP em IPv4 chega a 1372. O agente publica os totais de bytes recebidos e enviados e de peers instalados. Quando há uma sonda TCP configurada, o cliente informa se conseguiu conectar pela interface.

## Reproduza e opere

O cliente adiciona os sufixos DNS específicos existentes como domínios
de roteamento no enlace do túnel. As configurações DNS dos enlaces
originais ficam disponíveis para a recuperação.

Durante a recuperação do nó, um cliente já provisionado mantém a
interface, as rotas, o DNS e o firewall do túnel completo. Após o novo
ACK, o cliente atualiza o peer WireGuard na mesma interface.

Em um laboratório Debian isolado, instale os [pré-requisitos de sessão](../../tests/lab/session-e2e.md#prerequisites), `nftables`, `systemd-resolved`, `dbus`, `dnsutils`, `dnsmasq-base` e `iperf3`.

```bash
bash tests/lab/session-e2e.sh --wireguard-full
sudo bash tests/deploy/systemd-upgrade.test.sh --wireguard /path/to/release-v1 /path/to/release-v2
```

O primeiro comando verifica rota, HTTPS pela rede original, DNS no túnel, bloqueio de DNS direto e de IPv6, limites de payload e recuperação. O segundo usa uma VM Debian nova, sem rede externa, com systemd, PostgreSQL e runtime .NET. O teste exercita instalação, upgrade e rollback com credenciais WireGuard criptografadas. Consulte o [guia Debian](../../deploy/debian/README.md) e a [configuração do controle](../../control-dotnet/README.md) para usar um emissor confiável e faixas separadas por nó. Uma sessão autenticada exige token assinado e vigente com emissor, audiência, sujeito e escopo configurados. O sujeito determina quem é o dono da sessão.

Se a API provisionou a sessão e a sonda falha, verifique a rota do endpoint, o acordo de chaves, o resolvedor e os contadores do nó. Se já existir uma tabela ou interface, localize o processo e seu diretório de estado antes de alterar recursos.

## Exercício

Preveja o que acontece ao consultar diretamente o DNS original durante o túnel completo. Dica: o filtro de porta 53 roda antes da permissão geral para a interface WireGuard. Confira a previsão em UDP e TCP no [laboratório](../../tests/lab/wireguard-full.sh) e verifique que o DNS original responde quando o túnel é encerrado.

## Glossário

- **IPv4 / IPv6** são famílias de endereços. O perfil roteia IPv4 e bloqueia IPv6 fora da máquina.
- **UDP / TCP** transportam dados. WireGuard usa UDP, e o controle HTTPS e a sonda usam TCP.
- **HTTPS / TLS** protegem a API e verificam sua identidade. **DNS** traduz nomes em endereços. `~.` atribui o domínio DNS raiz ao enlace.
- **nftables** gerencia o firewall. `iifname` e `oifname` identificam a interface de entrada e saída. `ip saddr` e `ip daddr` conferem os endereços IPv4. `masquerade` usa o endereço de saída como origem.
- **NAT** traduz endereços. **MTU** limita o pacote IP inteiro. **MSS** limita os dados de um segmento TCP. **SYN** e **SYN-ACK** negociam esse tamanho. **ICMP** pode avisar que um pacote supera o limite da rota.
- **systemd** gerencia serviços e credenciais. **D-Bus** permite comunicação local com o resolvedor. `dig` consulta DNS, `dnsmasq` serve DNS de teste e `iperf3` transfere dados de teste.
- **Token de acesso** representa identidade e permissões para uma API. **Emissor**, **audiência**, **sujeito** e **escopo** identificam quem emitiu, a API de destino, o usuário e a permissão.
- **Pool** é a faixa IPv4 atribuída ao nó. O primeiro endereço utilizável fica reservado para a interface do nó.
- `bash` executa os scripts. `sudo` fornece privilégios na VM isolada. `--wireguard-full` seleciona o cenário completo e `--wireguard` seleciona o serviço empacotado no teste de VM.

## Evidências

O teste de rede Debian 13 isolado verificou rotas IPv4, DNS, filtro
IPv6, isolamento entre peers, 4 MiB por TCP em cada sentido com ICMP
filtrado, o limite de MTU para UDP e a recuperação após encerramento forçado.
O cliente também atualizou o peer na mesma interface após reiniciar o nó.
Em outra VM Debian 13 com QEMU, o systemd passou pela instalação, pelo
upgrade e pelo rollback do serviço WireGuard empacotado. Cada fase
transportou HTTP, confirmou a revogação e limpou os recursos do serviço.

## Revisões

- `r0` — Registra a política de túnel completo, a recuperação do cliente, as métricas e o perfil de implantação. O aceite na rede de destino ainda requer teste autorizado nesse ambiente.

## Aceitação na rede de destino

Execute os modos isolados dividido, completo e com OIDC assinado antes de testar a topologia de destino. Combine os destinos aprovados, os dados sintéticos, a janela de falhas, os limites e a reversão. Complete a matriz com as medições de latência, vazão, mobilidade e limpeza. O teste no Codex parou na verificação das ferramentas WireGuard. O teste de destino está pendente.

Leia o [registro de aceitação](../../docs/wireguard-network-acceptance.md). Como exercício, escolha o endereço do serviço e o ponto UDP externo do plano aprovado. Em um túnel dividido, compare as interfaces exibidas por `ip -4 route get ADDRESS` com a referência. A primeira deve usar o túnel e a segunda a rede de base. O comando pede ao núcleo que resolva uma rota IPv4. OIDC é OpenID Connect, a camada de identidade do teste com tokens assinados.

A matriz isolada no executor hospedado passou nos três modos. O túnel completo mediu 37 ms para recuperar HTTP após a mudança de rede e 33,5 Mbit/s de TCP em cada direção.
