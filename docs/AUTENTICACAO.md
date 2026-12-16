# Autenticação e autorização

Aqui você vê como um cliente entra na plataforma e o que ele pode fazer depois disso: os endpoints do serviço Identity, como a senha e o segundo fator são verificados, quanto dura cada token, como o navegador entra pelo BFF e quem pode chamar cada rota.

> **Mapa dos documentos de autenticação e segurança** (leia nesta ordem)
>
> | Documento | Responde a | Em uma linha |
> |---|---|---|
> | [AUTENTICACAO.md](AUTENTICACAO.md) | O que o serviço Identity oferece | Endpoints, senha, bloqueio, TOTP, token, refresh token |
> | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | Como o back-end resiste a ataques | Logout, revogação, limite de taxa, refresh rotativo, confirmação de e-mail |
> | [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md) | Como quem esqueceu a senha volta | Token de uso único, sessões derrubadas, limpeza de contas pendentes |
> | [BFF.md](BFF.md) | Onde o navegador guarda o token | Em lugar nenhum: cookie HttpOnly, tokens no servidor |
> | [SEGURANCA-WEB.md](SEGURANCA-WEB.md) | O que a auditoria do front achou | Achados do SPA, CSRF, CSP, o que foi provado e o que não |
> | [MULTITENANCY.md](MULTITENANCY.md) | Quem pode ver o quê entre bancos | Tenant no token, papéis, Keycloak |
>
> English summary: [en/AUTH-AND-SECURITY.md](en/AUTH-AND-SECURITY.md).


## O que existe

O serviço Identity roda na porta 5088 e cobre o ciclo inteiro da conta:

- `POST /customers` cadastra uma conta pendente e manda o e-mail de confirmação. A resposta é sempre o mesmo 202, seja o e-mail novo, pendente ou já existente, e o id só aparece no login.
- `POST /customers/confirm` ativa a conta com o token que veio no e-mail, e `POST /customers/confirmation` reenvia esse e-mail, de novo com o mesmo 202 para qualquer endereço.
- `POST /sessions` faz o login e devolve um token de acesso de 5 minutos e um refresh token de 8 horas. `POST /sessions/refresh` troca o refresh token por um par novo.
- `DELETE /sessions/current` encerra a sessão: revoga o token de acesso e, se o corpo trouxer o refresh token, também a família dele.
- `GET /me` mostra o perfil, e `POST /me/totp` com `POST /me/totp/confirm` ligam o segundo fator.
- `POST /customers/password-reset` pede o link de redefinição de senha, com o mesmo 202 para qualquer endereço, e `POST /customers/password-reset/confirm` grava a senha nova com o token do e-mail e encerra todas as sessões da conta. O fluxo, a limpeza das contas pendentes e o raciocínio de segurança estão em [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md).

As senhas passam por HMAC-SHA256 com um pepper secreto e depois por Argon2id (64 MiB, 3 passes e 4 lanes por padrão) com um sal único por senha, a comparação é em tempo constante e o mínimo é de 12 caracteres. O hash guarda o algoritmo, a versão, os parâmetros e o id da chave do pepper, por isso um hash antigo, inclusive o PBKDF2-SHA256 de 600 mil iterações usado antes, é refeito sozinho no próximo login. A senha em si nunca é guardada nem vai para o log. Os detalhes estão na seção 6 de `docs/SEGURANCA-IDENTIDADE.md`.

Depois de 5 senhas erradas, a conta fica bloqueada por 15 minutos, e nesse período nem a senha certa entra. Um e-mail que não existe e uma senha errada devolvem exatamente a mesma resposta, e o login com e-mail inexistente gasta o mesmo tempo de uma verificação de verdade, por isso a resposta não revela quais endereços têm conta.

O segundo fator segue o TOTP do RFC 6238: 6 dígitos, janelas de 30 segundos e tolerância de um passo antes e um depois. Um código já usado não vale de novo. Os testes usam os vetores de referência do próprio RFC, e o smoke confirma um código calculado em Node e validado em .NET.

O token de acesso é um JWT assinado com HMAC-SHA256 por padrão. Com um anel de chaves ES256 configurado, o Identity passa a assinar com a chave privada ativa, publica as chaves públicas em `GET /.well-known/jwks.json` e os outros serviços validam por esse JWKS, com cache e nova busca quando aparece um `kid` desconhecido. O passo a passo, a rotação sem queda e os testes estão em [ROTACAO-DE-CHAVES-JWT.md](ROTACAO-DE-CHAVES-JWT.md). Em qualquer modo, o serviço verifica emissor, audiência e validade, tolera 30 segundos de diferença de relógio e só aceita o algoritmo esperado. As claims são `sub` (o id do cliente) e `role`.

A duração de cada token é configurável. O token de acesso dura `Auth:SessionMinutes` (padrão 5, aceita de 1 a 1440; `AUTH_SESSION_MINUTES` no compose). Já o refresh token dura `Auth:RefreshHours` contados a partir do login (padrão 8, aceita de 1 a 720; `AUTH_REFRESH_HOURS`), e girar o token não prolonga esse prazo.

O refresh token é opaco: 256 bits de um gerador criptográfico, em base64url. O servidor guarda só o SHA-256, junto com a família (uma por login), o cliente, o tenant, a emissão, a expiração, o momento do uso e o token que o substituiu. Cada troca em `POST /sessions/refresh` devolve um token de acesso e um refresh token novos e marca o antigo como usado numa única operação atômica (no Mongo, `findOneAndUpdate`; em memória, troca por comparação), ou seja, duas trocas simultâneas com o mesmo token nunca vencem as duas. Apresentar um token já usado conta como reuso: a família inteira é apagada e a resposta é o mesmo 401 de um token inválido. Seja o token desconhecido, expirado, reusado ou de um cliente bloqueado ou removido, a resposta é sempre o mesmo 401 `identity.invalid_refresh_token`. Os detalhes e os limites estão em `docs/SEGURANCA-IDENTIDADE.md`.

![Login, access token de 5 minutos, refresh rotativo e sessão do BFF](imagens/diagramas/auth-session.pt.png)

*Figura: login, renovação com detecção de reuso, cookie do BFF e CSRF.*

## Confirmação de e-mail

Toda conta nasce **pendente** e só fica ativa quando o dono do endereço abre o link que chegou por e-mail. As garantias e os limites completos estão em `docs/SEGURANCA-IDENTIDADE.md`, seção 5.

O token de confirmação é opaco, com 256 bits de um gerador criptográfico, em base64url. Só o SHA-256 vai para o banco (Mongo, coleção `email_confirmations`, com índice TTL). Ele é de uso único, graças a uma troca atômica, e vale por `Auth:EmailConfirmationHours` (padrão 24, aceita de 1 a 168; `AUTH_EMAIL_CONFIRMATION_HOURS` no compose). O hash recalculado é comparado com o guardado em tempo constante.

O link tem o formato `{Auth:ConsoleUrl}/#/confirm-email?token=...`. O token fica no fragmento da URL, que o navegador nunca envia a servidor nem a proxy. Assim, o console lê o fragmento, apaga o token da barra de endereço e chama `POST /customers/confirm`.

As respostas não deixam escapar informação:

- Token inválido, expirado ou já usado devolve o mesmo `400 identity.invalid_confirmation_token`.
- O login de uma conta pendente devolve a mesma resposta de um e-mail inexistente (`401 identity.invalid_credentials`), inclusive o bloqueio depois de 5 falhas.
- Se o endereço já tem conta, o cadastro devolve o mesmo 202 e o dono recebe um e-mail avisando "você já tem uma conta", sem link de ativação e sem mudar nada na conta.

O reenvio passa por `POST /customers/confirmation` e tem limites próprios: `RateLimit:Resend`, padrão de 3 por 60 s por endereço IP, e `RateLimit:Confirm`, padrão de 10 por 60 s, para a confirmação. Além disso, há um teto de `Auth:EmailMaxPerHour` e-mails por endereço por hora (padrão 5), contado tanto para endereços que existem quanto para os que não existem.

O provedor de e-mail vem de `Email:Provider`, que é obrigatório e não tem valor padrão. As opções são `smtp` (`Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password`, `Email:From`, com credenciais só por variável de ambiente) ou `fake`. O `fake` guarda as mensagens em memória, recusa subir em Production e só abre `GET /dev/outbox?to=` com `Email:DevOutbox=true` fora de Production. No compose, o padrão é `smtp` apontando para o Mailpit (`make up-bff` sobe tudo; a caixa de entrada fica em `http://localhost:8025`), e os scripts de seed, demo, carga e smoke leem o token na API do Mailpit (`MAILPIT_URL`).

![Confirmação de e-mail](imagens/diagramas/email-confirmation.pt.png)

*Figura: cadastro Pending, token de uso único e confirmação.*

## Como o navegador entra: o BFF

O console web não fala com o Identity e não guarda token nenhum. Em vez disso, ele chama `POST /bff/session` no BFF (porta 5094, mesma origem do console). O BFF faz o login no Identity, guarda o token de acesso e o refresh token cifrados no servidor e devolve ao navegador só o perfil e um cookie `HttpOnly` com um id opaco.

Nas chamadas seguintes (`/api/{serviço}/...`), o BFF coloca o `Authorization: Bearer`, renova o token de acesso quando faltam menos de 30 segundos para ele vencer e repete uma vez a chamada que levou 401. Se o Identity recusa o refresh token, a sessão é apagada e o console recebe 401 `session.expired`. Os serviços continuam recebendo o mesmo JWT de antes; o que mudou foi quem o guarda. Clientes que não são navegador (smoke, scripts) seguem usando `/sessions` direto. Os detalhes estão em [BFF.md](BFF.md).

## Quem pode o quê

| Rota | Exige |
|---|---|
| `/accounts/**` | token de cliente, e a conta tem de ser dele |
| `POST /transfers` | token, e a conta de origem tem de ser dele |
| `GET /transfers/{id}` | token |
| `POST /orders`, `GET /orders/{id}`, `DELETE /customers/{id}/personal-data` | token, e o cliente do pedido tem de ser o do token |
| `/admin/**` | `X-Admin-Key` |
| `/tenant-admin/**` | token com papel `admin` e claim `tenant`; o tenant da resposta é o do token |
| `PUT /stock/{sku}` | token de equipe (`operator` ou `admin`); cliente recebe 403 |
| `GET /stock/{sku}`, `GET /payments/{orderId}`, `GET /invoices/{orderId}`, `GET /notifications/{orderId}`, `GET /flags/{orderId}` | token |
| `POST /webhooks/bank` e `/webhooks/bank/{provider}` | a assinatura do banco ou do provedor, conferida no handler |
| `/health`, `/health/ready`, `/openapi/v1.json`, `/.well-known/jwks.json`, a lista de bancos (`GET /banks`), cadastro (`POST /customers`), confirmação (`POST /customers/confirm`) e o reenvio dela (`POST /customers/confirmation`), recuperação de senha (`POST /customers/password-reset` e `/customers/password-reset/confirm`), login (`POST /sessions`) e refresh (`POST /sessions/refresh`) | nada |
| `GET` e `DELETE /dev/outbox` | nada, mas só existem fora de Production e com `Email:DevOutbox=true` |
| qualquer rota nova que não diga o que exige | token, pela política de fallback |

A titularidade de uma conta vem do próprio agregado (`HolderId`), então não existe tabela de permissões para manter em sincronia. Tentar abrir uma conta para outro titular dá 403.

A saga de transferência fala com o Accounts usando um token de curta duração (5 minutos) com papel `service`, nunca com a identidade do cliente. Antes de iniciar a saga, porém, o Transfers confere a titularidade da conta de origem chamando o Accounts com o token do próprio cliente.

### Negado por padrão

Com a chave de assinatura configurada, o `AddLabAuth` registra `RequireAuthenticatedUser` como `FallbackPolicy`. Assim, uma rota que esqueceu de pedir política continua fechada: sem token, ela responde 401. Fica aberto só o que está marcado com `AllowAnonymous`, ou seja, os health checks, o contrato OpenAPI, o JWKS, as rotas públicas do Identity, os webhooks assinados, as rotas do BFF (que resolvem o próprio cookie e repassam o token), as duas rotas de `/admin` (que conferem o `X-Admin-Key`) e o `POST /mcp` do AgentTools (que valida o token do agente e audita cada recusa). Um caminho que não casa com rota nenhuma continua respondendo 404, e um método que a rota não atende continua respondendo 405 com o cabeçalho `Allow`. Nenhum dos dois executa handler, e eles passam por dois motivos: correção de HTTP, já que essas são as respostas verdadeiras, e o fuzzer de contrato, cuja checagem de métodos não suportados espera o 405. Isso não é uma defesa, é o contrário: é essa passagem que deixa quem varre o serviço distinguir um caminho que existe de um que não existe, coisa que um 401 para tudo esconderia. Revelar os caminhos custa pouco aqui, e o quanto depende do host. Cada um dos onze hosts que usam o `Lab.Web` já publica um documento OpenAPI anônimo com as suas rotas de API, então quem varre o serviço não aprende nada de novo sobre elas. Esse documento deixa de fora os health checks e as rotas marcadas com `ExcludeFromDescription`, que são os dois webhooks de banco do Ledger, o JWKS e o outbox de desenvolvimento do Identity e o proxy `/api/{service}/{**path}` do BFF, e o AgentTools não publica documento nenhum. Para essas rotas, e para o `POST /agent-tokens` e o `GET /agent-audit` do AgentTools, a diferença entre um 401 e um 404 é justamente o que conta a quem varre que o caminho existe. O laboratório aceita isso porque nenhuma delas depende de o caminho ser desconhecido: cada uma é pública de propósito, só existe fora de Production ou é guardada por uma credencial própria.

Um host sem nenhuma configuração de autenticação (`Auth:SigningKey`, `Auth:Authority`, `Auth:JwksUrl` ou `Auth:Es256:Keys`) falha fechado. As mesmas políticas continuam valendo, só que sobre um esquema que não autentica ninguém, por isso toda rota que não é anônima responde 401, com ou sem token, e o serviço diz isso uma vez no log ao subir. Antes, a falta da chave trocava as políticas por outras que aceitavam qualquer chamador, o que deixava aberta até uma rota marcada com `RequireStaff`. Rodar aberto agora é uma escolha declarada: o ambiente `Development` ou, num host de teste, `Auth:OpenWhenUnconfigured=true`, e nenhum dos dois afrouxa um host que tem autenticação configurada. Quem diz se o host está em Development é o `IHostEnvironment` do próprio host, que ele resolve das variáveis `ASPNETCORE_ENVIRONMENT` e `DOTNET_ENVIRONMENT` e do `--environment`. Uma chave de configuração sozinha não basta, porque uma variável `ENVIRONMENT` sem prefixo, um arquivo de configuração ou qualquer outra fonte consegue pôr Development numa dessas chaves com o host em Production, e esse host continua respondendo 401. As três chaves, `ASPNETCORE_ENVIRONMENT`, `DOTNET_ENVIRONMENT` e `environment`, só servem para tirar o Development: se o host está em Development e uma delas diz outra coisa, ele não roda aberto. Assim, uma variável que diz Development não abre um host que subiu com `--environment Production`. A opção por recusar as chamadas, em vez de recusar subir, vem do BFF, que roda em produção sem a chave de assinatura de propósito: ele autentica pelo cookie de sessão, não valida nem emite token e precisa continuar subindo para atender as suas rotas anônimas. O Identity e o AgentTools seguem como antes e nem sobem sem a chave.

O teste `tests/Architecture/Lab.ArchitectureTests/EndpointAuthorizationRules.cs` sobe cada host com a autenticação ligada, percorre o `EndpointDataSource` e falha quando uma rota não tem metadado de autorização, quando uma rota anônima não está na lista revisada `ReviewedAnonymous` (cada entrada com o motivo) e quando uma entrada da lista já não corresponde a uma rota anônima. Ele cobre os doze hosts que usam o `Lab.Web` ou o `Lab.Auth`: Accounts, Ledger, AgentTools, Identity, Transfers, os seis do checkout e o BFF. Os simuladores e o gateway (FakeBank, FakeServiceBus, AlertSink, LegacyMonolith, Movements e Gateway) não usam esse empilhamento e ficam fora. O mesmo teste sobe dez desses hosts sem autenticação e fora de Development e exige que a política de fallback e as três políticas nomeadas continuem recusando o chamador anônimo; os outros dois, Identity e AgentTools, ele confere que nem sobem. Ele também varre os arquivos que implantam, constroem ou sobem o laboratório, ou seja, tudo o que está em `infra/`, `deploy/`, `.github/` e `scripts/`, mais o `.env.example`, o `Makefile`, o `docker-bake.hcl` e todo `Dockerfile` e `appsettings*.json` de `src/`. Ele falha se algum deles citar `Auth:OpenWhenUnconfigured` ou definir o ambiente como Development, seja como variável numa linha só, como o `name` e o `value` de um manifesto em duas linhas, como argumento `--environment` ou como chave `environment`. Os únicos arquivos que podem citar Development são os `launchSettings.json` do Accounts e do Ledger, e o teste falha quando aparece um terceiro. O comportamento em si está em `tests/Unit/Lab.BuildingBlocks.Tests/DenyByDefaultTests.cs`, e o caminho completo do navegador, em `tests/Integration/Lab.Bff.IntegrationTests/StaffOnlyWriteTests.cs`: um cliente de verdade entra pelo BFF, tenta `PUT /api/inventory/stock/x` e recebe 403 do próprio Inventory, que não grava nada. O mesmo teste mostra que um token de serviço também recebe 403 e que só um token de equipe grava.

## Configuração

A chave de assinatura fica em `AUTH_SIGNING_KEY` no `.env` e precisa ter no mínimo 32 bytes (`openssl rand -base64 48`). Sem ela, o compose recusa subir, e o Identity também. Um serviço sem a chave não fica aberto: fora de Development, ele recusa com 401 toda rota que não é anônima, como descreve a seção "Negado por padrão". Para uma execução local avulsa sem chave, rode em Development (`ASPNETCORE_ENVIRONMENT=Development`, que o `launchSettings.json` do Accounts e do Ledger já define). Para ligar o ES256, gere uma chave com `make jwt-key`, coloque a saída em `AUTH_ES256_KEYS` e aponte `AUTH_JWKS_URL` para o JWKS do Identity, sempre as duas juntas, como explica [ROTACAO-DE-CHAVES-JWT.md](ROTACAO-DE-CHAVES-JWT.md).

O pepper das senhas fica em `PASSWORD_PEPPER` (base64 de no mínimo 32 bytes, `make key`), com o id em `PASSWORD_PEPPER_KEY_ID` (padrão `p1`). Fora de Development, o Identity não sobe sem ele. Guarde esse valor com o mesmo cuidado da chave de assinatura, já que, sem ele, nenhuma senha confere. O custo do Argon2id é ajustável por `PASSWORD_ARGON2_MEMORY_KIB`, `PASSWORD_ARGON2_ITERATIONS` e `PASSWORD_ARGON2_PARALLELISM`, e fora de Development o serviço recusa menos de 19456 KiB e 2 passes.

## Limites conhecidos

- Sem ES256 a chave é simétrica e compartilhada, ou seja, quem valida também poderia assinar. Com ES256 ligado, o token de cliente sai da chave privada do Identity, mas o token de serviço continua HS256 com a chave compartilhada, e quem a tem ainda emite um token `service` e, no Ledger, também um de operador, que o `Lab.AgentTools` usa para ler. Veja [ROTACAO-DE-CHAVES-JWT.md](ROTACAO-DE-CHAVES-JWT.md).
- Existe revogação por token de acesso (logout) e por família de refresh token, mas a lista de revogação só alcança quem a compartilha. Um logout feito só com o bearer não encontra a família do refresh token, que continua viva até `Auth:RefreshHours` ou até alguém apresentar o token. Veja `docs/SEGURANCA-IDENTIDADE.md`.
- Além do bloqueio por conta, o Identity tem limite de taxa por IP, mas não há CAPTCHA. Veja `docs/SEGURANCA-IDENTIDADE.md`.
- As leituras do checkout (estoque, pagamento, nota, notificação e antifraude) exigem token, mas não conferem se o pedido é de quem pergunta: qualquer cliente autenticado que conheça o id de um pedido lê o que esses serviços guardam dele, inclusive o e-mail na notificação. Fechar isso é trabalho da matriz de isolamento por operação.
- O 404 e o 405 escapam da política de fallback porque o manipulador deixa seguir toda requisição que não chegou a um endpoint. Hoje, depois do middleware de autorização, os onze hosts da base web comum têm, nesta ordem, o middleware que amarra o escopo de idempotência ao tenant e ao sujeito do chamador, o limite de taxa (o do ASP.NET e, com `RateLimit:Distributed:Enabled`, o distribuído no Redis), a cota do tenant e a capacidade de escrita. O Accounts tem ainda o relógio de seed (`UseSeedClock`), que só existe com `Seed:ClockEnabled`, e o AgentTools não tem nenhum. Todos ou passam a requisição adiante ou a recusam (429, 503 e, no relógio de seed, 400), e nenhum serve conteúdo por conta própria, como arquivos estáticos, um ramo `Map`, o `UseHealthChecks` ou o middleware do Prometheus. Se alguém puser um desses ali, ele fica aberto, e o teste de arquitetura não percebe, já que só percorre as rotas do `EndpointDataSource`.
- Num host que recusa por falta de configuração, as conferências que os handlers fazem por conta própria (titularidade, tenant, papel de equipe) continuam tratando a ausência da chave como "aberto". Isso não abre nada hoje, porque nenhuma requisição passa da política para chegar a elas, mas a garantia está na política, não nessas conferências.
- `Auth:OpenWhenUnconfigured=true` e o ambiente `Development` abrem um host sem chave onde quer que alguém os defina. O teste de arquitetura falha se um dos arquivos que ele varre definir um dos dois, mas a varredura lê texto: ela não enxerga um valor que chega por via indireta, por um ConfigMap, um secret ou uma variável com outro nome, e nada impede que alguém os defina direto no ambiente de uma máquina.
- Um host sem chave roda aberto só quando o seu `IHostEnvironment` está em Development e nenhuma das chaves de ambiente diz outra coisa. Uma chave sozinha não abre o host e uma divergência só fecha, por isso uma máquina que exporta `ASPNETCORE_ENVIRONMENT` com outro valor faz os hosts de teste sem chave responderem 401. O que o código não impede é um host que sobe de fato em Development sem chave, por exemplo porque a plataforma definiu `DOTNET_ENVIRONMENT=Development`: ele roda aberto, e no que o repositório controla quem barra isso é a varredura dos arquivos de implantação.
- O console não tem um caminho de login para a equipe. O BFF só entra pelo Identity, que só emite token de cliente, então numa sessão criada pelo console o `PUT /stock/{sku}` responde 403, e as telas de pedido e de estoque avisam que repor é tarefa da equipe. Hoje, uma sessão de equipe só existe quando alguém a grava direto no armazenamento de sessões do BFF, como faz o `seedStaffSession` do e2e (`clients/web/e2e/bff.ts`), que precisa da chave de assinatura e da chave de sessão. Fora do console, um token de `operator` ou `admin` vem do Keycloak (`Auth:Authority`) ou é assinado com a chave compartilhada pelas ferramentas (o smoke, o `scripts/demo.sh` e o `restockAsStaff` do e2e) e vai direto ao serviço.
- A recuperação de senha existe pela API, mas o console web ainda não tem a tela que abre o link do e-mail. Veja o que mais falta provar em [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md).
- Contas pendentes que nunca confirmam são apagadas depois de `Auth:PendingAccountDays` (padrão 7), o que libera o e-mail. Até lá, o e-mail fica reservado, e o cadastro seguinte substitui a senha da conta pendente.
