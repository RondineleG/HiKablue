<!-- chapter-id: ch09-administrative-authorization -->
# Autorização administrativa

Um token de acesso verificado estabelece a identidade administrativa.
A API reutiliza emissor e público configurados e exige um único titular,
assinatura vigente, escopo administrativo e papel correspondente. O leitor
consulta nós, sessões e instantâneos. Operador e aprovador têm uma mutação
cada, aguardando a migração da auditoria. Titulares mantêm sua identidade
e sua permissão de sessão.

```csharp
        var subject = SingleString(principal.FindAll("sub"), 256);
        var issuer = SingleString(principal.FindAll("iss"), 512);
```

A primeira linha exige um único titular com até 256 caracteres. A segunda
limita o identificador do emissor verificado. O atributo de papel é comparado
com os três valores do [manual](../../control-dotnet/README.md#administrative-authorization).

Execute `SessionHttpTests` do .NET com os [pré-requisitos de CI](../../docs/ci-runbook.md#validate-a-change-locally).
Encontre o caso que combina o cabeçalho compartilhado com um token de
outro emissor. A lista deve retornar 401 apesar do valor legado no
cabeçalho. A implantação seleciona um modo e a compatibilidade expira na
data configurada.

**Glossário.** OIDC é OpenID Connect. Um atributo é um campo assinado.
`sub` identifica o titular, `iss` identifica o emissor e o escopo
delimita o uso. O público identifica a API. Um papel concede uma operação
dentro do escopo. `principal` contém os atributos autenticados.
`SingleString` rejeita atributos duplicados, malformados ou muito longos.
HTTP 401 indica acesso não autorizado.

A validação administrativa também rejeita nomes de campos JWT repetidos e
papéis duplicados. JWT significa JSON Web Token.

## Auditoria transacional

As duas mutações administrativas agora são confirmadas com seu registro de
auditoria. O registro contém autor verificado, operação, alvo, resultado,
horário e correlação. Aprovar um instantâneo também registra o motor, a
revisão e o resumo. O [manual](../../docs/admin-audit.md) explica privacidade
e acesso.

```csharp
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
```

A primeira linha envia as alterações de sessão, fila e auditoria ao banco.
A segunda confirma a transação compartilhada. Se uma falhar, a operação
não informa sucesso. Execute como exercício o teste HTTP de falha de
auditoria e confira a sessão pendente e a lista vazia após a inserção
rejeitada. EF Core é o mapeador de dados do .NET. `db` é o contexto,
`tx` a transação e `cancellationToken` sinaliza cancelamento.

O teste de permissões do PostgreSQL verifica a inserção com o papel de
execução, a leitura com o papel de revisão e a rejeição de atualizações,
exclusões e truncamento da tabela.
