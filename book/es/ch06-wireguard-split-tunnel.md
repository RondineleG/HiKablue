<!-- chapter-id: ch06-wireguard-split-tunnel -->
# Capítulo 6 — WireGuard y una ruta explícita de túnel dividido

Los capítulos anteriores construyeron un transporte para aprender. Aquí
WireGuard en Linux se ocupa del cifrado, el acuerdo de claves y el tráfico
entre pares. HiKablue sigue decidiendo quién recibe una IP, aplica y
confirma los cambios y libera la concesión tras confirmar la revocación.

## De una clave local a una sesión activa

1. `vpn-cli` genera una clave privada con `wg genkey`, deriva la pública
   localmente con `wg pubkey` y envía la clave pública por HTTPS.
2. El plano de control C# selecciona un nodo WireGuard, reserva una
   dirección IPv4 en PostgreSQL y escribe un comando en la outbox. El
   stream gRPC autenticado envía al agente Go la clave pública y la
   dirección concedida.
3. El agente instala la clave pública con la dirección asignada como
   entrada `/32` de AllowedIPs. Lee la configuración del kernel antes
   de enviar el ACK que activa la sesión.
4. La respuesta activa incluye la clave pública y el endpoint UDP del
   nodo. El cliente instala su clave privada por la entrada estándar y
   añade una ruta al prefijo privado del servicio. El endpoint sigue
   siendo accesible por la red subyacente.
5. La revocación retira el par del kernel y confirma su ausencia antes
   de liberar la concesión. Los demás pares conservan sus rutas y claves.

## Leyendo el código

En [`vpn-cli.rs`](../../engine-rust/src/bin/vpn-cli.rs), la creación de la
sesión añade solo dos campos para WireGuard.

```rust
if let Some(public_key) = wireguard_public_key {
    payload["transport"] = "wireguard".into();
    payload["peerPublicKey"] = public_key.into();
}
```

- La condición selecciona el perfil WireGuard cuando hay una clave
  pública local. Los ejercicios anteriores pueden usar el transporte de
  laboratorio.
- `transport` identifica el perfil para elegir el nodo y el formato del
  comando de aprovisionamiento.
- `peerPublicKey` es la parte que se puede intercambiar. Los bytes
  privados quedan en el proceso cliente y su interfaz del kernel. No
  aparecen en REST, la outbox ni los argumentos del proceso.

En [`wireguard.go`](../../agent-go/wireguard.go), el aprovisionamiento
comprueba el estado real del kernel antes de confirmar el resultado.

```go
applied, err := h.appliedPeers(ctx)
if err != nil {
    return err
}
if applied[peer.key] != peer.address {
    return fmt.Errorf("WireGuard peer did not install the assigned address")
}
```

- `appliedPeers` lee AllowedIPs mediante `wg` después del cambio. Una
  respuesta ilegible es un error y evita un ACK exitoso.
- El resultado se busca por clave pública y debe coincidir con la
  dirección `/32` concedida. Si difiere, el comando se puede volver a
  enviar sin marcar al par como activo.

## Ejecuta el ejercicio aislado

Sigue los [requisitos del laboratorio](../../tests/lab/session-e2e.md#prerequisites)
en Debian. Instala `wireguard-tools` y usa un kernel con WireGuard.
Ejecuta el ejercicio con tráfico sintético en el laboratorio aislado.

```bash
tests/lab/session-e2e.sh --wireguard
```

El endpoint de prueba es `192.168.50.1:51820` y el servicio HTTP privado
está en `10.80.1.100:8080`. Cada cliente enruta `10.80.1.100/32` por su
propia interfaz WireGuard. La prueba comprueba la ruta subyacente, la
ausencia de ruta predeterminada y la clave pública guardada para cada
sesión. En un contenedor Debian 13 sin red externa, ambos clientes
completaron el acuerdo de claves y recibieron la respuesta HTTP esperada.
Al revocar A se eliminaron su par y su túnel mientras B siguió recibiendo
respuestas. Al detener el agente se eliminó su interfaz.

Al reconectar el canal de control, se generó una instantánea que
eliminaría un par de prueba. La protección conservó el par hasta que un
administrador autorizó esa instantánea por su instancia del backend,
revisión y hash.

Una máquina virtual Debian 13 también llegó a un nodo WireGuard en un host
Debian 13 mediante una red aislada. El cliente comprobó la ruta dividida, el
acuerdo de claves, el tráfico bidireccional y HTTP. La revocación liberó la
concesión y cada lado eliminó su interfaz al salir.

Si el plano de control muestra `active` y falla HTTP, comprueba la ruta al
endpoint y la hora del último acuerdo mediante `wg show`. Si el acuerdo
funciona, revisa la ruta al servicio y el camino de retorno. Un error de
propiedad de interfaz indica que el nombre pertenece a otro proceso o
que falta el registro de propiedad en el directorio de estado.

## Ejercicio — protege la red subyacente

Predice qué pasa si configuras `192.168.50.0/24` como ruta del túnel
dividido y conservas el mismo endpoint. Pista: compara el destino de los
paquetes UDP cifrados con la ruta. Comprueba la respuesta con
`wireguard_cli_keeps_the_endpoint_on_the_underlay` en las pruebas Rust.
El cliente rechaza la configuración antes de instalar la interfaz.

## Glosario

- **WireGuard** es el transporte VPN de Linux utilizado aquí. `wg` es su
  herramienta de configuración e inspección. `genkey` crea una clave
  privada y `pubkey` deriva la pública.
- **AllowedIPs** asocia prefijos a un par para seleccionar paquetes y
  validar direcciones de origen. Un `/32` es una dirección IPv4.
- **Túnel dividido** envía rutas seleccionadas por la VPN. La
  **red subyacente** es la original por donde pasan los paquetes UDP cifrados.
- **Outbox** es la tabla de comandos pendientes de PostgreSQL. El **ACK**
  confirma que el agente aplicó y verificó un comando.
- **HTTPS** protege la conexión con la API. **gRPC** lleva los mensajes de
  control al agente. **mTLS** autentica los dos extremos de ese canal.
- **Namespace** es una pila de red Linux con interfaces y rutas
  independientes. El laboratorio separa los clientes y el nodo de salida.

## Revisiones

- `r0` — Añade el aprovisionamiento por clave pública, el backend
  WireGuard del kernel y el túnel dividido IPv4. Registra HTTP y
  revocación con dos clientes aislados. El túnel completo tiene pruebas
  separadas de DNS, IPv6, NAT y rutas.

## Aceptación en la red de destino

Ejecuta los modos aislados dividido, completo y OIDC firmado antes de probar la topología de destino. Acuerda los destinos autorizados, los datos sintéticos, el período de fallos, los umbrales y la reversión. Completa la matriz con medidas de latencia, caudal, itinerancia y limpieza. La prueba de Codex se detuvo al faltar las herramientas de WireGuard. La prueba de destino está pendiente.

Lee el [registro de aceptación](../../docs/wireguard-network-acceptance.md). Como ejercicio, elige la dirección del servicio y el destino UDP externo del plan autorizado. Con el túnel dividido, compara las interfaces que muestra `ip -4 route get ADDRESS` con la referencia. La primera debe usar el túnel y la segunda la red subyacente. El comando solicita al núcleo que resuelva una ruta IPv4. OIDC es OpenID Connect, la capa de identidad de la prueba con tokens firmados.

La matriz aislada alojada superó luego los tres modos. El túnel completo midió 37 ms de recuperación HTTP tras itinerancia y 33,5 Mbit/s de TCP en cada dirección.

### Comprobar ambos clientes
Lee el [muestreo HTTP](../../tests/lab/http-samples.py).

```python
        p95 = samples[ceil(0.95 * len(samples)) - 1]
```

La lista ordenada contiene las respuestas correctas. La función de techo
redondea hacia arriba y restar uno ajusta el índice que empieza en cero.
Con 30 respuestas correctas, ¿cuál da el percentil 95 (p95)? Comprueba que
es la número 29. Compara ambos clientes en el
[laboratorio aislado](../../docs/wireguard-network-acceptance.md#bounded-sample-window-in-network-namespaces).
Un solo fallo invalida la prueba.
