<!-- chapter-id: ch02-telemetry-loop -->
# Capítulo 2 — O motor aprende a responder: telemetria

*The Journey of my VPN* · Capítulo `ch02-telemetry-loop` · Marco 1: telemetria

O capítulo 1 construiu um túnel que encaminha bytes. Este capítulo torna o
motor *prestador de contas*: ele conta cada datagrama que vê, responde
`GetMetrics` num socket Unix, e um agente Go aprende a perguntar — com
educação, com um deadline — enquanto um plano de controle em C# mantém a
lista de quem está vivo.

> **Limite do laboratório.** Como no capítulo 1, tudo aqui roda num
> laboratório isolado e autorizado (`.agc/RULES.md` LAB-01). O socket de
> métricas ainda não tem autenticação; o heartbeat HTTP temporário responde
> só ao segredo compartilhado `X-Heartbeat-Token` até o marco do plano de
> controle trocá-lo pelo stream gRPC `NodeChannel`.

## O que construímos, e por que dividido assim

Três peças pequenas, uma por linguagem, cada uma com um trabalho que as
outras não podem fazer:

- **Motor Rust** — é dono dos contadores. `rx_bytes` incrementa em *todo*
  datagrama recebido, inclusive os que a validação descarta depois: a
  verificação do marco é "um datagrama de 5 bytes sobe o contador em cinco",
  e isso só funciona se a contagem acontece antes da filtragem. Os
  contadores vivem num `Arc<Metrics>` de `AtomicU64` com ordenamento
  relaxed, compartilhados entre o loop de pacotes e uma segunda task tokio
  que atende o socket — assim a telemetria nunca bloqueia o dataplane.
- **Agente Go** — é dono de perguntar. `FetchMetrics(ctx)` disca o socket
  Unix, escreve um frame de pedido, lê um frame de resposta. O deadline do
  `ctx` é aplicado ao próprio socket, então um par que aceita e fica mudo é
  cortado em vez de travar o laço de coleta para sempre.
- **Plano de controle C#** — é dono da escrituração.
  `POST /internal/heartbeats` registra um nó; `GET /v1/nodes` os lista.
  `lastSeen` (quando o nó falou pela última vez) e `engineHealthy` (o que o
  nó *reportou* sobre o motor dele) são campos separados, porque "calado" e
  "quebrado" são falhas diferentes.

## O frame: um comprimento, um blob JSON

O protocolo em `/run/vpn/engine.sock` é o mínimo que funciona:

```text
┌───────────────┬──────────────────────┐
│ u32 big-endian│  UTF-8 JSON envelope │
│ frame length  │  (max 1 MiB)         │
└───────────────┴──────────────────────┘
```

O pedido `{"request_id":"req-1","version":1,"op":"GetMetrics","payload":{}}` recebe um
envelope: o `request_id` eco, um `status` de `"ok"` mais um objeto `result`,
ou `"error"` mais `code`/`message`:

```json
{"request_id":"req-1","version":1,"status":"ok",
 "result":{"rx_bytes":5,"rx_pkts":0,"tx_bytes":0,"tx_pkts":0,
           "dropped_pkts":2,"peers":0,"uptime_secs":2}}
```

`AddPeer`/`RemovePeer`/`SyncPeers` dividem este socket na especificação; só
`GetMetrics` está implementado agora — ops desconhecidas recebem um envelope
`status:"error"`. O arquivo do socket é modo `0660` compartilhado por um
grupo dedicado (`--metrics-group`), então usuários fora dele não conectam, e
cada conexão tem deadline de leitura/escrita mais um teto de conexões
simultâneas — um par mudo ou ocioso não esgota descritores.

## Exercício — por que uma leitura pode devolver metade do frame

Um socket de stream é um *cano de bytes*, não uma fila de mensagens. Se o
escritor manda `LLLL{json}` em dois `write()` — ou o kernel o corta em
segmentos — um `read()` do lado do leitor pode devolver qualquer prefixo do
frame: só o comprimento, o comprimento mais três bytes de JSON, qualquer
coisa. A correção tem sempre a mesma forma: ler o comprimento de 4 bytes com
`read_exact`, alocar, e `read_exact` o corpo. Em Rust,
`tokio::io::AsyncReadExt::read_exact` itera até encher o buffer; em Go,
`io.ReadFull` faz o mesmo.

`engine-rust/src/metrics.rs` reproduz a patologia num teste: o cliente
escreve a *requisição* em duas metades com uma pausa entre elas, e o motor
ainda monta o frame inteiro antes de responder. Apague os `read_exact` e o
teste falha exatamente do jeito que a produção falharia. A resposta sai com
`write_u32` + `write_all`, e as duas direções têm deadline.

## Exercício — o motor silencioso

E se o par aceita a conexão e não diz nada? Sem deadline, o read bloqueia
para sempre e cada coleta seguinte trava atrás dele.
`agent-go/metrics_test.go` roda um motor falso que aceita e fica mudo:
`FetchMetrics` com deadline de contexto de 150 ms devolve erro em ~150 ms,
e a chamada *seguinte* contra um motor saudável funciona — provando que o
deadline mata o read, não o laço.

## Exercício — heartbeat ausente vs. motor morto

Os `NodeRegistryTests` do C# mostram a diferença que o modelo existe para
capturar: um nó que para de bater conserva o `LastSeen` antigo (velho),
enquanto um nó que bate com `engineHealthy=false` tem `LastSeen` novo *e*
uma flag ruim à parte. "Último estado reportado" e "último contato"
respondem perguntas diferentes; confundi-los é como dashboards mentem.

## Observado, não prometido

`tests/lab/telemetry-demo.sh` roda o marco inteiro em localhost — motor sob
`sudo` (o TUN ainda precisa de `CAP_NET_ADMIN`), agente e plano de controle
sem privilégio — e imprime `telemetry-demo: PASS` só depois de observar:

1. um datagrama UDP de 5 bytes sobe `rx_bytes` em exatamente cinco;
2. `GET /v1/nodes` lista o nó carregando essas métricas;
3. após `SIGTERM`, o fetch do agente falha e o próximo heartbeat que o
   script reenvia reporta
   `engineHealthy: false`;
4. após reiniciar, `GetMetrics` volta a responder e o próximo heartbeat
   faz `GET /v1/nodes` indicar `engineHealthy: true`. O exercício usa
   `X-Admin-Token` ao consultar a lista de nós.

## Lendo o código

O handler de métricas chama `read_frame()`. O socket de controle compartilha essa função de `engine-rust/src/metrics.rs`:

```rust
pub(crate) async fn read_frame(stream: &mut UnixStream) -> io::Result<Vec<u8>> {
    let read = async {
        let len = stream.read_u32().await?;
        if len > MAX_FRAME {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                format!("frame of {len} bytes exceeds {MAX_FRAME}"),
            ));
        }
        let mut frame = vec![0u8; len as usize];
        stream.read_exact(&mut frame).await?;
        Ok::<_, io::Error>(frame)
    };
    tokio::time::timeout(IO_DEADLINE, read)
        .await
        .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "read deadline"))?
}
```

- `read_u32` é `AsyncReadExt::read_u32`: quatro bytes, big-endian — o mesmo
  comprimento que o agente Go escreve com
  `binary.Write(..., binary.BigEndian, ...)`.
- O comprimento é verificado *antes* do `vec!` alocar: um par hostil ou
  quebrado não consegue fazer o motor alocar 4 GiB por um "frame".
- A rejeição constrói um erro real: `io::Error::new` embrulha a
  classe `io::ErrorKind::InvalidData` mais uma mensagem `format!` que nomeia
  o tamanho do infrator. A mensagem vai para o stderr do motor — o loop do
  socket registra a falha e fecha a conexão sem frame de resposta, então o
  par vê um EOF, não este texto.
- `read_exact` é a correção do exercício de leitura parcial — continua
  lendo até `frame` encher, não importa como o kernel picou os bytes.
- `timeout(IO_DEADLINE, read)` é a correção do par silencioso: o prazo
  cobre a leitura *inteira* — dez segundos para o frame completar, não dez
  segundos entre bytes.

| Arquivo | O que faz |
|---|---|
| `engine-rust/src/metrics.rs` | Contadores `Metrics`; `bind()` testa caminho velho-vs-vivo, fixa `0660`, `chgrp` opcional; `serve()` aceita com teto de conexões + deadline de I/O; `handle()` lê/escreve o envelope JSON |
| `engine-rust/src/forward.rs` | Incrementa contadores em cada caminho do dataplane (`rx_bytes` antes de validar, `dropped_pkts` em cada descarte — inclusive pacotes de saída sem par aprendido); o cliente fixa `peers=1` para o remoto |
| `engine-rust/src/cli.rs` | Flags `--metrics-sock` (default `/run/vpn/engine.sock`) e `--metrics-group` |
| `agent-go/metrics.go` | `FetchMetrics(ctx)` — dial, deadline + vigia de cancelamento, escreve o envelope, `io.ReadFull` a resposta, decodifica `result` |
| `agent-go/cmd/vpn-agent/main.go` | CLI de uma chamada que imprime as métricas |
| `control-dotnet/VpnControl/Services/NodeRegistry.cs` + `Services/NodeService.cs` | Tabela de nós em memória: `lastSeen` e `engineHealthy` separados; `NodeService` responde em `RequestResult` |
| `control-dotnet/VpnControl/UseCases/Nodes/` | `RegisterNodeHeartbeatUseCase` e `GetNodesUseCase` — implementações de `IUseCase<TRequest, TResponse>` |
| `control-dotnet/VpnControl/Requests/` + `Endpoints/Base/` | `RequestResult`/`EResultStatus` (result pattern do OnForkHub) e `BaseEndPoint<Node>` — status → `ApiResponse` + código HTTP |
| `control-dotnet/VpnControl/Program.cs` | bootstrap + guarda loopback + DI por convenção; classes de endpoint `BaseEndPoint<Node>, IEndpointAsync` em `Endpoints/` |
| `tests/lab/telemetry-demo.sh` | Aceitação ponta a ponta: +5 bytes, queda, recuperação no socket e no plano de controle; recusa `hktelem0` pré-existente |
| `io::Error::new` / `InvalidData` / `format!` | Constrói um erro de E/S da classe "dados inválidos" com uma mensagem formatada — usado para rejeitar um frame grande demais. |

## Glossário

- **Socket `AF_UNIX`** — família de endereços para IPC no mesmo host: o
  endpoint é um caminho no filesystem, não um IP:porta.
- **`AddVpnControl` / `MapRegisteredEndpointsAsync`** — os dois métodos
  de extensão que o `Program.cs` chama: um registra `NodeRegistry`,
  endpoints, use cases e services no contêiner de DI por convenção, o
  outro deixa cada classe `IEndpointAsync` mapear sua própria rota.
- **`AtomicU64` / ordenamento relaxed** — contador de 64 bits atualizável
  concorrentemente sem locks; `Relaxed` significa "sem garantias extras de
  sincronização", que é tudo que contadores independentes precisam.
- **`CAP_NET_ADMIN`** — capability do Linux necessária para criar/configurar
  uma interface TUN; por isso o motor roda com `sudo` e o agente não.
- **`// coverage: lab-only begin` / `end`** — marcadores em Rust ao redor do
  código que só roda com privilégios (abertura do `/dev/net/tun` +
  `TUNSETIFF`, configuração da interface, bootstrap do `main`);
  `tests/coverage.sh` exclui essas linhas do total porque quem as exercita
  são os passos de laboratório, não os testes unitários.
- **`coverage.sh` / `TEST-02`** — o passo do gate que falha abaixo de 90%
  de cobertura por componente: linhas de Rust (`llvm-cov`, código de teste
  excluído), statements de Go (`-coverpkg=./...`), linhas de C# (coverlet).
- **`ctx` / deadline de contexto** — a forma do Go de carregar "desistir
  depois de T" para chamadas bloqueantes; aqui aplicado a reads/writes do
  socket.
- **`IEndpointAsync`** — a pequena interface que toda classe de endpoint
  implementa (`Task RegisterAsync(WebApplication)`), mantendo o registro
  de rotas fora do `Program.cs`: o registro ou mapeia a rota ou lança,
  e o próprio startup é o canal de falha.
- **`io.ReadFull` / `read_exact`** — helpers ler-até-encher-o-buffer que
  transformam semântica de stream em semântica de frames.
- **`lastSeen`** — timestamp do último heartbeat, separado do último
  *estado reportado* do motor do nó.
- **Frame com prefixo de comprimento** — framing que envia a contagem de
  bytes antes do payload, para o leitor saber quanto montar.
- **`LoopbackGuard`** — a verificação de arranque que inspeciona as URLs
  configuradas e recusa subir num bind fora do loopback enquanto a entrada
  de heartbeats é um stand-in de laboratório.
- **`0660` + grupo dedicado** — modo do socket Unix que dá acesso ao dono e
  ao grupo nomeado; a forma do procedimento de laboratório de compartilhar o
  socket do motor com o agente sem privilégio sem abri-lo a todo usuário
  local.
- **`request_id` / envelope** — o invólucro JSON exigido pelo contrato do
  socket: id da requisição + versão + op + payload na ida, id eco + status +
  result-ou-erro na volta, para casar respostas com requisições.
- **Heartbeat** — sinal periódico "estou aqui" de um nó; POST HTTP
  temporário até o canal gRPC chegar no marco do plano de controle.
- **`HeartbeatEndpoint` / `GetNodesEndpoint`** — as classes que abrigam
  `POST /internal/heartbeats` e `GET /v1/nodes`, para o `Program.cs`
  continuar sendo só bootstrap.
- **`RequestResult` / `IUseCase` / `BaseEndPoint<T>`** — o result pattern
  do OnForkHub em torno do qual a API se organiza: um use case devolve um
  `RequestResult<T>` com um `EResultStatus`, e o `BaseEndPoint` mapeia esse
  status para o código HTTP mais o envelope `ApiResponse`.
- **`HttpContractTests` / `WebApplicationFactory`** — a suíte de contrato
  HTTP e o host em que ela roda: `WebApplicationFactory` hospeda a
  aplicação real em memória (sem porta, sem Kestrel), então os testes
  exercem rotas e JSON exatamente como um cliente os vê.

## Notas de revisão

- `r15` — Documenta a verificação de que a API reflete a recuperação após o reinício do engine.

- `r14` — Atualiza o trecho do prazo de leitura das métricas conforme o código.
- `r13` — Limitações documentadas fechadas: heartbeats exigem o segredo
  compartilhado `X-Heartbeat-Token` (o arranque recusa sem
  `VpnControl:HeartbeatToken`), o payload fica limitado (`node_id` ≤ 128,
  ≤ 64 chaves de métrica ≤ 64 caracteres cada, violações respondem 422) e
  nós que param de bater expiram do registro após 10 minutos.
- `r12` — Registro simplificado: `RegisterAsync` volta a devolver um
  `Task` simples — o `RequestResult<EndpointRegistrationResponse>` tipado
  e o leitor de metadados `DescribeLastMapped` eram cerimônia que ninguém
  consumia, então `EndpointRegistrationResponse` e `EndpointMappingTests`
  também saíram. `MapRegisteredEndpointsAsync` só espera cada registro;
  um quebrado lança exceção e aborta o startup.
- `r11` — Endurecimento pós-merge: o `NodeRegistry` agora entrega
  snapshots de `Node` desacoplados, montados dentro do lock (heartbeats
  não correm mais com um `ToView()`), `Node` copia os dicionários de
  métricas do chamador, e o `BaseEndPoint` responde 500 só com o título
  genérico — os detalhes da exceção vão para o `ILogger` com o
  correlation id, nunca para o response. O coletor de cobertura ganhou
  sua própria suíte (`tests/coverage.test.sh`) sobre `coverage-lib.sh` e
  os parsers `lcov-percent.py`/`cobertura-percent.py`.
- `r10` — Gate de cobertura (TEST-02): `tests/coverage.sh` agora falha o
  gate abaixo de 90% por componente. `run` foi dividido para `run_loop` ser
  testável com um socketpair como TUN; `main` virou um `run(args)` testável
  em Go; o guard de inicialização foi para
  `LoopbackGuard.EnforceLoopbackOnly`.
- `r9` — `RegisterAsync` não repete mais nome/rota/verbo: devolve
  `DescribeLastMapped(app)`, que lê o registro do endpoint recém-mapeado
  (`IEndpointNameMetadata`, `RoutePattern`, `IHttpMethodMetadata`).
- `r8` — `EndpointMappingTests` prova que o mapeador lança
  `InvalidOperationException` (nome do endpoint + erro) quando um
  registrante falha; como o `Program.cs` aguarda o mapeamento antes do
  `app.Run()`, essa exceção aborta a inicialização.
- `r7` — Registro tipado: `RegisterAsync` agora devolve
  `RequestResult<EndpointRegistrationResponse>` — a rota mapeada como
  objeto tipado — e o `MapRegisteredEndpointsAsync` consome o resultado
  (lança em falha, loga cada `METHOD /rota` registrada).
- `r6` — Verificação de contrato: `HttpContractTests`
  (WebApplicationFactory) prova o envelope `ApiResponse` de ponta a
  ponta — `202` + nó em `data` para heartbeat válido, `422` para
  `nodeId` em branco, lista de nós em `data` no `GET /v1/nodes`. O corpo
  do 202 também carrega o envelope, então toda resposta *que nossos
  handlers produzem* tem o mesmo formato — um corpo malformado ainda é
  respondido pelo `ProblemDetails` do framework antes do nosso código
  rodar.
- `r5` — Reorganização, segunda passada: a API agora espelha o layout do
  MinimalTemplate — as classes de endpoint são
  `BaseEndPoint<Node>, IEndpointAsync` com `RegisterAsync`, a DI registra
  endpoints/use cases/services por convenção, os use cases moram em
  `UseCases/`, `NodeService` envolve o `NodeRegistry`, e toda resposta
  produzida por handler passa pelo result pattern
  `RequestResult`/`EResultStatus`/`ApiResponse` do OnForkHub.
- `r4` — Reorganização: `VpnControl` dividido em pastas no estilo do
  MinimalTemplate (`Endpoints/`, `Extensions/`, `Interfaces/`, `Models/`,
  `Services/`, `Security/`); `Program.cs` virou só bootstrap e as rotas
  moram em classes `IEndpoint`; glossário ampliado com os novos termos.
- `r3` — Endurecimento de revisão: o socket exige o contrato do
  envelope (`request_id`/`version`/`op`/`payload` obrigatórios, só versão
  1, envelopes de erro JSON válidos, respostas serializadas com
  serde_json); `bind()` recusa caminhos que não são socket e só remove
  sockets obsoletos; o vpn-control exige o segredo compartilhado
  `X-Heartbeat-Token` e recusa qualquer bind fora do loopback; o demo
  guarda todo o estado num diretório exclusivo por execução, recusa
  portas/interfaces ocupadas e documenta que o script — não o agente —
  reenvia o heartbeat.

- `r2` — Correções da revisão: o protocolo do socket agora usa o envelope da
  especificação (`request_id`, `version`, `op`, `status`/`result`/`error`,
  teto de 1 MiB) com deadlines de leitura/escrita e teto de conexões; o
  arquivo do socket é `0660` com `--metrics-group`; `bind()` recusa
  substituir um socket vivo; o cliente reporta seu par configurado;
  descartes sem par contam; o demo verifica a recuperação do plano de
  controle e recusa interfaces pré-existentes.
- `r1` — Telemetria do marco 1 entregue e verificada por
  `tests/lab/telemetry-demo.sh` num laboratório local: contador +5 bytes,
  queda e recuperação observadas; 32 testes de Rust, 3 de Go, 3 de C#. O
  heartbeat HTTP e o registro em memória são deliberadamente temporários —
  serão substituídos por gRPC e PostgreSQL no marco do plano de controle.

## Prometheus e Grafana

O plano de controle fornece agregados limitados a um coletor autenticado.
Um nó recente mas degradado, um nó com dado vencido, uma coleta ausente
e um zero válido têm significados diferentes. O [manual](../../deploy/monitoring/README.md)
descreve a reprodução do painel e dos alertas.

```csharp
        var recent = known.Where(node => node.LastSeen >= cutoff).ToArray();
        var healthy = recent.Where(node => node.EngineHealthy).ToArray();
```

A primeira linha mantém os nós com heartbeat recente. A segunda seleciona
aqueles que reportaram um motor saudável. Execute
`promtool test rules alerts.test.yml`. Verifique se o alerta de coleta
ausente dispara sem criar uma contagem de nós degradados. Prometheus
coleta métricas, Grafana as exibe e `promtool` testa regras. Uma medida
instantânea pode subir ou cair. `cutoff` é o limite de validade do heartbeat.

O exercício de alertas também verifica se os alertas de coleta, banco de
dados e nós são encerrados após a recuperação do sinal correspondente.

## Enviar a coleta ao RoggoR

O Collector do OpenTelemetry lê o endpoint Prometheus no host de controle com uma credencial de coleta dedicada. Ele envia OTLP, o protocolo do OpenTelemetry, em JSON comprimido com gzip sobre TLS ao RoggoR. Envie os lotes pela VPN privada e vincule a chave do RoggoR ao produtor HiKablue.

```yaml
  resource/hikablue:
    attributes:
      - key: service.name
        value: HiKablue
        action: upsert
```

`resource/hikablue` é o nome do processador na configuração do Collector. `attributes` lista os campos do recurso a atribuir. A chave `service.name` identifica o produtor. `upsert` atribui `HiKablue` a cada coleta antes da exportação. Uma fila persistente em arquivos mantém os lotes disponíveis para reenvio durante uma desconexão.

Como exercício, consulte `hikablue_sessions` no RoggoR antes de criar um peer, enquanto ele está ativo e depois que o nó confirmar a remoção. Encontre o mesmo identificador de série em um e depois em zero. Verifique se a soma do número de eventos nos buckets de um histograma HTTP coincide com a contagem total. [Configuração e reversão do Collector](../../deploy/monitoring/README.md#forward-metrics-to-roggor)

## Migração de heartbeats para NodeChannel

O exercício atual usa o mesmo NodeChannel autenticado que um agente
implantado. O [manual](../../docs/heartbeat-migration.md) identifica o caso
HTTP histórico e descreve migração e reversão.

```csharp
        if (!HeartbeatAuth.Enabled(app.Configuration))
        {
            return Task.CompletedTask;
        }
```

A primeira linha lê a configuração explícita. O retorno encerra o registro
do ponto de entrada antes de adicionar a rota. Como exercício, execute
o teste de contrato HTTP e compare o 404 da rota antiga com o 200 do
ponto de verificação de vida. HTTP 404 indica recurso inexistente. mTLS é
segurança mútua de transporte, NodeChannel é o fluxo gRPC autenticado e
`app.Configuration` contém a configuração.

O laboratório hospedado de NodeChannel verifica a telemetria, a recuperação
após a interrupção do fluxo e a expiração local das sessões durante o reinício
do agente.

Na raiz do repositório, execute os [testes do contrato HTTP](../../control-dotnet/VpnControl.Tests/HttpContractTests.cs).
O executor de testes do .NET usa `--filter` para selecionar os testes cujo
nome completo contém `HttpContractTests`. Compare a falta de token (401)
com a rota desativada (404). Só o primeiro caso chega à verificação do token.
Desativar a rota não remove a exigência da credencial na unidade do systemd.

```bash
dotnet test control-dotnet/VpnControl.Tests --filter HttpContractTests
```

### Observar uma interrupção real
Execute `bash tests/lab/session-e2e.sh --monitoring` no
[ambiente isolado](../../deploy/monitoring/README.md#live-recovery-lab).
Leia [o teste](../../tests/lab/monitoring.sh).

```bash
    wait_for 60 monitor_sample hikablue_database_up 0 || fail "database failure not visible"
```

O laço faz até 60 tentativas. A função consulta a fonte de dados do painel
e espera um zero na saúde do banco. Por que exigir uma amostra? A ausência
de dados pode indicar falha no exportador. Verifique se o alerta de coleta
permanece inativo enquanto o alerta do banco dispara.
