<!-- chapter-id: ch09-administrative-authorization -->
# Autorización administrativa

Un token de acceso verificado establece la identidad administrativa.
La API reutiliza el emisor y la audiencia configurados y exige un sujeto
único, una firma vigente, el ámbito administrativo y el rol correspondiente.
El lector inspecciona nodos, sesiones e instantáneas. El operador y el
aprobador tienen una mutación cada uno, pendiente de la migración de
auditoría. Los propietarios conservan su identidad y su permiso de sesión.

```csharp
        var subject = SingleString(principal.FindAll("sub"), 256);
        var issuer = SingleString(principal.FindAll("iss"), 512);
```

La primera línea exige un sujeto único de hasta 256 caracteres. La segunda
limita el identificador del emisor verificado. El atributo de rol se
compara con los tres valores del [manual](../../control-dotnet/README.md#administrative-authorization).

Ejecuta `SessionHttpTests` de .NET con los [requisitos de CI](../../docs/ci-runbook.md#validate-a-change-locally).
Busca el caso que combina la cabecera compartida con un token de otro
emisor. La lista debe devolver 401 aunque la cabecera tenga el valor
anterior. El despliegue selecciona un modo y la compatibilidad caduca en
la fecha configurada.

**Glosario.** OIDC es OpenID Connect. Un atributo es un campo firmado.
`sub` identifica al sujeto, `iss` al emisor y el ámbito limita el uso.
La audiencia identifica la API. Un rol concede una operación en el ámbito.
`principal` contiene los atributos autenticados. `SingleString` rechaza
atributos duplicados, incorrectos o demasiado largos. HTTP 401 indica
acceso no autorizado.

La validación administrativa también rechaza nombres de campos JWT repetidos
y roles duplicados. JWT significa JSON Web Token.

## Auditoría transaccional

Las dos mutaciones administrativas ahora se confirman con el registro de
auditoría. Incluye actor verificado, operación, destino, resultado, hora y
correlación. La aprobación de instantáneas registra también el motor, la
revisión y el resumen. El [manual](../../docs/admin-audit.md) explica la
privacidad y el acceso.

```csharp
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
```

La primera línea envía los cambios de sesión, cola y auditoría a la base.
La segunda confirma la transacción compartida. Si una falla, la operación
no comunica éxito. Ejecuta como ejercicio la prueba HTTP de fallo de
auditoría y comprueba la sesión pendiente y la lista vacía tras rechazarse
la inserción. EF Core es el mapeador de datos de .NET. `db` es el contexto,
`tx` la transacción y `cancellationToken` indica cancelación.

La prueba de permisos de PostgreSQL verifica la inserción con el rol de
ejecución, la lectura con el rol de revisión y el rechazo de actualizaciones,
eliminaciones y vaciados de la tabla.

## Inicio de sesión del panel con PKCE

El navegador conserva un estado breve y un verificador durante la
redirección. Consume ambos antes de canjear el código y mantiene el token
en memoria. El [manual](../../deploy/debian/README.md#operations-dashboard-and-owner-quota)
indica la redirección y los destinos autorizados del emisor.

```javascript
    const state = base64Url(crypto.getRandomValues(new Uint8Array(32)));
    const verifier = base64Url(crypto.getRandomValues(new Uint8Array(32)));
```

La primera línea crea el estado aleatorio de retorno. La segunda crea un
verificador PKCE independiente. El navegador envía un desafío SHA-256 y
luego demuestra que tiene el verificador. Ejecuta la prueba de estado
incorrecto. Debe haber cero canjes. PKCE es Proof Key for Code Exchange,
S256 es el método de desafío SHA-256 y `base64Url` codifica bytes para
una URL. El token se borra al cerrar la sesión o al vencer.

La prueba de callback de un solo uso confirma que volver a abrir la misma
URL mantiene el contador de intercambios en uno.
