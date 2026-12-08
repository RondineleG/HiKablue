<!-- chapter-id: ch07-full-tunnel-operation -->
# Capítulo 7 — Túnel completo WireGuard y operación del nodo

`ch07-full-tunnel-operation` continúa el [capítulo 6](ch06-wireguard-split-tunnel.md). El perfil IPv4 completo agrega una ruta predeterminada en una tabla propia. El endpoint UDP y la dirección HTTPS fijada para el control conservan sus rutas originales. El cliente verifica ambas rutas después de instalar la política. Si la API usa un nombre, el cliente lo resuelve primero y TLS sigue verificándolo.

## Lee el código de rutas y cortafuegos

En [la política del cliente](../../engine-rust/src/bin/vpn_cli/wireguard_full.rs):

```rust
const TABLE: &str = "hikablue_client_full";
const ROUTES: &str = "51820";
const BYPASS_PRIORITY: &str = "1100";
const TUNNEL_PRIORITY: &str = "1101";
const PROTOCOL: &str = "211";
```

1. `TABLE` reúne las reglas del cliente y una cadena que identifica a su propietario.
2. `ROUTES` guarda la ruta predeterminada de WireGuard. La ruta original sigue en la tabla principal.
3. `BYPASS_PRIORITY` selecciona primero las direcciones IPv4 de control y transporte.
4. `TUNNEL_PRIORITY` envía el resto del tráfico IPv4 a la tabla del túnel.
5. `PROTOCOL` marca las reglas para identificarlas durante la recuperación.

El cortafuegos permite loopback local, bloquea IPv6 fuera del equipo y permite DNS en el túnel hacia el servidor elegido. El cliente configura ese servidor en `systemd-resolved` con el dominio raíz `~.`. La limpieza revierte el DNS del enlace y retira las reglas propias. Un registro privado y un bloqueo de archivo permiten recuperar el enlace tras una terminación abrupta. El nombre temporal de la interfaz permite registrar su propietario antes de asignarle el nombre configurado.

En el nodo de salida, [la política de reenvío](../../agent-go/wireguard_forwarding.go) forma estos selectores:

```go
fromTunnel := fmt.Sprintf("iifname %q oifname %q ip saddr %s", tunnel, egress, pool)
toTunnel := fmt.Sprintf("iifname %q oifname %q ip daddr %s", egress, tunnel, pool)
```

1. El primer selector exige que el tráfico de la red VPN entre por WireGuard y salga por la interfaz configurada.
2. El segundo exige que el tráfico entrante salga por WireGuard hacia la misma red. Las reglas limitan ese sentido a conexiones establecidas o relacionadas.

El nodo enmascara el tráfico de salida que coincide, bloquea el resto del reenvío por el túnel y limita el MSS de SYN y SYN-ACK. El perfil usa una MTU interna de 1400 bytes. Con las cabeceras habituales, el MSS de TCP es 1360 bytes y la carga UDP IPv4 llega a 1372. El agente reporta los bytes recibidos, los bytes enviados y los pares instalados. Si se configura una sonda TCP, el cliente confirma cuándo logró conectarse por la interfaz.

## Reproduce y opera

El cliente añade los sufijos DNS específicos existentes como dominios de
enrutamiento del túnel. Conserva la configuración DNS de los enlaces
originales para la recuperación.

Durante la recuperación del nodo, un cliente con túnel completo ya
aprovisionado mantiene la interfaz, las rutas, el DNS y el cortafuegos.
Después de recibir el nuevo ACK actualiza el par en la misma interfaz.

En un laboratorio Debian aislado, instala los [requisitos de sesión](../../tests/lab/session-e2e.md#prerequisites), `nftables`, `systemd-resolved`, `dbus`, `dnsutils`, `dnsmasq-base` e `iperf3`.

```bash
bash tests/lab/session-e2e.sh --wireguard-full
sudo bash tests/deploy/systemd-upgrade.test.sh --wireguard /path/to/release-v1 /path/to/release-v2
```

El primer comando comprueba rutas, HTTPS por la red subyacente, DNS por el túnel, bloqueo de DNS directo e IPv6, tamaños de carga y recuperación. El segundo usa una VM Debian nueva y aislada con systemd, PostgreSQL y el entorno .NET. Prueba instalación, actualización y reversión con credenciales WireGuard cifradas. Consulta la [guía Debian](../../deploy/debian/README.md) y la [configuración del control](../../control-dotnet/README.md) para usar un emisor confiable y redes por nodo. Las sesiones autenticadas requieren un token firmado y vigente con el emisor, la audiencia, el sujeto y el permiso configurados. El sujeto determina quién posee la sesión.

Si la sesión se aprovisiona pero falla la sonda, revisa la ruta al endpoint, el acuerdo de claves, el resolver y los contadores del nodo. Si ya existe la tabla o la interfaz, identifica primero al proceso y su directorio de estado.

## Ejercicio

Predice qué ocurre al consultar directamente el DNS original durante el túnel completo. Pista: el filtro del puerto 53 se aplica antes del permiso general de la interfaz WireGuard. Comprueba la predicción para UDP y TCP con [el laboratorio](../../tests/lab/wireguard-full.sh) y verifica que el DNS original responde después de desconectar.

## Glosario

- **IPv4 / IPv6** son familias de direcciones. El perfil enruta IPv4 y bloquea IPv6 fuera del equipo.
- **UDP / TCP** transportan datos. WireGuard usa UDP, mientras que el control HTTPS y la sonda usan TCP.
- **HTTPS / TLS** protegen la API y verifican su identidad. **DNS** traduce nombres a direcciones. `~.` asigna el dominio DNS raíz al enlace.
- **nftables** gestiona el cortafuegos. `iifname` y `oifname` identifican la interfaz de entrada y salida. `ip saddr` e `ip daddr` comparan las direcciones IPv4. `masquerade` cambia el origen a la dirección de salida.
- **NAT** cambia direcciones. **MTU** limita el paquete IP completo. **MSS** limita los datos del segmento TCP. **SYN** y **SYN-ACK** negocian ese tamaño. **ICMP** puede avisar cuando el paquete supera el límite de la ruta.
- **systemd** gestiona servicios y credenciales. **D-Bus** permite la comunicación local con el resolver. `dig` consulta DNS, `dnsmasq` sirve DNS de prueba e `iperf3` transfiere datos de prueba.
- **Token de acceso** representa identidad y permisos para una API. **Emisor**, **audiencia**, **sujeto** y **scope** identifican al emisor, la API, el usuario y el permiso.
- **Pool** es el rango IPv4 asignado al nodo. La primera dirección utilizable queda reservada para la interfaz del nodo.
- `bash` ejecuta las pruebas y `sudo` aporta privilegios en la VM aislada. `--wireguard-full` selecciona el escenario completo y `--wireguard` el servicio empaquetado en la prueba de VM.

## Evidencia

La prueba de red Debian 13 aislada comprobó rutas IPv4, DNS, el filtro
IPv6, el aislamiento entre pares, 4 MiB por TCP en cada sentido con ICMP
filtrado, el límite MTU para UDP y la recuperación tras un cierre forzado.
El cliente también actualizó el par en la misma interfaz tras reiniciar
el nodo. En otra VM Debian 13 con QEMU, systemd completó la instalación,
actualización y reversión del servicio WireGuard empaquetado. Cada fase
transportó HTTP, confirmó la revocación y limpió los recursos del servicio.

## Revisiones

- `r0` — Documenta la política de túnel completo, la recuperación, las métricas y el perfil de despliegue. La aceptación en la red de destino requiere una prueba autorizada allí.

## Aceptación en la red de destino

Ejecuta los modos aislados dividido, completo y OIDC firmado antes de probar la topología de destino. Acuerda los destinos autorizados, los datos sintéticos, el período de fallos, los umbrales y la reversión. Completa la matriz con medidas de latencia, caudal, itinerancia y limpieza. La prueba de Codex se detuvo al faltar las herramientas de WireGuard. La prueba de destino está pendiente.

Lee el [registro de aceptación](../../docs/wireguard-network-acceptance.md). Como ejercicio, elige la dirección del servicio y el destino UDP externo del plan autorizado. Con el túnel dividido, compara las interfaces que muestra `ip -4 route get ADDRESS` con la referencia. La primera debe usar el túnel y la segunda la red subyacente. El comando solicita al núcleo que resuelva una ruta IPv4. OIDC es OpenID Connect, la capa de identidad de la prueba con tokens firmados.

La matriz aislada alojada superó luego los tres modos. El túnel completo midió 37 ms de recuperación HTTP tras itinerancia y 33,5 Mbit/s de TCP en cada dirección.
