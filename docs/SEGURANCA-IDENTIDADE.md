# Segurança do Identity: logout, refresh token, limite de taxa e e-mail

> **Mapa dos documentos de autenticação e segurança** (leia nesta ordem)
>
> | Documento | Responde a | Em uma linha |
> |---|---|---|
> | [AUTENTICACAO.md](AUTENTICACAO.md) | O que o serviço Identity oferece | Endpoints, senha, bloqueio, TOTP, token, refresh token |
> | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | Como o back-end resiste a ataques | Logout, revogação, limite de taxa, refresh rotativo, confirmação de e-mail |
> | [BFF.md](BFF.md) | Onde o navegador guarda o token | Em lugar nenhum: cookie HttpOnly, tokens no servidor |
> | [SEGURANCA-WEB.md](SEGURANCA-WEB.md) | O que a auditoria do front achou | Achados do SPA, CSRF, CSP, o que foi provado e o que não |
> | [MULTITENANCY.md](MULTITENANCY.md) | Quem pode ver o quê entre bancos | Tenant no token, papéis, Keycloak |
>
> English summary: [en/AUTH-AND-SECURITY.md](en/AUTH-AND-SECURITY.md).


Aqui você vê como o Identity resiste aos ataques mais comuns contra login e sessão: o que é garantido, o que um teste prova e o que continua aberto. Nada aqui promete "inviolável". O documento nasceu para fechar três achados de back-end da auditoria web (itens 8, 9 e 10 de `docs/SEGURANCA-WEB.md`) e depois ganhou o refresh token rotativo, na seção 4, a confirmação de e-mail, na seção 5, que fecha a enumeração pelo cadastro, e o hash de senha com Argon2id e pepper, na seção 6.

## Modelo de ameaça

| Ameaça | Atacante | Alvo |
|---|---|---|
| Token roubado (XSS, máquina compartilhada, log vazado) continua valendo depois de "Sair" | Quem obteve o JWT | Sessão do cliente |
| Força bruta e varredura de e-mails em `POST /sessions` e `POST /customers` | Qualquer host na internet | Contas e privacidade dos cadastrados |
| Negação de acesso: errar a senha de propósito para bloquear a conta alheia | Qualquer host | Disponibilidade da conta da vítima |
| Marcação ou caracteres de controle no e-mail chegando a outros consumidores (e-mail, painel, log) | Quem cadastra | Quem renderiza ou envia para esse e-mail |
| Falsificar `X-Forwarded-For` para escapar do limite ou para incriminar outro endereço | Qualquer host | O limitador por IP |
| Refresh token roubado e usado em paralelo com o dono | Quem copiou o token (XSS, log, máquina compartilhada) | Sessão do cliente por até 8 horas |
| Adivinhar ou enumerar refresh tokens | Qualquer host | `POST /sessions/refresh` |
| Descobrir quais e-mails têm conta pelo cadastro, pelo reenvio ou pelo login | Qualquer host | Privacidade dos cadastrados |
| Cadastrar o e-mail de outra pessoa (pré-sequestro, spam de confirmação, bomba de e-mails) | Qualquer host | O dono do e-mail e a caixa dele |
| Token de confirmação adivinhado, reusado ou vazado em log, proxy ou cabeçalho Referer | Qualquer host, operador de proxy | Posse de uma conta |

## 1. Logout e revogação

### O que existe

- `DELETE /sessions/current` (operação `logout`) exige um token válido, grava o `jti` do token usado na chamada numa lista de revogação e devolve 204. Repetir a chamada com o mesmo token continua devolvendo 204, ou seja, a operação é idempotente. O `jti` vem do token autenticado, nunca do corpo, por isso ninguém revoga a sessão de outra pessoa.
- Toda validação de bearer (Identity, Accounts, Transfers, Ledger, Orders e os demais que usam `AddLabWeb`) consulta a mesma lista no evento `OnTokenValidated`, e um token revogado vira 401. O código fica num lugar só: `Lab.Auth/TokenRevocation.cs`.
- A lista é uma interface (`ITokenRevocationStore`) com duas implementações: em memória (`Lab.Auth`) e Mongo (`Lab.Auth.Mongo`, banco `auth`, coleção `revoked_tokens`). O Mongo guarda `_id = jti` e `expiresAt = exp do token + 30 s`, com índice TTL (`expireAfterSeconds = 0`), e assim apaga a entrada sozinho quando o token já estaria expirado de qualquer jeito. Como a leitura filtra `expiresAt > agora`, uma entrada vencida nunca conta como revogada, mesmo antes de o monitor de TTL (que roda a cada cerca de 60 s) apagá-la.
- A implementação em memória apaga as entradas vencidas a cada escrita.
- O tempo de vida do token de acesso é configurável em `Auth:SessionMinutes` (padrão 5, aceita de 1 a 1440). Antes do refresh token o padrão era 30, então a janela de um token roubado caiu para um sexto.

### O que é garantido (provado por teste)

- Depois do logout, o Identity recusa o token (`GET /me` devolve 401).
- Se Identity e Accounts compartilham a mesma lista, o Accounts também recusa o token revogado (`A_revoked_token_is_rejected_by_accounts_when_both_services_share_the_revocation_list`).
- Na pilha real (`make smoke`, operação `logout`), Transfers, Ledger, Orders e Accounts aceitam o token de cliente antes do logout, e os quatro respondem 401 depois dele.
- O logout revoga só o token usado, então outro login do mesmo cliente continua válido.
- O tenant fica isolado: o logout de um cliente de um banco não afeta o de outro.
- Tokens com papel `service` não passam pela consulta. Eles são emitidos a cada chamada interna por quem tem a chave de assinatura e duram 5 minutos, de modo que consultar a lista em cada chamada interna seria custo sem ganho.
- A falha é fechada: se a lista não pode ser lida (Mongo fora), o token não é confiado e a resposta é 401.
- Entradas vencidas são limpas. Em memória, isso é provado por um teste de purge; no Mongo, pelo índice TTL verificado e por uma leitura que ignora as vencidas.

### O que NÃO é garantido

1. O alcance depende de quem compartilha a lista, e o Compose agora liga a lista em todos. No `docker-compose`, Identity e Accounts usam o banco `auth` do Mongo via `Mongo__ConnectionString`, enquanto **Transfers, Ledger e os seis serviços do checkout (Orders, Inventory, Payments, Invoices, Antifraud, Notifications) recebem `Auth__Revocation__ConnectionString` apontando para o mesmo Mongo, ligado por padrão** (`AUTH_REVOCATION_CONNECTION_STRING` troca o destino). Como a falha é fechada, uma queda do Mongo vira 401 em todos eles, e por isso eles agora dependem do Mongo saudável (`depends_on: mongo: service_healthy`; `make up-checkout` sobe o perfil `core` e o Mongo). Fora do Compose, em outro orquestrador, quem sobe o serviço precisa definir a mesma variável, porque sem ela a lista volta a ser por processo. O AgentTools ficou de fora, já que não aceita token de cliente (só papéis de agente e operador). Além disso, `make audit` reprova um serviço do Compose que valida token sem ter a lista compartilhada.
2. Sem Mongo configurado, a lista é por processo. Ela funciona dentro de um processo (o Identity recusa o próprio token), mas não entre processos.
3. Os tokens do Keycloak passam pela mesma consulta, porque têm `jti`, mas o logout aqui só revoga a validade do lado dos serviços. A sessão do Keycloak continua viva no IdP.
4. Não existe "sair de todos os dispositivos". O logout revoga um token de acesso e, quando o corpo traz o refresh token, uma família (um login). Revogar tudo de um cliente exigiria um "revogado antes de" por cliente, que não foi implementado.
5. Um token sem `jti` ou sem `exp` não pode ser revogado (`422 session.not_revocable`). Os tokens do próprio Identity sempre têm os dois.
6. Um logout com token já expirado devolve 401, porque não há o que revogar e o token já é inválido.
7. O token de acesso roubado continua válido até o logout ou até vencer (5 minutos por padrão), e o que o ladrão fez antes disso não é desfeito. Com o refresh token, essa janela caiu de 30 para 5 minutos; o refresh token roubado tem a defesa da seção 4.
8. Há um custo de latência: cada requisição autenticada de cliente faz uma leitura indexada por `_id` no Mongo. Não há cache, de propósito, porque um cache atrasaria a revogação.

## 2. Limite de taxa e login não enumerável

### O que existe

- O Identity usa o limitador do ASP.NET Core (`Microsoft.AspNetCore.RateLimiting`), por endereço do cliente. A parte global agora é compartilhada por todos os serviços e está descrita em [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md); aqui ficam as regras de login e cadastro:
  - global: janela deslizante, `RateLimit:Global` (padrão do código 600 por 60 s, o Compose do Identity usa 300), exceto `/health`, `/metrics`, `/openapi` e streams;
  - `POST /sessions`: janela fixa, `RateLimit:Login` (padrão 10 por 60 s);
  - `POST /customers`: janela fixa, `RateLimit:Register` (padrão 5 por 60 s);
  - `POST /sessions/refresh`: janela fixa, `RateLimit:Refresh` (padrão 30 por 60 s), com orçamento próprio que não gasta o do login. O console renova a cada cerca de 4 minutos, então 30 por minuto por endereço cobre com folga uma rede com muitos usuários atrás do mesmo IP.
  Cada regra aceita `Permit` e `WindowSeconds`, e um valor menor que 1 impede o serviço de subir. No compose, as variáveis são `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT` e `RATE_LIMIT_REFRESH_PERMIT`.
- Quem estoura o limite recebe 429 com o cabeçalho `Retry-After` (em segundos, no mínimo 1) e um corpo `application/problem+json` com `title = rate_limited`.
- Atrás de proxy, `X-Forwarded-For` só vale quando a conexão vem de um proxy configurado em `Proxy:TrustedProxies` (IPs) ou `Proxy:TrustedNetworks` (CIDR). Sem essa configuração o cabeçalho é ignorado e vale o endereço da conexão. Com proxy confiável, o serviço lê a entrada mais à direita (`Proxy:Hops`, padrão 1), e assim uma entrada falsa à esquerda é descartada. Endereços IPv6 são agrupados pelo prefixo /64, para que rotacionar o final do endereço não renove o orçamento.
- O login não é enumerável. E-mail desconhecido e senha errada devolvem o mesmo status e o mesmo corpo, e o ramo do desconhecido verifica a senha contra um hash Argon2id de mentira, com os mesmos parâmetros e a mesma chave de pepper das contas atuais (seção 6), para gastar um tempo comparável. O bloqueio por tentativas também vale para e-mail sem conta: depois de 5 falhas, o desconhecido responde `429 identity.locked`, igual a uma conta real bloqueada. Nos dois casos o bloqueio responde antes de calcular o hash.

### O que é garantido (provado por teste)

Os testes provam o 429 depois do limite, com `Retry-After` e problem details, e a janela que reinicia. Provam também que endereços diferentes têm orçamentos independentes (incluindo IPv6), que o limite global funciona e que `/health` fica livre. O `X-Forwarded-For` é ignorado sem proxy confiável e respeitado com proxy confiável, com a cadeia lida da direita. Do lado do login, a resposta é a mesma para e-mail desconhecido e senha errada, o bloqueio de um desconhecido é idêntico ao de uma conta real passo a passo, e os tempos ficam na mesma ordem de grandeza.

### O que NÃO é garantido

1. A negação de acesso a uma conta continua possível. Quem erra a senha 5 vezes bloqueia a conta por 15 minutos, e o limite por IP só encarece o ataque (10 por minuto por endereço): um atacante com muitos endereços ainda consegue. A solução real seria bloqueio progressivo por (conta, IP), CAPTCHA ou verificação de dispositivo, e nada disso foi implementado.
2. A enumeração pelo cadastro foi fechada pela confirmação de e-mail (seção 5). `POST /customers` devolve sempre **202** com o mesmo corpo (`{"status":"accepted"}`) e sem `Location`, seja o e-mail novo, pendente ou já cadastrado, e o login só funciona depois que o dono do endereço abre o link enviado. Quem cadastra `X` com a senha `Q` e tenta entrar recebe o mesmo 401 de um e-mail inexistente até confirmar, ou seja, o oráculo "cadastrar e tentar entrar" deixou de existir. O dono de um e-mail já cadastrado agora é avisado por e-mail, e o id do cliente continua vindo no login, não no cadastro. Os erros que não dependem da existência da conta (e-mail inválido 422, senha fraca 400, limite 429) continuam como eram. O console, por sua vez, não entra mais sozinho depois do cadastro: ele mostra "confira seu e-mail", com a mesma mensagem para qualquer endereço.
3. O contador de e-mails desconhecidos fica em memória e é por processo, com teto de 50 mil entradas. Com mais de uma réplica do Identity, cada uma conta separado, e numa inundação acima do teto os e-mails novos deixam de ser rastreados (o limite por IP continua valendo).
4. O limitador também é por processo. Com N réplicas, o limite efetivo fica N vezes maior, a menos que o balanceador use afinidade por IP.
5. Atrás de NAT corporativo, muitos usuários dividem um IP, por isso ajuste os limites por variável de ambiente.
6. O teste de tempo é estatístico (mediana de 25 rodadas intercaladas, razão entre 0,7 e 1,4; veja "Investigação do teste de tempo do login" abaixo). Ele pega uma regressão grosseira, mas não prova a ausência de canal de tempo. Com Mongo real, o ramo de senha errada ainda faz uma escrita a mais (`ReplaceOne` do contador de falhas) que o ramo de e-mail desconhecido não faz. A diferença é de milissegundos contra o custo do hash e não foi medida aqui, porque o teste usa o armazenamento em memória. As contas que ainda têm hash PBKDF2 abrem outra diferença, descrita na seção 6.
7. No `docker-compose` local, todo cliente chega ao contêiner com o IP do gateway da rede Docker, então todos dividem o mesmo orçamento. Para e2e pesado, suba os limites por variável de ambiente.

## 3. Validação de e-mail

![Confirmação de e-mail](imagens/diagramas/email-confirmation.pt.png)

*Figura: cadastro, token de uso único e confirmação.*

### O que existe

`Lab.SharedKernel/EmailAddress.cs` define uma regra só para todos os serviços:

- apara os espaços das pontas e converte para minúsculas (cultura invariante);
- aceita no máximo 254 caracteres no total e 64 na parte local, com cada rótulo do domínio limitado a 63;
- exige um único `@` e uma parte local só com `a-z 0-9 . _ - +`, sem ponto no começo, no fim ou duplicado;
- exige um domínio com pelo menos dois rótulos de `a-z 0-9 -` (sem hífen nas pontas) e um TLD com pelo menos 2 caracteres e não numérico, o que barra `127.0.0.1`;
- recusa `<`, `>`, aspas, crase, apóstrofo, barra, igual, parênteses, vírgula, ponto e vírgula, contra-barra, espaço, caracteres de controle, qualquer caractere fora de ASCII e a forma `[ip]`.

A regra é mais estrita que a RFC 5322 de propósito, já que a RFC permite aspas, comentários e pontuação que só servem para injeção. A consequência é que endereços com acento (`josé@...`) e IDN em Unicode são recusados; nesse caso, use o domínio em punycode (`xn--...`).

No Identity, um e-mail inválido devolve **422** `identity.invalid_email` (problem details) e não cria conta. O e-mail é normalizado antes de ser gravado, e a unicidade já era verificada sobre o valor normalizado, por isso `ANA@x.com` e `ana@x.com` são o mesmo cadastro (a segunda tentativa recebe a mesma resposta 202 e não altera a conta).

### Outros serviços

- O **Orders** (`customerEmail` em `POST /orders`) precisava da regra e agora usa a mesma (`OrderRules.Place`), com 400 `order.invalid_customer_email` (o contrato já documentava 400) e o e-mail normalizado antes de ser protegido e gravado.
- Nenhum outro serviço do repositório recebe e-mail de entrada: `Accounts`, `Transfers`, `Ledger` e `Payments` não têm campo de e-mail.

### O que NÃO é garantido

- A validação de forma confirma a sintaxe, não a existência nem a posse do endereço. Quem prova a posse é a confirmação da seção 5.
- Contas antigas com e-mail gravado fora desta regra não são migradas nem revalidadas no login, que compara só o valor normalizado.

## 4. Refresh token rotativo

### O que existe

- O login (`POST /sessions`) agora devolve também `refreshToken` e `refreshExpiresInSeconds`. O refresh token é opaco: são 32 bytes de `RandomNumberGenerator` em base64url (43 caracteres), sem estrutura que alguém possa ler ou forjar.
- O armazenamento fica atrás de `IRefreshTokenStore` (`Lab.Identity/RefreshTokens.cs`), em memória ou no Mongo (`MongoRefreshTokenStore`, no mesmo banco do `MongoCustomerStore`, coleção `refresh_tokens`). Só o SHA-256 em hexadecimal é gravado, junto com `family`, `customer`, `tenant`, `issuedAt`, `expiresAt`, `usedAt` e `replacedBy`, e o valor do token não existe em nenhum documento nem em nenhum log. Há um índice único em `hash` e um índice TTL em `expiresAt` (`expireAfterSeconds = 0`), com o qual o Mongo apaga o documento vencido.
- A rotação (`POST /sessions/refresh`, operação `refreshSession`) consome o token com uma operação atômica (`FindOneAndUpdate` com filtro `hash` + `usedAt = null` + `expiresAt > agora`; em memória, `TryUpdate` por comparação), grava `usedAt` e `replacedBy` e emite um token de acesso novo e um refresh token novo da mesma família. O prazo é absoluto: o token novo herda o `expiresAt` do antigo, então rodar o token para sempre não passa de `Auth:RefreshHours` (padrão 8, aceita de 1 a 720) depois do login.
- O reuso é detectado. Se o token existe, ainda não venceu e já tinha sido usado, a família inteira é apagada, o contador `lab.identity.refresh{outcome="reused"}` sobe e um aviso vai para o log com o id da família (nunca o token nem o hash). A resposta é o mesmo 401 de um token inválido, e quem tem o token roubado e quem tem o legítimo perdem a sessão no mesmo instante.
- Toda falha tem uma resposta só. Token desconhecido, vazio, grande demais (acima de 256 caracteres ele é tratado como vazio antes do hash), expirado, reusado ou de cliente bloqueado ou removido recebe sempre `401` `identity.invalid_refresh_token`, com o mesmo corpo `application/problem+json`. Nos ramos de falha, o serviço faz uma leitura de cliente de mentira para que o trabalho seja da mesma ordem do ramo de sucesso.
- A métrica `lab.identity.refresh` leva a tag `outcome`, com os valores `rotated`, `rejected` (desconhecido ou expirado), `reused` e `denied` (cliente bloqueado ou removido).
- O logout (`DELETE /sessions/current`) continua revogando o `jti` do token de acesso. Se o corpo trouxer `refreshToken` (opcional) e ele pertencer ao cliente do bearer, a família inteira é apagada. Se o token for de outro cliente, desconhecido ou estiver ausente, o logout continua respondendo 204 e nada mais acontece; só com o bearer, como antes, ele segue funcionando.
- O refresh tem limite de taxa próprio (seção 2), documentado no contrato com 200, 401 e 429 com `Retry-After`.

### O que é garantido (provado por teste)

A prova vem de testes de unidade (`RefreshTokenTests`), de testes de integração pelo pipeline HTTP de verdade (`RefreshTests`) e do armazenamento Mongo real (`MongoRefreshTokenStoreTests`, que se pulam sem Mongo em `localhost:27017`):

- o token tem 43 caracteres base64url e dura 8 horas, e dois logins nunca dividem token nem família;
- o armazenamento guarda só o hash, e o valor bruto não aparece em nenhum registro (em memória) nem em nenhum documento Mongo;
- a rotação devolve um par novo, marca o antigo como usado, aponta `replacedBy` e mantém a família e o prazo absoluto (90 rotações seguidas não estendem o prazo);
- o reuso apaga a família inteira, incluindo o token mais novo, sem tocar no outro login do mesmo cliente;
- com 16 trocas simultâneas do mesmo token em memória, 12 pelo HTTP e 16 no Mongo real, exatamente uma vence;
- token desconhecido, vazio, enorme, reusado e expirado produzem status, tipo de mídia, título, detalhe e `type` idênticos, e um segundo antes do vencimento o token ainda vale, mas no vencimento não;
- cliente bloqueado e cliente removido recebem 401;
- o logout com o refresh token no corpo derruba o token de acesso e a família; só com o bearer ele devolve 204 e o refresh token continua valendo; e um refresh token alheio não revoga nada e ainda dá 204;
- o aviso de reuso leva o id da família e nenhum token nem hash, e a métrica conta `rotated`, `rejected` e `reused`;
- o limite de taxa é próprio, com `Retry-After`, e não gasta o orçamento do login;
- `Auth:RefreshHours` fora de 1 a 720 impede o serviço de subir, e o contrato lista `refreshSession` com 200, 401 e 429, com `refreshToken` e `refreshExpiresInSeconds` obrigatórios em `SessionResponse`;
- no Mongo, o índice único em `hash` e o TTL em `expiresAt` existem, e o fluxo completo sobrevive a um reinício do serviço;
- na pilha real, `make smoke` faz login e rotaciona, e prova que o token gasto dá 401, que o reuso derruba o token mais novo e que o logout com o refresh token revoga a família.

### O que NÃO é garantido

1. Uma resposta perdida vira logout. Se o servidor faz a troca e a resposta se perde na rede, o cliente ainda tem o token antigo, e reenviá-lo é, para o servidor, reuso, então a família é revogada. Não há janela de tolerância (uma defesa comum é aceitar o mesmo token gasto por alguns segundos). O console tenta de novo por até 10 segundos quando a troca falha sem resposta do servidor, e nesse caso específico a nova tentativa cai no reuso e a pessoa precisa entrar de novo. Isso não foi provado em ambiente real, só pelo desenho.
2. Consumir e depois gravar não é uma transação. O token antigo é marcado como usado antes de o novo ser inserido, por isso, se o processo morrer entre as duas escritas, a família fica sem token vivo e a pessoa entra de novo. A falha vai para o lado seguro, mas é uma janela real.
3. Um logout só com o bearer não revoga o refresh token. O token de acesso não carrega o id da família (o JWT não mudou), então só o corpo do logout identifica a família, e quem manda só o bearer deixa o refresh token vivo até `Auth:RefreshHours`.
4. O reuso só é detectado quando o token gasto aparece antes de vencer. Depois do vencimento absoluto o registro some (TTL) e o token vira "desconhecido": a resposta é o mesmo 401, mas sem revogação nem métrica de reuso. Também não há alerta de reuso, já que o contador existe mas nenhuma regra de alerta foi escrita.
5. Roubo sem reuso não é detectado. Dos dois cenários possíveis, o atacante usar o token e o dono nunca mais voltar, ou o dono usar primeiro e o atacante apresentar o token gasto, só o segundo dispara a detecção. Quem rouba e rotaciona antes do dono apenas faz o dono perder a sessão, porque é o dono quem aciona o reuso.
6. O tempo não é idêntico entre os ramos. O trabalho é da mesma ordem (um hash, uma leitura no armazenamento, uma leitura de cliente), mas o ramo de reuso ainda apaga a família. Quem consegue medir isso já tem o token gasto e, portanto, já sabe que ele foi usado. Não há teste estatístico de tempo para o refresh, como há para o login.
7. Com várias instâncias do Identity, o Mongo faz a rotação de forma atômica no banco, e assim todas as réplicas dividem a mesma verdade. Isso foi provado com 16 tarefas concorrentes no mesmo processo contra o Mongo real, não com réplicas separadas. Em memória (sem `Mongo:ConnectionString`), o estado é por processo, e um refresh token emitido por uma réplica é desconhecido para as outras.
8. A queda do Mongo não tem teste para o refresh. Pelo código, a exceção sobe e o ASP.NET responde 500, sem degradação silenciosa para "aceitar" nem para "rejeitar com 401". O console trata qualquer resposta que não seja 401 como "indisponível" e tenta de novo por até 10 segundos, sem derrubar a sessão enquanto o token de acesso valer.
9. O refresh token roubado do navegador deixou de ser um risco do console, porque o BFF guarda o refresh token cifrado no servidor e o navegador só tem um cookie `HttpOnly` (veja [BFF.md](BFF.md)). O risco continua valendo para qualquer outro cliente que guarde o token fora do servidor. O Identity segue sendo o único que decide o reuso: duas renovações com o mesmo refresh token revogam a família, e é por isso que o BFF renova com trava entre réplicas.
10. Não existe "sair de todos os dispositivos", nem lista das sessões de um cliente, nem ligação do refresh token a um dispositivo ou endereço.

## 5. Confirmação de e-mail

### O que existe

- A conta nasce pendente. `POST /customers` grava o cliente com `Pending = true` (contas antigas, sem o campo, valem como confirmadas) e manda um e-mail com o link de confirmação. Cadastrar de novo um e-mail pendente troca a senha e o banco da conta pendente, invalida o link anterior e manda um novo. Já cadastrar um e-mail com conta ativa não muda nada e manda ao dono um aviso de "você já tem uma conta", sem link.
- O token (`Lab.Identity/ConfirmationTokens.cs`) tem 32 bytes de `RandomNumberGenerator` em base64url (43 caracteres), e só o SHA-256 dele vai para o `IConfirmationTokenStore` (memória ou Mongo, `email_confirmations`, índice único em `hash`, TTL em `expiresAt`). O uso é único, garantido por uma troca atômica (`FindOneAndUpdate` com `usedAt = null` e `expiresAt > agora`; em memória, `TryUpdate`). O prazo vem de `Auth:EmailConfirmationHours` (padrão 24, de 1 a 168; fora disso o serviço não sobe), e emitir um token novo apaga os anteriores da conta. Depois da troca, o hash recalculado é comparado com o guardado por `CryptographicOperations.FixedTimeEquals`.
- O link leva o token no fragmento da URL: `{Auth:ConsoleUrl}/#/confirm-email?token=...`. Como o fragmento não vai em requisição HTTP, o token não aparece em log de proxy nem de servidor, nem em `Referer`. O console lê o token, apaga o fragmento da barra de endereço e chama `POST /customers/confirm`.
- **`POST /customers/confirm`** (`confirmEmail`) devolve 204 em caso de sucesso. Para token desconhecido, vazio, enorme, expirado ou usado, a resposta é sempre `400 identity.invalid_confirmation_token`, com o mesmo corpo `application/problem+json`. O limite é `RateLimit:Confirm` (10 por 60 s por endereço IP).
- O login de uma conta pendente segue o ramo de "e-mail desconhecido": verificação Argon2id de mentira, mesmo contador de falhas, mesmo bloqueio depois de 5 falhas e mesmo 401 `identity.invalid_credentials`. Não importa se a senha está certa.
- **`POST /customers/confirmation`** (`resendConfirmation`) devolve o mesmo 202 para endereço pendente (que recebe um novo link), ativo (que recebe o aviso de "já tem conta") e desconhecido (nada é enviado). Para formato inválido, devolve 422, e ao passar do teto por endereço, 429 com `Retry-After`. O limite por IP é `RateLimit:Resend` (3 por 60 s).
- Há um teto por endereço (`SendBudget`): no máximo `Auth:EmailMaxPerHour` e-mails (padrão 5) por endereço por hora, somando cadastro e reenvio. Ele também conta endereços sem conta, então o 429 do reenvio é igual para qualquer endereço. No cadastro, o teto estourado só faz o serviço deixar de enviar, e a resposta continua 202. O contador fica em memória, por processo, com teto de 50 mil endereços.
- O envio acontece fora do caminho da requisição (`QueuedEmailSender`), numa fila limitada (1000) com três tentativas e espera entre elas. Nada de endereço, corpo nem token vai para o log (só o tipo da mensagem e o nome do tipo da exceção), e a métrica é `lab.identity.email{kind,outcome}`. Assim, um provedor lento ou fora do ar nunca muda a resposta do cadastro.
- `Email:Provider` é obrigatório e não tem padrão, ou seja, o serviço não sobe sem que alguém escolha um provedor. O `smtp` usa `System.Net.Mail` com `Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password` e `Email:From`, e a senha só vem de variável de ambiente e nunca é logada. O `fake` guarda as mensagens em memória, **recusa subir em Production** e só expõe `GET`/`DELETE /dev/outbox` com `Email:DevOutbox=true` fora de Production; nos outros casos esse endpoint nem é mapeado, e ele não aparece no contrato. O ambiente é lido de `ASPNETCORE_ENVIRONMENT` e, sem valor, conta como Production.
- No Compose, o Mailpit (`axllent/mailpit`) recebe o SMTP local, e a caixa de entrada fica em `http://localhost:8025` (`MAILPIT_UI_PORT`). Seed, demo, carga, smoke e e2e leem o token pela API do Mailpit.

### O que é garantido (provado por teste)

A prova vem de testes de unidade (`EmailConfirmationTests`, `SendBudgetTests`) e de integração pelo pipeline HTTP (`EmailConfirmationHttpTests`, `EmailDeliveryTests`):

- o token tem 43 caracteres base64url, dois cadastros nunca dividem token, o armazenamento tem só o hash e o prazo é o configurado (um segundo antes vale, no prazo não vale);
- confirmar ativa a conta e o login passa a funcionar, e antes disso o login devolve o mesmo problema de um e-mail inexistente, passo a passo, inclusive o bloqueio depois de 5 falhas;
- repetir o token dá 400; token errado, expirado, usado, vazio, nulo e de 50 mil caracteres devolvem o mesmo status, título, detalhe, tipo e mídia; e 16 confirmações simultâneas com o mesmo token têm exatamente uma vencedora (em memória e pelo HTTP);
- o cadastro de e-mail novo, pendente e já ativo devolve o mesmo status, corpo, cabeçalhos e `Location`; o e-mail ativo recebe o aviso e a senha dele não muda; e o tempo de cadastro de e-mail novo e de existente é da mesma ordem (mediana de 9 amostras intercaladas, razão entre 0,4 e 2,5, em `TimingParityTests`);
- cadastrar de novo antes de confirmar troca a senha e invalida o link anterior, e o reenvio também invalida o link anterior;
- o reenvio devolve o mesmo 202 para pendente, ativo e desconhecido; o teto por endereço dá 429 com `Retry-After` e a mesma forma para um endereço que existe e um que não existe; o teto volta quando a janela acaba; e martelar o cadastro não manda mais e-mails que o teto;
- reenvio e confirmação têm limites por IP próprios, que não gastam o orçamento do login;
- um provedor que falha não muda a resposta do cadastro, e a fila tenta de novo, segue para a próxima mensagem, não loga endereço nem token e, quando enche, descarta em vez de falhar;
- `SmtpEmailSender` fala SMTP de verdade com um servidor de teste (remetente, destinatário, assunto, corpo), e o serviço inteiro entrega, o token do e-mail confirma e o login passa;
- `Email:Provider` ausente ou desconhecido, `fake` em Production, host SMTP ausente, `Auth:EmailConfirmationHours` fora de 1 a 168, URL do console inválida e `Auth:EmailMaxPerHour` inválido impedem o serviço de subir, e o endpoint de dev não existe sem o provedor `fake` e a flag, nem com SMTP;
- o contrato lista `confirmEmail` e `resendConfirmation` e não lista `/dev/outbox`;
- o texto dos e-mails (pt-BR e en) não leva travessão longo nem emoji;
- na pilha real (`make smoke`, `make seed`, e2e do console), o e-mail chega ao Mailpit por SMTP, o token dele confirma, repetir dá 400, o reenvio responde o mesmo 202 e o usuário do seed entra.

### O que NÃO é garantido

1. O pré-sequestro por cadastro repetido continua possível. Quem cadastra o e-mail da vítima com uma senha que conhece deixa uma conta pendente. Se a vítima se cadastrar depois, a senha dela substitui a do atacante (e o link do atacante morre). Mas, se o atacante cadastrar de novo depois da vítima e antes de ela confirmar, a senha dele vence, e a vítima que abrir o e-mail mais novo ativa uma conta com a senha do atacante. O que mitiga esse risco é o teto de e-mails por hora, o limite por IP e o texto do e-mail ("se você não pediu, ignore"). O que fecharia de vez seria pedir a senha na tela de confirmação, ou ligar a ativação ao dispositivo que fez o cadastro, e nada disso foi implementado.
2. O tempo não é idêntico entre os ramos. O hash Argon2id do cadastro domina e roda em todos, e o envio sai da requisição, mas o ramo de e-mail novo ainda grava a conta e o token. Isso foi testado só por razão entre medianas (0,4 a 2,5) no cadastro, não no reenvio nem na confirmação.
3. ~~Contas pendentes não expiram~~ Resolvido: uma varredura apaga as contas pendentes mais velhas que `Auth:PendingAccountDays` (padrão 7) e libera o e-mail. Os detalhes e os limites estão em [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md).
4. O teto de e-mails por endereço é por processo e em memória (50 mil endereços; acima disso, endereços novos deixam de ser contados). Com N réplicas do Identity, o teto efetivo fica N vezes maior, e reiniciar o serviço zera o contador.
5. Uma mensagem pode se perder. A fila é em memória, então, se o processo cai com e-mails na fila, eles se perdem e o usuário precisa pedir o reenvio. Passadas as três tentativas, o e-mail é descartado com um aviso e a métrica `failed`.
6. A entregabilidade real não foi provada, só a entrega por SMTP para um servidor de teste e para o Mailpit. Com um provedor de verdade, ainda faltam SPF, DKIM, DMARC, tratamento de rejeição e bounce, e conferir que o provedor aceita `StartTls`.
7. A confirmação consome o token antes de ativar a conta. Se o processo morrer entre as duas escritas, o token fica gasto e a conta continua pendente, e o usuário pede um novo link. A falha vai para o lado seguro.
8. O limite por IP e o teto por endereço podem ser usados para negar o reenvio a um endereço alheio, esgotando o teto dele por uma hora. O custo para a vítima é pedir de novo mais tarde.
9. Quem controla a caixa de entrada controla a conta. Não há segundo canal, e o link é a única prova de posse.
10. O link em `localhost` não foi provado em HTTPS. Em produção, `Auth:ConsoleUrl` precisa ser `https`, mas a validação só exige http ou https.
11. ~~Não há recuperação de senha~~ Resolvido com o mesmo mecanismo de token, numa coleção separada, e a troca derruba todas as sessões. Veja [RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md).

## 6. Hash de senha: Argon2id com pepper e migração do PBKDF2

Esta seção mostra como o Identity guarda senhas hoje, como uma conta antiga migra sozinha no próximo login e como trocar o pepper sem resetar ninguém.

### Por que mudar, se o PBKDF2 já atendia

O PBKDF2-SHA256 com 600 mil iterações já cumpria a recomendação do OWASP Password Storage Cheat Sheet para PBKDF2, por isso a troca não corrige uma falha. O ganho está no caminho de migração: o formato novo registra algoritmo, versão, parâmetros e a chave do pepper dentro do próprio hash, e assim qualquer ajuste futuro (mais memória, outra chave, outro esquema) acontece no login, conta por conta, sem reset em massa. Além disso, o Argon2id consome memória de propósito, o que encarece um ataque com GPU de um jeito que o PBKDF2 não consegue.

### O que existe

- O formato é `argon2id$v=1$m=65536,t=3,p=4$k=p1$<sal>$<hash>`. `v` é a versão do esquema (hoje só existe a 1, que é Argon2id sobre o HMAC da senha), `m`, `t` e `p` são memória em KiB, passes e lanes, `k` é o id da chave do pepper, e o sal (16 bytes) e o hash (32 bytes) vêm em base64. O código fica em `src/Services/Identity/Lab.Identity/Passwords.cs` (`PasswordHasher`).
- A biblioteca é a `Konscious.Security.Cryptography.Argon2` 1.3.1, fixada em `Directory.Packages.props`, e um teste confere a implementação contra o vetor de teste do RFC 9106.
- O pepper é aplicado antes do Argon2id: a senha passa por HMAC-SHA256 com uma chave secreta escolhida pelo id. A chave vem de configuração (`PasswordHashing:Pepper:Keys:N:Id` e `:Secret`, base64 de no mínimo 32 bytes; no compose, `PASSWORD_PEPPER` e `PASSWORD_PEPPER_KEY_ID`), nunca do código, e não vai para log nem para mensagem de erro. A chave atual é a de `PasswordHashing:Pepper:CurrentKeyId` ou, sem esse valor, a primeira da lista.
- Os parâmetros padrão do código são 64 MiB, 3 passes e 4 lanes (`PasswordHashing:Argon2:MemoryKiB`, `Iterations` e `Parallelism`). Fora de Development, o serviço não sobe com menos de 19456 KiB e 2 passes, que é o mínimo do OWASP para Argon2id. O compose da VPS usa exatamente esse mínimo (19 MiB, 2 passes, 1 lane), já que o contêiner do Identity tem 256 MB e cada login em andamento reserva a memória inteira do hash.
- A partida falha fechada. Fora de Development, o Identity não sobe sem a chave atual do pepper, com chave curta, base64 inválido ou id repetido. Em Development sem pepper configurado, ele gera um pepper efêmero, por isso as senhas cadastradas deixam de valer quando o processo reinicia.
- A verificação aceita o PBKDF2 antigo (`pbkdf2-sha256$<iterações>$<sal>$<hash>`, sem pepper) e toda versão suportada do Argon2id, com qualquer chave de pepper que ainda esteja na lista. Um hash malformado, de versão desconhecida, com parâmetros fora dos limites (um valor de 1 GiB gravado no banco, por exemplo), com chave que saiu da lista ou com base64 inválido nunca confere e nunca lança exceção. A comparação é em tempo constante.
- O rehash é transparente. Depois de um login completo (senha e, se estiver ligado, TOTP), um hash PBKDF2 ou de outra versão, outros parâmetros ou outra chave é refeito com os parâmetros e a chave atuais. O hash novo vai no mesmo `ICustomerStore.SaveAsync` que o login já fazia para zerar o contador de falhas. Vale lembrar que o Identity não é event sourced: o cliente é um documento no Mongo (`MongoCustomerStore`), então esse é o caminho normal de escrita dele, e nenhuma escrita paralela foi criada. O log registra só o esquema de origem (`pbkdf2-sha256` ou `argon2id`), nunca a senha, o hash ou o e-mail.
- Para rotacionar o pepper, coloque a chave nova como atual e mantenha a antiga na lista (`PASSWORD_PEPPER_PREVIOUS` e `PASSWORD_PEPPER_PREVIOUS_KEY_ID` no compose). Cada login migra a conta para a chave nova, e a antiga pode sair da lista quando ninguém mais depender dela. Quem não entrou até lá fica com um hash que não confere mais.
- A proteção de tempo do login continua igual no desenho. O `DummyHash` agora é um hash Argon2id com os parâmetros e a chave atuais, criado quando o serviço é construído, e os ramos de e-mail desconhecido e de conta pendente verificam a senha contra ele. Assim, o desconhecido paga o mesmo Argon2id de uma conta já migrada.

### O que é garantido (provado por teste)

Os testes ficam em `tests/Unit/Lab.Identity.Tests/PasswordHashingTests.cs` e `tests/Integration/Lab.Identity.IntegrationTests/PasswordHashingConfigurationTests.cs`, e provam que:

- a implementação bate com o vetor do RFC 9106, e o hash novo é Argon2id com versão, parâmetros, id da chave e sal próprio;
- um cliente com hash PBKDF2 entra e sai com hash Argon2id, que passa a conferir como atual, enquanto uma senha errada deixa o hash antigo intocado;
- subir os parâmetros faz o próximo login bom refazer o hash, mas um login sem o TOTP exigido não refaz nada;
- um pepper errado sob o mesmo id não confere, e a rotação mantém o hash antigo válido enquanto a chave antiga estiver na lista, migra para a chave nova no login e falha depois que a chave antiga sai;
- 24 formatos malformados (versão desconhecida, parâmetros fora dos limites, chave desconhecida ou vazia, base64 inválido, partes a mais ou a menos, iterações absurdas no PBKDF2) falham sem exceção, e alterar um parâmetro ou o hash gravado também falha;
- fora de Development (Production e Staging), o serviço não sobe sem pepper, com a chave atual ausente, com chave curta ou base64 inválido, nem com parâmetros abaixo do mínimo do OWASP, e a mensagem de erro não carrega o valor da chave;
- pela API, uma conta nova é gravada como Argon2id com a chave configurada e consegue entrar;
- os testes de tempo do login (seção 2) e do cadastro (seção 5) continuam passando com as mesmas faixas, 0,7 a 1,4 e 0,4 a 2,5. Nos testes de integração, só o custo do Argon2id muda, e por configuração (19456 KiB, 2 passes, 1 lane, o mínimo do OWASP), com um pepper de teste gerado aleatoriamente a cada execução.

### O que NÃO é garantido

1. Enquanto houver contas com hash PBKDF2, uma senha errada nelas não custa o mesmo que um e-mail desconhecido, que paga o Argon2id. Numa máquina de desenvolvimento, em poucas execuções isoladas, medimos cerca de 300 ms para o Argon2id com os parâmetros padrão e cerca de 140 ms para o PBKDF2 de 600 mil iterações. Quem mede essa diferença descobre que o endereço tem uma conta antiga que ainda não entrou depois da troca. O canal fecha sozinho conforme as contas migram, e não há teste de tempo para esse caso.
2. Contas que nunca entram ficam com PBKDF2 para sempre. Não há migração em lote, que exigiria a senha em claro, nem prazo para forçar uma redefinição.
3. Tirar uma chave de pepper da lista tranca quem ainda não migrou, e perder o valor da chave tranca todo mundo que depende dela. A recuperação de senha ([RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md)) devolve o acesso a essas contas, porque grava um hash novo com a chave atual, mas o dono precisa pedir a redefinição.
4. O pepper fica numa variável de ambiente do processo, não num HSM nem num cofre com HMAC remoto. Quem lê o ambiente do contêiner e o banco ao mesmo tempo tem tudo para um ataque offline.
5. Logins simultâneos somam memória: com o padrão de 64 MiB, dez logins ao mesmo tempo reservam cerca de 640 MiB. O limite por IP ajuda, mas o processo não tem teto de hashes simultâneos.
6. Dois logins simultâneos da mesma conta desatualizada podem refazer o hash duas vezes. O `ReplaceOne` não confere versão, então o último vence, e os dois hashes valem para a mesma senha.
7. O custo na VPS (0,75 de núcleo) não foi medido. Os 300 ms acima vêm de uma máquina de desenvolvimento.

## Investigação do teste de tempo do login

O teste `An_unknown_email_costs_about_as_much_as_a_wrong_password` falhou três vezes no CI e passou nas repetições, uma vez abaixo da faixa (razão 0,37) e duas acima (3,12 e 2,85). Por isso investigamos se havia um vazamento real.

- O código é simétrico. E-mail desconhecido, conta pendente e senha errada de conta ativa fazem, cada um, exatamente uma verificação PBKDF2 com 600 mil iterações. O `DummyHash` é gerado por `Passwords.Hash`, com os mesmos parâmetros dos hashes reais, então a verificação não sai cedo. Para um e-mail novo, nada além de uma entrada em memória no `UnknownLoginTracker` é criado como registro de bloqueio.
- Medimos 60 pares intercalados numa máquina de 8 núcleos. As medianas de desconhecido contra senha errada foram, com a máquina ociosa, 92,3 contra 91,9 ms, 92,2 contra 91,6 e 94,8 contra 94,2 (razão de 1,00 a 1,01); com 8 laços de CPU, 108,4 contra 107,1 (1,01); e com 16 laços, 300,7 contra 287,6 e 296,0 contra 291,6 (1,05 e 1,02). O mínimo das duas séries é igual (razão de 0,99 a 1,03) em todos os cenários, ou seja, não existe diferença sistemática.
- A causa provável da falha é o próprio teste (inferida, não reproduzida no CI). Ele media um bloco de 7 chamadas de desconhecido e depois um bloco de 7 de senha errada, cada bloco com cerca de 0,6 s. Num runner compartilhado, com outros projetos de teste rodando em paralelo, uma contenção de CPU que dura mais que um bloco infla todas as 7 amostras do mesmo bloco, e o mínimo não escapa. Assim, o ruído caía num lado só.
- O teste foi corrigido com um aquecimento de 6 rodadas descartadas, 25 rodadas medidas e as três séries (desconhecido, senha errada, pendente) intercaladas, com a ordem rotacionada a cada rodada, comparando a mediana de cada série com razão entre 0,7 e 1,4. A faixa saiu dos dados: as razões observadas ficaram entre 0,99 e 1,05, e omitir o hash do ramo desconhecido leva a razão a cerca de 0,01, muito fora da faixa. O teste agora cobre também o ramo pendente.
- Na época da investigação o hash era PBKDF2, e os números acima são dele. Com a troca para Argon2id (seção 6), os três ramos continuam fazendo exatamente uma verificação com os parâmetros atuais, e o teste ficou como estava.
- Em 15/12/2026 o CI falhou de novo, desta vez em dois testes de tempo na mesma execução: o do login deu razão 1,46 (faixa de 0,7 a 1,4) e o do pedido de recuperação de senha deu 0,21 (faixa de 0,4 a 2,5). Nenhum ramo ficou assimétrico no código. Os três ramos do login continuam com uma verificação Argon2id cada, agora passando pela mesma fila de hashing, e localmente o pedido de recuperação leva cerca de 0,2 ms tanto para um endereço conhecido quanto para um desconhecido. O que mudou foi a vizinhança: o projeto ganhou classes que rodam em paralelo com esses testes e gastam Argon2id em todos os núcleos, como a rajada de 24 logins do teste da fila de hashing, e num runner com poucos núcleos uma medição de frações de milissegundo não resiste a essa disputa. Essa é a causa provável, inferida e não reproduzida no CI. Os três testes de razão de tempo (login, cadastro e pedido de recuperação) foram movidos sem nenhuma alteração para `TimingParityTests.cs`, numa coleção com `DisableParallelization`, que o xUnit roda sozinha depois de todos os testes paralelos. As faixas continuam as mesmas. Na execução seguinte do CI, o teste do cadastro deu razão 0,398, logo abaixo de 0,4. A coleção só isola os testes dentro do próprio projeto, e o `dotnet test` da solução roda vários projetos de teste ao mesmo tempo, em processos separados, que disputam a mesma CPU. Por isso os três testes ganharam a categoria `TimingParity`: saem da execução da solução e rodam num passo próprio do CI, com a máquina livre, e no `make test-timing`, que o `make test` chama no fim.

## Resumo do que ainda precisa de decisão do dono

1. ~~Ligar a lista compartilhada nos serviços sem Mongo~~ Feito no Compose (Transfers, Ledger e checkout). Resta decidir se vale usar outro armazenamento (Redis) caso o Mongo não seja aceitável como dependência desses serviços.
2. ~~Reduzir `AUTH_SESSION_MINUTES` e introduzir refresh token~~ Feito (seção 4): 5 minutos de token de acesso e refresh token rotativo de 8 horas. Restam a janela de tolerância para resposta perdida, o alerta de reuso e o BFF com cookie `HttpOnly`.
3. ~~Confirmação por e-mail no cadastro~~ Feito (seção 5). A limpeza de contas pendentes e a recuperação de senha também foram feitas ([RECUPERACAO-DE-SENHA.md](RECUPERACAO-DE-SENHA.md)). Restam o pré-sequestro por cadastro repetido e um provedor SMTP real com SPF e DKIM.
4. Bloqueio por (conta, IP) ou CAPTCHA contra a negação de acesso a uma conta.
5. Limitador distribuído, se o Identity passar a ter mais de uma réplica.
6. Um prazo para as contas que ainda têm hash PBKDF2 (seção 6): a recuperação de senha já existe, então falta decidir o prazo e o aviso que forçam a redefinição depois de N meses, e guardar o pepper num cofre com HMAC remoto tiraria o segredo do ambiente do processo.
