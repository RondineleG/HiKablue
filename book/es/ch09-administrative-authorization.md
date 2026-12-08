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
