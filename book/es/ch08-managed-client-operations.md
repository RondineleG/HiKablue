<!-- chapter-id: ch08-managed-client-operations -->
# Capítulo 8 — Clientes supervisados y operaciones

El [capítulo 7](ch07-full-tunnel-operation.md) establece el túnel IPv4 y cómo
limpiarlo. Aquí seguimos el inicio de sesión, el reinicio supervisado, el
cambio de red y el trabajo del operador con el plano de control y la base.

## Inicio de sesión y credenciales

En [el cliente OAuth](../../engine-rust/src/bin/vpn_cli/oauth.rs), `vpn-cli
login` consulta el documento de descubrimiento por HTTPS, comprueba el emisor
y obtiene un código de dispositivo. El operador introduce en el navegador el
código que muestra el CLI. El cliente consulta el servidor al ritmo indicado por
el emisor y guarda el token de acceso, su vencimiento y el token de renovación
en un archivo privado vinculado al origen de la API. Un bloqueo coordina las
renovaciones simultáneas y una escritura atómica guarda los tokens rotados.

El [cliente HTTP](../../engine-rust/src/bin/vpn-cli.rs) envía el token de
acceso como bearer y la credencial de sesión en otro encabezado. Renueva el
bearer antes del vencimiento y reintenta una vez tras un 401. El token de
acceso establece el propietario y la credencial identifica la concesión.
Si el emisor rechaza la renovación, inicia sesión de nuevo con la misma
identidad para recuperar una sesión existente. La concesión VPN tiene su
propio vencimiento y el servicio supervisado termina cuando llega ese plazo.

## Supervisión y cambio de red

La [unidad cliente](../../deploy/debian/systemd/hikablue-client.service)
ejecuta el [script del paquete](../../deploy/debian/service-scripts/hikablue-client-service)
con un directorio de estado privado. El CLI guarda la solicitud y la clave de
idempotencia antes de consultar la API. Tras la creación, guarda el ID y la
credencial de sesión. Si un fallo interrumpe la creación, el proceso de
reemplazo repite la solicitud. Recupera sus interfaces y rutas, revoca la
concesión anterior, espera la confirmación y pide una nueva. La detención
limpia o la revocación administrativa termina la supervisión de esa concesión.

Durante el cambio de red, el sistema operativo toma otra ruta hacia la misma
salida. WireGuard aprende la nueva dirección del cliente al recibir un paquete
autenticado y conserva la sesión y la IP virtual. Consulta la
[configuración del par](../../engine-rust/src/bin/vpn_cli/wireguard.rs). La
señal de mantenimiento de 25 segundos ayuda a mantener el estado NAT y admite
cero para desactivarla. Si desaparece la ruta a la salida o al plano de control,
revisa la tabla principal del sistema antes de cambiar la política del túnel.

## Operaciones del plano de control

El [panel](../../control-dotnet/VpnControl/Endpoints/V1/Admin/OperationsEndpoint.cs)
se habilita de forma explícita. En `/operations`, el operador introduce el
token administrativo, que el navegador conserva en memoria mientras la página
está abierta. La interfaz muestra la salud de los nodos y hasta 100 sesiones
recientes en curso, y permite solicitar la revocación. El inventario omite
los datos de identidad del propietario y las credenciales.

El [servicio de sesiones](../../control-dotnet/VpnControl/Services/SessionService.cs)
serializa la creación del mismo propietario entre nodos distintos si se
habilita la cuota. Cuenta sesiones pendientes, activas y en revocación. El
código HTTP 429 indica que se alcanzó la cuota. Una repetición idempotente
conserva el resultado original. La concesión se libera cuando el nodo confirma
la retirada.

## Copias, réplica y certificados

El [temporizador](../../deploy/debian/systemd/hikablue-backup.timer) programa
copias cada día a las 03:00 UTC con un retraso aleatorio y recupera las
ejecuciones perdidas. La unidad obtiene un passfile cifrado y publica un
archivo privado con sumas de comprobación. Restaura un ejemplo en una base
vacía para comprobar que regresan los datos.

La [herramienta de réplica](../../deploy/debian/bootstrap-postgres-replica.sh)
verifica la identidad TLS del primario y la copia base antes de publicar un
directorio de réplica. Inicia PostgreSQL de la misma versión principal con las
opciones adecuadas al host. Confirma que una escritura posterior a la copia
llega por la conexión cifrada. Define la dirección de la réplica y la retención
de WAL al configurar el primario.

La [herramienta de emisión](../../deploy/debian/issue-certificates.sh) firma
una CSR autorizada. El perfil de nodo vincula `clientAuth` con la URI SPIFFE
esperada. El servidor vincula `serverAuth` con los nombres DNS o IP aprobados.
Las claves se quedan en el equipo donde se generaron. Para renovar, firma
una CSR para la misma identidad y aprovisiona otra versión cifrada. Consulta
el [procedimiento de Debian](../../deploy/debian/README.md#issue-and-rotate-tls-certificates).

## Ejercicios y resultados

```bash
cargo test --manifest-path engine-rust/Cargo.toml --bin vpn-cli oauth::tests
bash tests/deploy/operator-certificates.test.sh
tests/lab/session-e2e.sh --wireguard-oidc
HIKABLUE_MIN_TCP_MBIT=5 HIKABLUE_MAX_ROAM_MS=15000 tests/lab/session-e2e.sh --wireguard-full
```

La prueba OAuth renueva el token tras un HTTP 401 y reutiliza la credencial de
la misma sesión. Con un emisor sintético que firma los tokens y la API activa,
HTTP siguió pasando por la misma sesión VPN tras vencer el bearer inicial.
En el laboratorio aislado, WireGuard cambió de subred IPv4,
recuperó HTTP en 86 ms y alcanzó 33,5 Mbit/s en cada receptor TCP. La sesión,
la IP y la política de DNS se conservaron. En contenedores PostgreSQL 16 y 17,
la réplica recibió por TLS en loopback una escritura posterior a la copia base. La prueba de
emisión verificó la cadena, los nombres autorizados y la renovación de la
misma identidad de nodo.

En la VM Debian 13, systemd reinició el cliente del paquete tras `SIGKILL`.
Se liberó la concesión anterior, volvió HTTP y una parada normal limpió el
túnel nuevo. El temporizador produjo un archivo privado cuya restauración
recuperó una fila de prueba. Repite ambos ejercicios con el
[procedimiento de operaciones](../../deploy/debian/README.md#reproduce-managed-operations).
Las mediciones son del laboratorio. Define los requisitos de caudal,
recuperación, emisor y CA de la red de destino antes de su aceptación.

## Aceptación en la red de destino

Ejecuta los modos aislados dividido, completo y OIDC firmado antes de probar la topología de destino. Acuerda los destinos autorizados, los datos sintéticos, el período de fallos, los umbrales y la reversión. Completa la matriz con medidas de latencia, caudal, itinerancia y limpieza. La prueba de Codex se detuvo al faltar las herramientas de WireGuard. La prueba de destino está pendiente.

Lee el [registro de aceptación](../../docs/wireguard-network-acceptance.md). Como ejercicio, elige la dirección del servicio y el destino UDP externo del plan autorizado. Con el túnel dividido, compara las interfaces que muestra `ip -4 route get ADDRESS` con la referencia. La primera debe usar el túnel y la segunda la red subyacente. El comando solicita al núcleo que resuelva una ruta IPv4. OIDC es OpenID Connect, la capa de identidad de la prueba con tokens firmados.

La matriz aislada alojada superó luego los tres modos. El túnel completo midió 37 ms de recuperación HTTP tras itinerancia y 33,5 Mbit/s de TCP en cada dirección.

## Análisis de dependencias y secretos

Una dependencia puede introducir una vulnerabilidad aunque el código de la
aplicación permanezca igual. Trivy inventaría las dependencias de Cargo, Go y
NuGet declaradas en el estado confirmado del repositorio. Busca patrones de
credenciales en ese mismo estado. El flujo se ejecuta en solicitudes de
cambio, cambios en main y semanalmente.

Las pruebas del panel usan Playwright en el navegador. El gestor de paquetes
npm registra su versión en `tests/dashboard/package-lock.json`. Trivy omite
las dependencias de desarrollo de forma predeterminada. La opción
`--include-dev-deps` de [scan.sh](../../tests/security/scan.sh) las incluye.
Busca `test_dashboard_dev_dependency_is_required_and_enforced` en las
[pruebas de la política](../../tests/security/policy_test.py). ¿Por qué se
elimina la entrada del panel? La primera comprobación del resultado
bloquea un aviso de gravedad alta. La siguiente rechaza un informe incompleto
aunque los otros cuatro inventarios estén limpios.

Lee [la política](../../tests/security/policy.py) en este orden.

```python
        inventories.add(target)
```

Tras validar el formato del inventario, los nombres y las versiones de los
paquetes, la línea registra el manifiesto analizado. Un inventario ausente
bloquea el control, incluso si el informe es válido. Los avisos altos, críticos
y sin gravedad conocida lo bloquean salvo excepción exacta, con vencimiento
y vinculada a una incidencia. Cada renovación exige una nueva revisión del
mantenedor. Los hallazgos de secretos siempre lo bloquean.

En Linux x86-64, sigue el [manual](../../docs/ci-runbook.md#dependency-and-secret-scanning)
para instalar y ejecutar el analizador. Prueba la política con este comando
y lee la prueba que cambia la fecha de la excepción. Predice qué sucede
cuando vence hoy. La prueba comprueba que el control falla.

```bash
python3 -B -m unittest discover -s tests/security -p '*_test.py'
```

Si el análisis falla, revisa el acceso a la base de avisos. Un resultado
satisfactorio cubre el estado confirmado y las vulnerabilidades conocidas.

**Glosario.** Trivy es el analizador. Un aviso describe una vulnerabilidad
conocida. Cargo, los módulos de Go y NuGet gestionan dependencias de Rust,
Go y .NET. Un archivo de bloqueo registra las versiones resueltas.
`result` describe el objetivo, `Packages` enumera sus dependencias e
`inventories` registra los objetivos analizados. `python3` abre Python,
`-B` omite los archivos de bytecode, `-m unittest` ejecuta las pruebas y
`discover -s -p` selecciona el directorio inicial y el patrón de nombres.

El análisis de a5733ba bloqueó dos avisos de Go y uno de .NET. Compara las versiones siguientes con el cambio original. El archivo de módulos de Go selecciona la biblioteca de red. La referencia directa de NuGet fija la versión de criptografía para ambos grafos. Repite el análisis tras restaurar los dos archivos de bloqueo. El resultado solo cubre la base de avisos actual.

```text
golang.org/x/net v0.64.0 // indirect
<PackageReference Include="Microsoft.Bcl.Cryptography" Version="10.0.16" />
```

## Conmutación de PostgreSQL

El [manual de conmutación](../../docs/postgres-failover.md) mide el intervalo
de recuperación de la base de datos. Aísla el primario anterior, promueve la
réplica, verifica una escritura y reconstruye el nodo anterior desde el
nuevo primario. Reconecta el plano de control después de verificar el
nuevo destino de escritura. RTO es el objetivo de tiempo de recuperación.
RPO es el objetivo de punto de recuperación y mide el trabajo perdido.

El laboratorio comprueba el rol devuelto por PostgreSQL.

```bash
[[ $(standby -c 'SELECT pg_is_in_recovery()') = f ]]
```

La función `standby` ejecuta el cliente hacia el segundo destino. La opción
`-c` envía una sentencia SQL y la prueba Bash espera falso después de la
promoción. Como ejercicio, busca la misma función en el miembro reconstruido.
Debe devolver verdadero porque ahora es una réplica de solo lectura. El
manual incluye la verificación independiente en la aplicación.

El laboratorio de conmutación comprueba que la base promovida rechaza la
misma dirección cuando se solicita para una sesión distinta.

Compara las [dos pruebas de recuperación](https://github.com/RondineleG/HiKablue/actions/runs/48074863837)
de `d5bf3c3`. ¿Cuál demuestra que una revocación administrativa se conservó
al restaurar la copia? Busca `backup_audit_state` en el
[laboratorio de sesiones](../../tests/lab/session-e2e.sh). Esta función lee
el registro de auditoría, la sesión, la concesión de dirección y el estado
del comando para compararlos. La prueba de réplica mide la primera escritura
tras la promoción. Ningún tiempo mide el cambio de la aplicación a una
réplica con replicación continua.

### Verificar la protección antes de firmar

Lee la [comprobación](../../tests/security/main_rule.py).

```python
                    and check.get("context") == "Dependency and secret scan"
                    and check.get("integration_id") == 15368):
```

La primera línea compara el nombre del control. La segunda identifica a
GitHub Actions como origen. Ejecuta `python3 tests/security/main_rule.py`
con el cliente de GitHub autenticado. ¿Por qué puede fallar si el análisis
pasó? El [manual](../../docs/ci-runbook.md#required-check-for-release-candidates)
explica cómo comprobar si la regla exige ese análisis en main.

### Ejercicio de revisión · Candidato del MVP

Lee los [resultados del laboratorio](../../docs/release-security.md#mvp-candidate-lab-results)
de `64f8ef7`. ¿Por qué la ruta antigua respondió `401`, luego `404` y
finalmente `401`? Sin un token válido la ruta activa rechaza la solicitud.
La actualización desactivó la ruta y la reversión la restauró. El nodo se
registró con TLS mutuo en cada etapa. El ejercicio usó una compilación sin
firma. Repítelo tras verificar el paquete firmado de main.
