<!-- chapter-id: ch04-data-plane-crypto -->
# Capítulo 4 — El hilo cifrado: AEAD, replay y la ventana que no perdona

*The Journey of my VPN* · Capítulo `ch04-data-plane-crypto` · Hito 4:
criptografía del plano de datos en el motor Rust y validación de sesiones

Hasta aquí el túnel hablaba en claro: cualquiera entre los dos
namespaces podía leer — y reescribir — cada datagrama. Este capítulo
pone el hilo bajo ChaCha20-Poly1305 y cuenta las tres decisiones que
separan "cifrado" de *seguro*: una clave por dirección, un nonce que
nunca se repite y una ventana de replay que solo avanza tras la
autenticación.

> **Límite del laboratorio.** El ping de la fase 2 guarda una clave
> precompartida sintética en un archivo privado y la lee con `--key-file`.
> El laboratorio de sesiones recibe las claves direccionales mediante
> `ProvisionPeer` y utiliza `--tx-key-file` y `--rx-key-file`. Las opciones
> `--key`, `--tx-key` y `--rx-key` requieren `--allow-lab-inline-keys` y
> cada una emite un aviso. Reiniciar con la misma clave reinicia el contador
> y la ventana de replay. Genera una clave sintética distinta en cada prueba.

## El formato del hilo

Cada datagrama lleva un prefijo de 14 bytes en claro, autenticado como
AAD, luego el texto cifrado y una etiqueta Poly1305 de 16 bytes:

```text
[0]     u8   versión (nibble alto, v1) | tipo (nibble bajo: 0x01 DATA, 0x02 KEEPALIVE)
[1]     u8   reservado (0x00)
[2..6]  u32  sender_index (identificador de sesión local al nodo, big-endian)
[6..14] u64  contador (big-endian)
[14..len-16)  payload cifrado
[len-16..len) etiqueta AEAD
```

Overhead total: **58 bytes** (20 IPv4 + 8 UDP + 14 + 16). Un paquete
interno de 1400 bytes sale como 1430 bytes de payload UDP — datagrama
externo de 1458, dentro de un camino de 1500 y de un PPPoE de 1492.

Dos cosas que el lector no ve en el wire:

- **El IV del AEAD no viaja**: se reconstruye como 4 bytes cero más el
  contador de 8 bytes en *little-endian* (`frame::aead_nonce`). El
  contador del encabezado es big-endian — son convenciones
  independientes.
- **El AAD protege todo el encabezado.** Antes de verificar la etiqueta,
  `open` comprueba la longitud del frame, la estructura del encabezado, el
  índice esperado del emisor y la ventana de replay sin modificarla. Un
  encabezado alterado que supera esos controles falla la autenticación.

## Una clave por dirección

La especificación exige "separate keys per direction" y el motivo es
sutil: si ambos lados cifran con la misma clave, ambos emiten el nonce
1 en su primer paquete — y un par clave/nonce repetido es reuso
catastrófico de keystream.

En el laboratorio, `--sender-index` y `--peer-index` lo resuelven sin
handshake: cada lado deriva la clave de su dirección a partir del PSK y
del índice que estampa en los paquetes:

```text
tx_key = BLAKE2s-256("hikablue-session-key-v1" ‖ index_local ‖ psk)
rx_key = BLAKE2s-256("hikablue-session-key-v1" ‖ index_peer  ‖ psk)
```

Un servidor con `--sender-index 2 --peer-index 1` y un cliente con
`--sender-index 1 --peer-index 2` derivan exactamente las mismas dos
claves en papeles invertidos. `Config::validate` exige índices
distintos y no nulos cuando `--key` está presente — índices iguales
colapsarían ambas direcciones en una sola clave, recreando el problema.

`key_epoch` identifica la generación de claves con 64 bits. El motor
guarda `egress_key` en `tx_key` (motor al par) e `ingress_key` en
`rx_key` (par al motor). `Zeroizing` borra las claves que posee la
sesión al descartarla. La época cero marca el lab estático; este borrado
no abarca los argumentos del proceso.

## El contador que se niega a morir

`SessionState::next_nonce` emite contadores desde 1 (el 0 está
reservado). `try_update` incrementa de forma atómica por debajo del último contador
permitido. El contador se queda en su límite y devuelve
`NonceExhaustionNeedsRekey` en lugar de emitir `u64::MAX - 65536`.

## La ventana de replay

`AntiReplayWindow` mantiene `last_seq` + un bitmap de 2048 bits
(`[u64; 32]`):

- `check()` es una inspección pura, ejecutada *antes* del decrypt:
  seq 0 rechazada, `last_seq − seq ≥ 2048` expirada, bit marcado =
  duplicada. Nada muta.
- `update()` corre *después* de que la etiqueta verifique — un paquete
  no autenticado nunca quema un número de secuencia. Un falsificador no
  puede adelantar la ventana.

Hay un segundo envenenador, más astuto: una copia *auténtica* del
datagrama entregada desde otro endpoint. Si `open()` autenticara antes
de comprobar el endpoint fijado, la copia extraña quemaría el nonce y
la copia legítima pasaría por duplicada. Por eso el bucle descarta por
endpoint *antes* de descifrar — y el aprendizaje del endpoint solo
ocurre después de que etiqueta + validación IPv4 + VIP interno pasen.

## Cero copias de verdad

`seal` y `open` nunca alocan: el TUN lee directo en `buf[14..]`
(headroom para el encabezado), la etiqueta cae en el tailroom de 16
bytes, y el decrypt reescribe el plaintext donde estaba el ciphertext —
`split_at_mut` entrega regiones disjuntas para AAD, cuerpo y etiqueta
sin un solo `Vec`.

[`recv_datagram`](../../engine-rust/src/forward.rs) usa `recvmsg(MSG_TRUNC)` para obtener
la longitud real del datagrama UDP. Si supera el búfer de recepción de
2048 bytes, el motor descarta el datagrama antes de analizarlo o
descifrarlo, en vez de procesar un prefijo truncado.

## Ingreso simétrico

Servidor y cliente aplican la misma regla simétrica: el paquete interno
debe ser IPv4 válido, venir del VIP del par y apuntar al VIP local —
ahora *después* de autenticado, lo que hace significativo el pin del
endpoint (un spoof no produce etiqueta válida sin la clave). El
servidor conoce al par por `--peer`; el cliente nombra la misma
expectativa con su propio `--peer <server-vip>` — la autenticación
prueba quién envió el datagrama, pero solo esta regla decide qué
direcciones internas puede llevar. Los drops cuentan por causa:
`invalid_inner_src_total`, `invalid_inner_dst_total`, `dropped_pkts`.

**Brecha conocida.** La [especificación (§6)](../../vpn-debian-specification.md#6-experimental-rust-transport) exige un
`KEEPALIVE` vacío. El motor envía keepalives vacíos, pero no comprueba esa
longitud al recibirlos. Un keepalive autenticado no vacío no se escribe en TUN.

## Rotación sin pérdida: la frontera de control

Un `--key` fijo no puede rotar. El motor ahora expone un segundo socket
Unix — `--control-sock`, 0600 por defecto, 0660 con `--control-group` — que acepta operaciones del ciclo de
vida de claves del agente del nodo en el mismo sobre JSON con prefijo de
longitud u32-BE del socket de métricas, controlado por `SO_PEERCRED`
(root, el uid del propio motor o el agente `--control-uid`). El material
de claves nunca cruza el socket de telemetría.

Las operaciones implementan un commit en dos fases con ventana de drenaje:

- `StagePeer` aloja una nueva época en un slot de staging; rx acepta de
  inmediato datagramas sellados con el nuevo `peer_index`.
- `Activate` cambia el egreso a la época en staging en un límite de
  paquete y cuenta `rotations_total`; la época vieja sigue descifrando —
  ahora está retirándose.
- `Retire` cierra el drenaje: la época sale de la tabla y sus claves se
  zeroizan.
- `RevokePeer` borra todas las épocas; el motor sigue con clave y
  descarta tráfico hasta el reprovisionamiento.

[`SessionTable`](../../engine-rust/src/sessions.rs) guarda una época
`tx`, un slot `staged` y un mapa `rx` indexado por el `sender_index`
del wire — los lectores toman el `RwLock` compartido y clonan un `Arc`,
así el camino de paquetes nunca se detiene en una rotación.
`GetSessions` y la respuesta de métricas reportan `tx_pkts`/`rx_pkts`
por época y `rx_unknown_sender_index_total`.

`PeerKeyMaterial` en el proto ganó campos explícitos `sender_index` y
`peer_index`: `lab_session_id` identifica la sesión de laboratorio entre
rekeys, mientras cada nueva época recibe índices de wire nuevos.

### Proteger el socket antes de publicarlo

En `engine-rust/src/control.rs`, la máscara del proceso (`umask`) quita los
permisos del grupo y de otros antes de enlazar el socket. Solo el propietario
del servicio debe poder escribir en el directorio padre. Con un grupo
compartido, `chgrp` cambia el grupo antes de abrir el acceso. El motor sigue
comprobando las credenciales del kernel mediante `SO_PEERCRED`.

`let frame = tokio::time::timeout(CONTROL_TIMEOUT, metrics::read_frame(&mut stream)).await??;`

Esta línea concede cinco segundos a la lectura completa. Los dos signos de
interrogación propagan los errores de plazo y de entrada/salida. Ambos
liberan el cupo de conexión y borran el búfer protegido en `metrics.rs`.
La respuesta dispone de otros cinco segundos.

En `agent-go/engine_handler.go`, comprueba ambas claves de 32 bytes y la copia
de `Peer.VirtualIp` en `virtual_ip`. En `control.go`, cada clave ocupa 64
dígitos hexadecimales en una trama que se borra al retornar. Espera un ACK
de error con el código original y sin avance de revisión para
`staged_pending`, `unknown_epoch`, `active_epoch`, `index_in_use`.

Verifica el plazo y los acuses de error.

```sh
(cd engine-rust && cargo test partial_control_frame_times_out)
(cd agent-go && go test ./... -run 'TestEngineConflictsAreFailedAcks|TestStageRejectsWrongLengthsBeforeSending')
```

En Debian 13, `cargo test --all` en `engine-rust` pasó 145 pruebas, incluida
`parent_death_signal_terminates_engine_child`. En `agent-go` pasó
`go test ./...`. El esquema actual conserva los conflictos del motor en el
texto del error con `ACK_OUTCOME_ERROR` y `ACK_ERROR_INTERNAL`.

El primer intento se detuvo tras compilar. Con PostgreSQL 17.12 instalado
localmente, los espacios de nombres de usuario de Linux permitieron repetir
la prueba sin sudo en el host. En Debian 13 ambos clientes llegaron al
servicio HTTP solo por sus túneles. Tras el reinicio ambas sesiones
conservaron sus concesiones y cambiaron de época e identificador de
transporte. B perdió el acceso con las claves antiguas. A recibió de nuevo
`hikablue-m4-ok` en la época 3. La terminación abrupta eliminó su interfaz
TUN y la ruta. El ACK de revocación liberó la concesión.

```sh
tests/lab/session-e2e-rootless.sh --safety
tests/lab/session-e2e-rootless.sh --engine-restart
```

Tras un conflicto de puerto en Docker, la repetición completa pasó las 187 pruebas del backend.

```sh
dotnet test control-dotnet/VpnControl.Tests
```

## Entrada de claves y herramientas fijadas

En Linux se pueden inspeccionar los argumentos de un proceso en ejecución.
Un archivo privado mantiene el valor hexadecimal fuera de ellos. Cada
opción de laboratorio declara el permiso explícito.

```rust
#[arg(long, conflicts_with = "key_file", requires = "allow_lab_inline_keys")]
pub key: Option<String>,
```

1. El atributo `arg` indica a Clap que `--key` acepta un valor, entra en
   conflicto con `--key-file` y requiere `--allow-lab-inline-keys`.
2. `Option<String>` guarda el valor hexadecimal cuando se pasa la opción.
   El motor emite un aviso antes de interpretar el valor.

El agente usa Go 1.27.4. `.go-version` fija la herramienta y `go.mod` la
versión del módulo. Los dos workflows Rust leen `rust-toolchain.toml` en
la raíz, que fija Rust 1.99.1. El esquema protobuf y los mensajes generados
conservan su formato en la red.

**Ejercicio.** Ejecuta `cargo test --manifest-path engine-rust/Cargo.toml --bin vpn-engine inline_keys_require_explicit_lab_opt_in`.
Lee `requires` para predecir el resultado. La prueba verifica el rechazo
sin permiso, la aceptación con permiso y que el error omite el valor.

## Lab

```bash
sudo tests/lab/netns-ping.sh   # ping real sobre el camino AEAD
```

El script genera una clave sintética, la guarda en un archivo privado
y pasa índices complementarios a los dos motores. Elimina el archivo al
terminar. `tests/lab/telemetry-demo.sh` sigue probando el modo sin cifrar.

En el [laboratorio de sesiones](../../tests/lab/session-e2e.md), el servicio
HTTP debe responder desde su propio namespace antes de que cada cliente
pruebe el túnel por el nodo de salida.

## Qué se verificó

**Base histórica (`r0`, [PR #14](https://github.com/RondineleG/HiKablue/pull/14)).**
La ejecución registrada
superó 86 pruebas Rust y el gate completo del lab (15/15). Esos resultados
describen la implementación original, no una verificación de red de `r1`.

**Revisión de endurecimiento (`r1`, [PR #17](https://github.com/RondineleG/HiKablue/pull/17)).**
En la VM de
desarrollo con Ubuntu pasaron 91 pruebas Rust y la compilación de release.
El gate local aprobó 12 verificaciones y omitió el lab con privilegios.
GitHub Actions no se inició por un bloqueo de facturación. No se repitió
el ping bidireccional del lab para esta revisión. No se verificaron el
reenvío del nodo, la conectividad de aplicaciones ni el aprovisionamiento
de claves entre procesos.

Desde la raíz del repositorio, ejecuta
`cargo test --locked --manifest-path engine-rust/Cargo.toml`. La tabla
indica qué comprueban las pruebas. El ajuste de MSS sigue aplazado hasta
la fase de túnel completo: 1360 para IPv4 interno con MTU 1400.

| Requisito | Código | Prueba |
|---|---|---|
| IV y sobrecarga IPv4 de 58 bytes | [`wire/frame.rs`](../../engine-rust/src/wire/frame.rs) | `aead_nonce_maps_counter_to_last_eight_bytes`, `overhead_constants_match_spec` |
| Contadores en el límite de la ventana de replay de 2048 paquetes | [`crypto/replay.rs`](../../engine-rust/src/crypto/replay.rs) | `boundary_minus_2047_passes_minus_2048_fails` |
| Vector publicado del [RFC 8439 A.5](https://www.rfc-editor.org/rfc/rfc8439.html#appendix-A.5), en lugar de comparar la biblioteca consigo misma | [`crypto/session.rs`](../../engine-rust/src/crypto/session.rs) | `rfc8439_vector_matches_iv_mapping` |
| Alterar el encabezado no modifica el estado de replay; un duplicado concurrente solo se acepta una vez | [`crypto/session.rs`](../../engine-rust/src/crypto/session.rs) | `bitflip_in_header_fails_auth_and_leaves_replay_untouched`, `concurrent_open_accepts_each_nonce_once` |
| Límite atómico de TX; reemplazo con epoch de 64 bits y claves nuevas | [`crypto/session.rs`](../../engine-rust/src/crypto/session.rs) | `concurrent_nonce_allocation_stops_at_the_ceiling`, `replacement_keeps_full_epoch_and_uses_fresh_directional_keys` |
| Detección de truncado UDP; ingreso simétrico en el bucle de prueba | [`forward.rs`](../../engine-rust/src/forward.rs) | `recv_datagram_reports_real_length_and_source`, `run_loop_client_and_server_scenarios` |

## Leyendo el código

### `derive_key` — `engine-rust/src/crypto/session.rs`

```rust
fn derive_key(key: &[u8; 32], index: u32) -> Zeroizing<[u8; 32]> {
    use blake2::Digest;
    let mut h = blake2::Blake2s256::new();
    h.update(b"hikablue-session-key-v1");
    h.update(index.to_be_bytes());
    h.update(key);
    let mut digest = h.finalize();
    let mut derived = Zeroizing::new([0; 32]);
    derived.copy_from_slice(&digest);
    digest.as_mut_slice().zeroize();
    derived
}
```

- La función recibe el PSK (`key`) y el índice de la dirección
  (`index`).
- `Blake2s256::new()` abre un hasher: una función que tritura cualquier
  entrada en un resumen fijo de 32 bytes.
- La etiqueta `b"hikablue-session-key-v1"` es *domain separation*:
  hace que las entradas de esta derivación sean distintas de cualquier
  otro uso del mismo PSK — una colisión entre propósitos necesitaría la
  misma etiqueta. Reduce el riesgo, sin prometer imposibilidad.
- `index.to_be_bytes()` mete el índice (big-endian) en el resumen —
  índice distinto, clave distinta. Es lo que separa las dos
  direcciones.
- `h.update(key)` incorpora el secreto al final.
- `finalize()` genera el resumen; `copy_from_slice` lo copia al búfer
  protegido y `zeroize()` borra los bytes temporales.

`SessionState::from_lab_psk` deriva las claves de los índices local y remoto.

### `check` — `engine-rust/src/crypto/replay.rs`

```rust
    pub fn check(&self, seq: u64) -> Result<(), ReplayError> {
        if seq == 0 {
            return Err(ReplayError::Reserved);
        }
        if seq > self.last_seq {
            return Ok(());
        }
        let diff = self.last_seq - seq;
        if diff >= WINDOW_SIZE {
            return Err(ReplayError::Expired);
        }
        if self.bit(diff) {
            Err(ReplayError::Duplicate)
        } else {
            Ok(())
        }
    }
```

- `seq == 0` siempre se rechaza: el 0 está reservado, el primer
  contador válido es 1.
- `seq > last_seq` pasa de inmediato — está por delante de lo visto; el
  `update()` posterior desliza la ventana.
- `diff = last_seq - seq` es la distancia hacia atrás; `diff >= 2048`
  (`WINDOW_SIZE`) expiró más allá del horizonte de la ventana.
- `self.bit(diff)` consulta el bitmap: bit 1 = ya visto → `Duplicate`;
  bit 0 = hueco legítimo → `Ok`.
- Nótese: `check` solo lee. La marca ocurre en `update()`, llamado
  únicamente después de que la etiqueta AEAD verifique.

### `activate` — `engine-rust/src/sessions.rs`

```rust
pub fn activate(&self, lab_session_id: Option<u32>, key_epoch: u64) -> Result<u64, TableError> {
    let mut state = self.state.write().unwrap();
    let (_, peer) = Self::peer_for_op(&mut state, lab_session_id)?;
    if peer
        .tx
        .as_ref()
        .is_some_and(|active| active.key_epoch() == key_epoch)
    {
        return Ok(key_epoch);
    }
    if peer.staged.as_ref().map(|s| s.key_epoch()) != Some(key_epoch) {
        return Err(TableError::UnknownEpoch(key_epoch));
    }
    let staged = peer.staged.take().unwrap();
    let previous = peer.tx.replace(staged);
    Ok(previous.map(|s| s.key_epoch()).unwrap_or(0))
}
```

- `peer_for_op` selecciona el par indicado por el comando antes de que el motor compruebe o cambie su época.
- El `write()` del `RwLock` retiene escritores y lectores juntos por unas
  pocas instrucciones — las mutaciones son raras (una por rotación), así
  que el costo desaparece frente al beneficio de no cargar `ArcSwap`.
- La primera comprobación hace `Activate` idempotente: una entrega
  repetida es un no-op confirmado, no un error.
- La segunda impide que un `Activate` fuera de orden consuma el slot de
  staging — la época pedida debe ser exactamente la que espera.
- `peer.tx.replace(staged)` es el cambio atómico: la época nueva asume
  el egreso y la antigua vuelve al `Option` — sigue en el mapa `rx` como
  *retiring* hasta que el `Retire` del agente cierre la ventana de
  drenaje.

## Glosario

- **`--key-file` / `--tx-key-file` / `--rx-key-file`** — leen la clave
  compartida, de envío o de recepción desde un archivo privado.
- **`--allow-lab-inline-keys`** — permiso explícito para usar en argumentos
  claves sintéticas de laboratorio.
- **Clap / `arg` / `Option<String>`** — analizador del CLI, atributo de
  opciones y campo Rust con una cadena opcional.
- **`cargo test --manifest-path … --bin …`** — ejecuta las pruebas del
  binario indicado en el proyecto Cargo. El nombre final filtra las pruebas.
- **`.go-version` / `go.mod` / `rust-toolchain.toml`** — fijan el ejecutable
  Go, el módulo Go y el conjunto de herramientas Rust, respectivamente.
- **AAD (Associated Authenticated Data)** — datos autenticados pero no
  cifrados; aquí, los 14 bytes del encabezado. Tocarlos rompe la
  etiqueta.
- **AEAD** — "Authenticated Encryption with Associated Data": cifrado +
  integridad en una sola operación; aquí, ChaCha20-Poly1305 (RFC 8439).
- **`Arc`** — puntero compartido con conteo atómico de referencias: cada
  lector del mapa `rx` clona un `Arc` y retiene la época sin bloquear a
  los escritores.
- **AtomicU64 / `try_update`** — Actualización atómica condicional; no se comparte un nonce.
- **BLAKE2s-256** — función hash de 32 bytes usada para derivar la
  clave de cada dirección del PSK + índice.
- **`derive_key`** — la función de arriba: transforma (etiqueta,
  índice, PSK) en la clave de una dirección.
- **Latch** — El contador queda en su límite y rechaza nuevos envíos.
- **Headroom / tailroom** — espacio reservado antes/después del payload
  en el buffer: 14B delante para el encabezado, 16B detrás para la
  etiqueta — sin realocar.
- **`--control-sock`** — socket Unix de control (0600 por defecto, 0660 con `--control-group`) por el que el
  agente envía StagePeer/Activate/Retire/RevokePeer; separado del socket
  de métricas para que las claves nunca crucen la telemetría.
- **Época (`key_epoch`)** — número de una generación de claves; cada
  rotación crea una época nueva con índices y claves nuevos, sin reutilizar
  nada.
- **`--key <64-hex>`** — PSK de laboratorio: 64 dígitos hexadecimales =
  32 bytes, pasado en ambos extremos. Solo lab.
- **`backend_instance_id`** — identificador aleatorio emitido por una
  instancia del motor; los ACK de otra instancia quedan cercados.
- **Endpoint pinning** — asociar un par cifrado con la primera dirección
  externa que autentica tráfico válido y descartar copias de otros endpoints
  antes de la verificación AEAD.
- **`lab_session_id`** — identificador numérico de sesión del plano de
  control usado como clave de la tabla; distinto de los índices wire de un
  solo uso.
- **Keepalive (0x02)** — datagrama sellado sin payload, emitido cuando
  el túnel está ocioso ≥ 25s para mantener abierto el mapeo NAT.
- **MAC / etiqueta** — los 16 bytes de autenticación del Poly1305 al
  final del datagrama; prueba de que quien escribió conocía la clave.
- **Nonce** — "number used once": el contador por dirección que
  alimenta el IV del AEAD; repetir (clave, nonce) es catastrófico.
- **PSK** — "pre-shared key": secreto de 32 bytes conocido por ambos
antes de la conversación — en el lab, se lee con `--key-file`.
- **Replay window** — el bitmap de 2048 bits que recuerda qué
  contadores recientes ya fueron autenticados.
- **`RwLock`** — lock de lectura-escritura: muchos lectores (el camino de
  paquetes) o un escritor (una rotación) a la vez — los lectores nunca se
  esperan entre sí.
- **`SO_PEERCRED`** — opción de socket Unix que revela el uid de quien
  conectó; el socket de control solo acepta root, el uid del motor o
  `--control-uid`.
- **Ventana de drenaje** — intervalo entre `Activate` y `Retire` en que
  la época antigua sigue descifrando paquetes en vuelo; la duración la
  decide el agente.
- **`--sender-index` / `--peer-index`** — el identificador de sesión
  estampado por quien envía / esperado por quien recibe; también elige
  qué clave derivada usar.
- **`split_at_mut`** — el fatiador de Rust que divide un buffer en dos
  regiones mutables disjuntas en tiempo constante.
- **Tombstone** — el registro de lo que murió: época, índices y
  *fingerprints* de las claves retiradas, para que ninguno vuelva a
  provisionarse.
- **TUN** — la interfaz virtual que entrega/recibe paquetes IP
  internos.
- **`u64::MAX − 65536`** — el techo del contador: margen antes del
  overflow para disparar `NonceExhaustionNeedsRekey`.
- **Zeroizing** — wrapper que sobrescribe la memoria con ceros al salir
  de ámbito, para que la clave no quede en RAM.

## Ejercicio — predice el wire antes de mirar

Un paquete interno de 900 bytes sale por el socket UDP. ¿Cuántos bytes
tiene el payload UDP y cuántos el datagrama IPv4 externo? Luego
comprueba:

- Payload UDP = 900 + 14 (header) + 16 (etiqueta) = **930**;
- datagrama externo = 930 + 8 (UDP) + 20 (IPv4) = **958** — bien por
  debajo del techo de 1442 internos que mantiene el externo ≤ 1500.

Y un desafío: `last_seq = 4100`. ¿Pasa `check()` un paquete con
`seq = 2051`? Pista: calcula `diff` y compara con `WINDOW_SIZE` (2048).
`diff = 2049 ≥ 2048` → `Expired`, rechazado.

## Ejercicio — conduce una rotación por el socket de control

Arranca el engine con `--control-sock /tmp/ctl.sock` y, con el laboratorio
pasando tráfico continuo, envía en orden:

1. `StagePeer` con `key_epoch=1`, `sender_index=33`, `peer_index=44` y
   dos claves de 64-hex distintas para egreso/ingreso;
2. `Activate` `key_epoch=1`;
3. tras unos segundos, `Retire` `key_epoch=0`.

Pregunta en cada paso qué `sender_index` acepta el rx. Respuestas: tras
(1) acepta el `peer_index` antiguo **y** el nuevo 44; tras (2) el egreso
ya sella con 33 mientras el ingreso sigue aceptando ambos; tras (3) solo
queda 44 — `rx_unknown_sender_index` empieza a contar rezagados de la
época muerta y `rotations_total` marca 1. Un `Retire` repetido es un
no-op exitoso, y reutilizar la época 1, el índice 33 o las mismas claves
es rechazado por el tombstone.

## Integración del milestone 4 — dos pares en un mismo motor de salida

La frontera de rotación anterior era de un solo par. El milestone 4 la
convierte en el plano de datos que el plano de control necesita: varios
clientes comparten un motor de salida y eliminar uno no puede tocar paquetes
ni endpoints de otro. La clave de la tabla es el `lab_session_id` numérico;
el `peer_index` del wire sigue siendo global y de un solo uso:

```rust
rx: HashMap<u32, (u32, Arc<SessionState>)>,
retired: Vec<Tombstone>,
used_indexes: HashSet<u32>,
```

`rx` relaciona el índice enviado por un cliente con su sesión y época, así
las épocas staged y retiring siguen descifrando sin recorrer la tabla.
`retired` conserva huellas de claves muertas. `used_indexes` impide
reemitir un índice incluso después de retirar su época. `StagePeer` y
`RevokePeer` repetidos son idempotentes; índices, épocas o huellas en
conflicto se rechazan.

El endpoint aprendido también vive por par. El servidor descarta antes de
`open` un datagrama cuya época pertenece a otro endpoint; de lo contrario
una copia falsa consumiría el nonce real en la ventana de replay. Tras la
autenticación, la fuente interna debe ser la VIP de ese par. La política de
reenvío queda deliberadamente estrecha: el cliente autoriza la VIP de
destino asignada, acepta respuestas originadas por el servicio detrás del
nodo, y el tráfico de una VIP cliente a otra VIP cliente se descarta. La
salida del servidor elige la época activa por la VIP cliente de destino.

`GetSessions` devuelve `backend_instance_id` y una entrada por par. El
agente lee esa identidad antes de abrir `NodeChannel`; un reinicio del
motor cambia el backend y los ACK dirigidos al backend anterior quedan
cercados. Los clientes del laboratorio reciben claves exactas por
`--tx-key-file`/`--rx-key-file` apuntando a archivos `0600` en el
directorio privado de la ejecución, y el laboratorio comprueba que ningún
material de clave se filtra a `/proc/<pid>/cmdline` — en dirección
inversa a la del motor. Sigue siendo transporte de claves solo de
laboratorio, no el diseño final de aprovisionamiento.

### Resultado observado del plano de datos

`tests/lab/session-e2e.sh` y `tests/lab/session-e2e.sh --drop` pasaron en
la VM Ubuntu de desarrollo. Los dos clientes recibieron `hikablue-m4-ok`
por el túnel cifrado y la sonda directa no alcanzó el servicio. Durante la
revocación de A, las solicitudes continuas de B no tuvieron fallos. La
corrida normal registró `rx_pkts=105`, `tx_pkts=105`, `dropped_pkts=4`,
`peers=1`; la de caída registró `rx_pkts=152`, `tx_pkts=151`,
`dropped_pkts=5`, `peers=1`. El laboratorio también ofrece
`tests/lab/session-e2e.sh --expire-restart`, que mata y reinicia el agente
Go con el backend activo y el plano de control inalcanzable: el agente
reiniciado aplica localmente el plazo persistido de A mientras B sigue
pasando tráfico. Los conteos varían; la línea PASS es el
resultado estable. Compilación, reenvío y conectividad HTTP se separan en
`tests/lab/session-e2e.md`.

El [PR #27](https://github.com/RondineleG/HiKablue/pull/27) repitió estos
escenarios en un contenedor Debian 13 aislado. Los dos clientes accedieron
al servicio, B siguió conectado durante la revocación de A y el agente
reiniciado aplicó el vencimiento local. Los escenarios de recuperación del
[capítulo 5](ch05-deployment-recovery.md) prueban la supervisión con
`vpn-cli` para un cliente. El escenario `--two-cli` verifica la revocación con dos
clientes gestionados por separado. El [capítulo de WireGuard](ch06-wireguard-split-tunnel.md)
repite el ejercicio con el transporte del kernel.

## Revisiones


La revisión de seguridad genera una clave nueva para el ping, exige un
permiso explícito para claves en argumentos y alinea las herramientas.

- `r8` — Verifica la rotación sin sudo en el host.
- `r7` — Registra permisos, plazos y ACK de rotación fallida.
- `r6` — Registra la repetición en Debian 13 y el alcance de la prueba de supervisión del cliente.
- `r1` — Época de 64 bits, borrado de claves, límite de nonces y vector RFC.
- `r4` — Tabla multipar, endpoints por par, claves exactas y escenarios extremo a extremo.
- `r5` — Endurecimiento de revisión (PR #21): las claves de los clientes
  llegan por `--tx-key-file`/`--rx-key-file` (archivos `0600`; las formas
  inline avisan y son mutuamente excluyentes), el laboratorio registra y
  limpia solo los recursos que crea, y `--expire-restart` prueba la
  expiración local a través de un reinicio del agente.
- `r3` — Verificado en la VM de desarrollo: 108 tests de Rust, gate local
  12/12 (lab privilegiado omitido); GitHub Actions bloqueado por cobro.
- `r0` — AEAD, ventana de replay, latch de nonce, ingreso simétrico,
  `--key`/`--sender-index`/`--peer-index`/`--keepalive-secs`, métricas
  de ingreso separadas.
- `r2` — Aclara la validación de frames y separa la evidencia histórica del lab de la ejecución local de `r1`.
- `r3` — Socket de control (`--control-sock`, `SO_PEERCRED`), `SessionTable`
  multi-época en rx, StagePeer/Activate/Retire/RevokePeer, contadores por
  época, `sender_index`/`peer_index` en el proto.
