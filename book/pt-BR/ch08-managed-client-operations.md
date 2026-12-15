<!-- chapter-id: ch08-managed-client-operations -->
# Capítulo 8 — Clientes supervisionados e operação

O [capítulo 7](ch07-full-tunnel-operation.md) estabelece o túnel IPv4 e a sua
limpeza. Aqui acompanhamos o login do cliente, o reinício supervisionado, a
troca de rede e a operação do plano de controle e do banco de dados.

## Login e credenciais

No [cliente OAuth](../../engine-rust/src/bin/vpn_cli/oauth.rs), `vpn-cli login`
consulta o documento de descoberta via HTTPS, confere o emissor e obtém um
código de dispositivo. O operador digita o código exibido em um navegador. O
CLI consulta o endpoint de token no intervalo indicado pelo emissor e grava
o token de acesso, a validade e o token de renovação em um arquivo privado
vinculado à origem da API. Um bloqueio coordena renovações simultâneas, e uma
escrita atômica grava o par de tokens renovado.

O [cliente HTTP](../../engine-rust/src/bin/vpn-cli.rs) usa o token de acesso
como bearer e envia a credencial da sessão em outro cabeçalho. Renova o bearer
antes da expiração e repete a solicitação uma vez depois de um 401. O token de
acesso estabelece o proprietário, e a credencial identifica a concessão.
Se o emissor rejeitar a renovação, faça login com a mesma identidade para
recuperar uma sessão existente. A concessão VPN tem seu próprio prazo, e o
serviço supervisionado para quando esse prazo termina.

## Supervisão e troca de rede

A [unidade do cliente](../../deploy/debian/systemd/hikablue-client.service)
executa o [script do pacote](../../deploy/debian/service-scripts/hikablue-client-service)
com um diretório de estado privado. O CLI grava a solicitação e a chave de
idempotência antes de chamar a API. Após a criação, guarda o ID e a credencial
da sessão. Se uma falha interromper a criação, o novo processo repete a
solicitação. Ele recupera a interface e as rotas que criou, revoga a concessão
anterior, aguarda a confirmação do nó e pede uma nova concessão. A parada
intencional ou a revogação administrativa encerra a supervisão dessa concessão.

Durante a troca de rede, o sistema operacional escolhe outro caminho até o
mesmo nó de saída. O WireGuard aprende o novo endereço do cliente ao receber
um pacote autenticado, preservando a sessão e o IP virtual. Veja a
[configuração do par](../../engine-rust/src/bin/vpn_cli/wireguard.rs). O
keepalive de 25 segundos ajuda a manter o estado do NAT e pode ser desativado
com o valor zero. Se o caminho até o nó ou a API desaparecer, confira a
tabela principal de rotas antes de alterar as regras do túnel.

## Operação do plano de controle

O [painel](../../control-dotnet/VpnControl/Endpoints/V1/Admin/OperationsEndpoint.cs)
precisa ser habilitado. Em `/operations`, o operador fornece o token
administrativo, que o navegador mantém na memória enquanto a página estiver
aberta. O painel mostra a saúde dos nós e até 100 sessões recentes em curso.
Também permite solicitar revogação. O inventário omite o identificador do
proprietário e as credenciais.

Com a cota ativada, o [serviço de sessões](../../control-dotnet/VpnControl/Services/SessionService.cs)
serializa pedidos do mesmo proprietário, inclusive entre nós diferentes.
Conta sessões pendentes, ativas e em revogação. O HTTP 429 indica que a cota
foi atingida. A repetição idempotente devolve o resultado original. O IP
volta ao pool quando o nó confirma a remoção.

## Backups, réplica e certificados

O [timer de backup](../../deploy/debian/systemd/hikablue-backup.timer) agenda
a operação diariamente às 03:00 UTC com atraso aleatório e recupera uma
execução perdida. A unidade obtém o passfile criptografado e publica um
arquivo privado acompanhado de um manifesto de checksums. Restaure uma
amostra em um banco vazio para verificar os dados.

O [script da réplica](../../deploy/debian/bootstrap-postgres-replica.sh)
verifica a identidade TLS do primário e o backup inicial antes de publicar o
diretório de dados da réplica. Inicie o PostgreSQL da mesma versão principal
com a configuração do novo host. Confirme que uma escrita posterior ao backup
chega pela conexão criptografada. Defina o endereço da réplica e a retenção de
WAL ao configurar o primário.

O [script de emissão](../../deploy/debian/issue-certificates.sh) assina uma
CSR autorizada. O perfil de nó associa `clientAuth` à URI SPIFFE esperada. O
perfil de servidor associa `serverAuth` aos nomes DNS ou IP aprovados. As
chaves ficam no local em que foram geradas. Para renovar, assine uma CSR
para a mesma identidade e provisione uma nova versão criptografada. Veja o
[procedimento Debian](../../deploy/debian/README.md#issue-and-rotate-tls-certificates).

## Exercícios e evidências

```bash
cargo test --manifest-path engine-rust/Cargo.toml --bin vpn-cli oauth::tests
bash tests/deploy/operator-certificates.test.sh
tests/lab/session-e2e.sh --wireguard-oidc
HIKABLUE_MIN_TCP_MBIT=5 HIKABLUE_MAX_ROAM_MS=15000 tests/lab/session-e2e.sh --wireguard-full
```

O teste OAuth renova o token após um HTTP 401 e reutiliza a credencial da
mesma sessão. Com um emissor sintético que assina os tokens e a API em execução,
o HTTP continuou pela mesma sessão VPN depois que o bearer original expirou.
No laboratório isolado, o WireGuard trocou de sub-rede IPv4,
recuperou HTTP em 86 ms e mediu 33,5 Mbit/s em cada receptor TCP. A sessão,
o IP e a política de DNS foram preservados. Em contêineres PostgreSQL 16 e 17,
a réplica recebeu por TLS em loopback uma escrita feita depois do backup inicial. O teste de
emissão verificou a cadeia, os nomes autorizados e a renovação da mesma
identidade de nó.

Na VM Debian 13, o systemd reiniciou o cliente empacotado após `SIGKILL`.
A concessão anterior foi liberada, o HTTP voltou e uma parada normal limpou
o novo túnel. O timer produziu um arquivo privado cuja restauração recuperou
uma linha de teste. Reproduza os dois testes com o
[procedimento de operação](../../deploy/debian/README.md#reproduce-managed-operations).
As medições são do laboratório. Defina os requisitos de vazão, recuperação,
provedor de identidade e CA da rede de destino antes do aceite.

## Aceitação na rede de destino

Execute os modos isolados dividido, completo e com OIDC assinado antes de testar a topologia de destino. Combine os destinos aprovados, os dados sintéticos, a janela de falhas, os limites e a reversão. Complete a matriz com as medições de latência, vazão, mobilidade e limpeza. O teste no Codex parou na verificação das ferramentas WireGuard. O teste de destino está pendente.

Leia o [registro de aceitação](../../docs/wireguard-network-acceptance.md). Como exercício, escolha o endereço do serviço e o ponto UDP externo do plano aprovado. Em um túnel dividido, compare as interfaces exibidas por `ip -4 route get ADDRESS` com a referência. A primeira deve usar o túnel e a segunda a rede de base. O comando pede ao núcleo que resolva uma rota IPv4. OIDC é OpenID Connect, a camada de identidade do teste com tokens assinados.

A matriz isolada no executor hospedado passou nos três modos. O túnel completo mediu 37 ms para recuperar HTTP após a mudança de rede e 33,5 Mbit/s de TCP em cada direção.

## Failover do PostgreSQL

O [manual de failover](../../docs/postgres-failover.md) mede a janela de
recuperação do banco. Isole o primário anterior, promova a réplica, verifique
uma escrita e reconstrua o nó anterior a partir do novo primário. Reconecte o
plano de controle após verificar o novo destino de escrita. RTO é o objetivo
de tempo de recuperação. RPO é o objetivo de ponto de recuperação e mede
o trabalho perdido.

O laboratório verifica o papel retornado pelo PostgreSQL.

```bash
[[ $(standby -c 'SELECT pg_is_in_recovery()') = f ]]
```

A função `standby` executa o cliente no segundo destino. A opção `-c`
envia uma instrução SQL e o teste Bash espera falso após a promoção.
Como exercício, encontre a mesma função no membro reconstruído. Seu
resultado deve ser verdadeiro porque esse membro agora é uma réplica
somente leitura. O manual inclui a verificação independente na aplicação.

O laboratório de failover verifica que o banco promovido rejeita o mesmo
endereço quando solicitado para uma sessão diferente.
