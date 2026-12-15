<!-- chapter-id: ch06-wireguard-split-tunnel -->
# Capítulo 6 — WireGuard e uma rota explícita de túnel dividido

Os capítulos anteriores construíram um transporte para aprender. Aqui o
WireGuard do Linux cuida da criptografia, do acordo de chaves e do tráfego
entre pares. O HiKablue ainda decide quem recebe um IP, aplica e confirma as
mudanças e libera a reserva depois de confirmar a revogação.

## Da chave local à sessão ativa

1. O `vpn-cli` gera uma chave privada com `wg genkey`, deriva a pública
   localmente com `wg pubkey` e envia a chave pública por HTTPS.
2. O plano de controle em C# escolhe um nó WireGuard, reserva um endereço
   IPv4 no PostgreSQL e grava o comando na outbox. O stream gRPC
   autenticado entrega a chave pública e o IP reservado ao agente Go.
3. O agente instala a chave pública com o IP atribuído como entrada
   `/32` de AllowedIPs. Ele lê a configuração do kernel antes de enviar o
   ACK que ativa a sessão.
4. A resposta ativa inclui a chave pública e o endpoint UDP do nó. O
   cliente instala a chave privada pela entrada padrão e adiciona uma
   rota para o prefixo privado do serviço. O endpoint continua acessível
   pela rede subjacente.
5. A revogação remove o par do kernel e confirma sua ausência antes de
   liberar o IP. Os outros pares mantêm suas rotas e chaves.

## Lendo o código

Em [`vpn-cli.rs`](../../engine-rust/src/bin/vpn-cli.rs), a criação da sessão
acrescenta apenas dois campos para o WireGuard.

```rust
if let Some(public_key) = wireguard_public_key {
    payload["transport"] = "wireguard".into();
    payload["peerPublicKey"] = public_key.into();
}
```

- A condição escolhe o perfil WireGuard quando existe uma chave pública
  local. Os exercícios anteriores podem usar o transporte do laboratório.
- `transport` identifica o perfil usado na escolha do nó e no formato
  do comando de provisionamento.
- `peerPublicKey` é a parte que pode ser compartilhada. Os bytes privados
  ficam no processo cliente e na interface do kernel. Eles não aparecem no
  REST, na outbox nem nos argumentos do processo.

Em [`wireguard.go`](../../agent-go/wireguard.go), o provisionamento confere
o estado real do kernel antes de confirmar o resultado.

```go
applied, err := h.appliedPeers(ctx)
if err != nil {
    return err
}
if applied[peer.key] != peer.address {
    return fmt.Errorf("WireGuard peer did not install the assigned address")
}
```

- `appliedPeers` lê AllowedIPs com `wg` depois da alteração. Uma resposta
  ilegível é um erro e impede um ACK de sucesso.
- O resultado é consultado pela chave pública e precisa corresponder ao
  `/32` reservado. Se houver uma diferença, o comando pode ser reenviado
  sem marcar o par como ativo.

## Rode o exercício isolado

Siga os [pré-requisitos do laboratório](../../tests/lab/session-e2e.md#prerequisites)
no Debian. Instale `wireguard-tools` e use um kernel com suporte a
WireGuard. Rode o exercício com tráfego sintético no laboratório isolado.

```bash
tests/lab/session-e2e.sh --wireguard
```

O endpoint de teste é `192.168.50.1:51820` e o serviço HTTP privado fica em
`10.80.1.100:8080`. Cada cliente roteia `10.80.1.100/32` pela própria
interface WireGuard. O teste verifica a rota subjacente, a ausência de
rota padrão e a chave pública armazenada para cada sessão. Em um
contêiner Debian 13 sem rede externa, os dois clientes concluíram o
acordo de chaves e receberam a resposta HTTP esperada. Revogar A removeu
seu par e seu túnel enquanto B continuou recebendo respostas. Encerrar o
agente removeu a interface que ele possuía.

Reconectar o canal de controle gerou um snapshot que removeria um par de
teste. A proteção preservou o par até um administrador autorizar aquele
snapshot pela instância do backend, revisão e hash.

Uma VM Debian 13 também se conectou a um nó WireGuard em um host Debian 13
por uma rede isolada. O cliente conferiu a rota dividida, o acordo de
chaves, o tráfego bidirecional e o HTTP. A revogação liberou a concessão
de IP e cada lado removeu sua interface ao encerrar.

Se o plano de controle mostra `active` mas o HTTP falha, confira a rota
até o endpoint e o horário do último acordo com `wg show`. Se o acordo
funcionar, confira a rota do serviço e o caminho de volta. Um erro de
propriedade de interface indica que outro processo possui o nome ou que
falta o registro de propriedade no diretório de estado.

## Exercício — preserve a rede subjacente

Preveja o que acontece ao configurar `192.168.50.0/24` como rota do
túnel dividido e manter o mesmo endpoint. Dica: compare o destino dos
pacotes UDP criptografados com a rota proposta. Confira a resposta com
`wireguard_cli_keeps_the_endpoint_on_the_underlay` nos testes Rust.
O cliente recusa a configuração antes de instalar a interface.

## Glossário

- **WireGuard** é o transporte VPN do Linux usado aqui. `wg` é sua
  ferramenta de configuração e inspeção. `genkey` cria a chave privada
  e `pubkey` deriva a pública.
- **AllowedIPs** associa prefixos a um par para selecionar pacotes e
  validar endereços de origem. Um `/32` representa um endereço IPv4.
- **Túnel dividido** envia apenas as rotas selecionadas pela VPN. A
  **rede subjacente** é a rede original usada pelos pacotes UDP cifrados.
- **Outbox** é a tabela de comandos pendentes do PostgreSQL. O **ACK**
  confirma que o agente aplicou e verificou um comando.
- **HTTPS** protege a conexão com a API. **gRPC** leva mensagens de
  controle ao agente. **mTLS** autentica os dois lados desse canal.
- **Namespace** é uma pilha de rede Linux com interfaces e rotas
  independentes. O laboratório separa cada cliente e o nó de saída.

## Revisões

- `r0` — Entrega o provisionamento por chave pública, o backend
  WireGuard do kernel e o túnel dividido IPv4. Registra HTTP e revogação
  com dois clientes isolados. O túnel completo tem testes separados de
  DNS, IPv6, NAT e rotas.

## Aceitação na rede de destino

Execute os modos isolados dividido, completo e com OIDC assinado antes de testar a topologia de destino. Combine os destinos aprovados, os dados sintéticos, a janela de falhas, os limites e a reversão. Complete a matriz com as medições de latência, vazão, mobilidade e limpeza. O teste no Codex parou na verificação das ferramentas WireGuard. O teste de destino está pendente.

Leia o [registro de aceitação](../../docs/wireguard-network-acceptance.md). Como exercício, escolha o endereço do serviço e o ponto UDP externo do plano aprovado. Em um túnel dividido, compare as interfaces exibidas por `ip -4 route get ADDRESS` com a referência. A primeira deve usar o túnel e a segunda a rede de base. O comando pede ao núcleo que resolva uma rota IPv4. OIDC é OpenID Connect, a camada de identidade do teste com tokens assinados.

A matriz isolada no executor hospedado passou nos três modos. O túnel completo mediu 37 ms para recuperar HTTP após a mudança de rede e 33,5 Mbit/s de TCP em cada direção.

### Verificar os dois clientes
Leia a [amostragem HTTP](../../tests/lab/http-samples.py).

```python
        p95 = samples[ceil(0.95 * len(samples)) - 1]
```

A lista ordenada contém as respostas corretas. A função de teto arredonda
para cima e subtrair um ajusta o índice que começa em zero. Com 30 respostas
corretas, qual representa o percentil 95 (p95)? Confira se é a 29ª.
Compare os dois clientes no
[laboratório isolado](../../docs/wireguard-network-acceptance.md#bounded-sample-window-in-network-namespaces).
Uma única falha reprova o teste.
