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


Fecha três achados de back-end da auditoria web (itens 8, 9 e 10 de `docs/SEGURANCA-WEB.md`). Nada aqui promete "inviolável": o texto diz o que é garantido, o que foi provado por teste e o que continua aberto. A seção 4 acrescenta o refresh token rotativo e a seção 5 a confirmação de e-mail, que fecha a enumeração pelo cadastro.

## Modelo de ameaça

| Ameaça | Atacante | Alvo |
|---|---|---|
| Token roubado (XSS, máquina compartilhada, log vazado) continua valendo após "Sair" | Quem obteve o JWT | Sessão do cliente |
| Força bruta e varredura de e-mails em `POST /sessions` e `POST /customers` | Qualquer host na internet | Contas e privacidade dos cadastrados |
| Negação de acesso: errar a senha de propósito para bloquear a conta alheia | Qualquer host | Disponibilidade da conta da vítima |
| Marcação ou caracteres de controle em e-mail chegando a outros consumidores (e-mail, painel, log) | Quem cadastra | Quem renderiza ou envia para esse e-mail |
| Falsificar `X-Forwarded-For` para escapar do limite ou para incriminar outro endereço | Qualquer host | O limitador por IP |
| Refresh token roubado e usado em paralelo com o dono | Quem copiou o token (XSS, log, máquina compartilhada) | Sessão do cliente por até 8 horas |
| Adivinhar ou enumerar refresh tokens | Qualquer host | `POST /sessions/refresh` |
| Descobrir quais e-mails têm conta pelo cadastro, pelo reenvio ou pelo login | Qualquer host | Privacidade dos cadastrados |
| Cadastrar o e-mail de outra pessoa (pré-sequestro, spam de confirmação, bomba de e-mails) | Qualquer host | O dono do e-mail e a caixa dele |
| Token de confirmação adivinhado, reusado ou vazado em log, proxy ou cabeçalho Referer | Qualquer host, operador de proxy | Posse de uma conta |

## 1. Logout e revogação

### O que existe

- `DELETE /sessions/current` (operação `logout`): exige um token válido, grava o `jti` do token usado na chamada em uma lista de revogação e devolve 204. Repetir a chamada com o mesmo token continua devolvendo 204 (idempotente). O `jti` vem do token autenticado, nunca do corpo: ninguém revoga a sessão de outra pessoa.
- Toda validação de bearer (Identity, Accounts, Transfers, Ledger, Orders e os demais que usam `AddLabWeb`) consulta a mesma lista no evento `OnTokenValidated`. O código fica em um lugar só: `Lab.Auth/TokenRevocation.cs`. Token revogado vira 401.
- A lista é uma interface (`ITokenRevocationStore`) com duas implementações: em memória (`Lab.Auth`) e Mongo (`Lab.Auth.Mongo`, banco `auth`, coleção `revoked_tokens`). O Mongo guarda `_id = jti` e `expiresAt = exp do token + 30 s`, com índice TTL (`expireAfterSeconds = 0`): o Mongo apaga a entrada sozinho quando o token já estaria expirado de qualquer jeito. A leitura filtra `expiresAt > agora`, então uma entrada vencida nunca conta como revogada mesmo antes de o monitor de TTL (roda a cada cerca de 60 s) apagá-la.
- A implementação em memória apaga as entradas vencidas a cada escrita.
- O tempo de vida do token de acesso é configurável: `Auth:SessionMinutes` (padrão 5, aceita 1 a 1440). Era 30 antes do refresh token; a janela de um token roubado caiu para um sexto.

### O que é garantido (provado por teste)

- Depois do logout, o token é recusado pelo Identity (`GET /me` devolve 401).
- Se Identity e Accounts compartilham a mesma lista, o token revogado também é recusado pelo Accounts (`A_revoked_token_is_rejected_by_accounts_when_both_services_share_the_revocation_list`).
- Na pilha real (`make smoke`, operação `logout`): antes do logout o token de cliente é aceito por Transfers, Ledger, Orders e Accounts; depois do logout os quatro respondem 401.
- O logout revoga só o token usado. Outro login do mesmo cliente segue válido.
- Isolamento de tenant: o logout de um cliente de um banco não afeta o de outro.
- Tokens com papel `service` não passam pela consulta: são emitidos a cada chamada interna por quem tem a chave de assinatura, duram 5 minutos e consultar a lista em cada chamada interna seria custo sem ganho.
- Falha fechada: se a lista não pode ser lida (Mongo fora), o token não é confiado e a resposta é 401.
- Entrada vencida é limpa (memória: teste de purge; Mongo: índice TTL verificado e leitura que ignora vencidas).

### O que NÃO é garantido

1. **Alcance depende de quem compartilha a lista, e agora o Compose liga em todos.** No `docker-compose`, Identity e Accounts usam o banco `auth` do Mongo via `Mongo__ConnectionString`; **Transfers, Ledger e os seis serviços do checkout (Orders, Inventory, Payments, Invoices, Antifraud, Notifications) recebem `Auth__Revocation__ConnectionString` apontando para o mesmo Mongo, ligado por padrão** (`AUTH_REVOCATION_CONNECTION_STRING` troca o destino). Por falha fechada, uma queda do Mongo vira 401 em todos eles, e por isso eles agora dependem do Mongo saudável (`depends_on: mongo: service_healthy`; `make up-checkout` sobe o perfil `core` e o Mongo). Fora do Compose (outro orquestrador) quem sobe o serviço precisa definir a mesma variável: sem ela a lista volta a ser por processo. O AgentTools não aceita token de cliente (só papéis de agente e operador) e ficou de fora. `make audit` reprova um serviço do Compose que valida token e não tem a lista compartilhada.
2. **Sem Mongo configurado a lista é por processo.** Funciona dentro de um processo (o Identity recusa o próprio token), não entre processos.
3. **Tokens do Keycloak** passam pela mesma consulta (têm `jti`), mas o logout aqui só revoga a validade no lado dos serviços. A sessão do Keycloak continua viva no IdP.
4. **Não há "sair de todos os dispositivos".** O logout revoga um token de acesso e, quando o corpo traz o refresh token, uma família (um login). Revogar tudo de um cliente exigiria um "revogado antes de" por cliente, não implementado.
5. **Um token sem `jti` ou sem `exp` não pode ser revogado** (`422 session.not_revocable`). Os tokens do próprio Identity sempre têm os dois.
6. **Logout com token já expirado** devolve 401: não há o que revogar e o token já é inválido.
7. **O token de acesso roubado continua válido até o logout ou até vencer (5 minutos por padrão).** Quem roubou e usou antes disso não é desfeito. A janela caiu de 30 para 5 minutos com o refresh token; o refresh token roubado tem a defesa da seção 4.
8. **Latência.** Cada requisição autenticada de cliente faz uma leitura indexada por `_id` no Mongo. Sem cache de propósito: um cache atrasaria a revogação.

## 2. Limite de taxa e login não enumerável

### O que existe

- Limitador do ASP.NET Core (`Microsoft.AspNetCore.RateLimiting`) no Identity, por endereço do cliente. A parte global agora é compartilhada por todos os serviços e está em [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md); aqui ficam as regras de login e cadastro:
  - global: janela deslizante, `RateLimit:Global` (padrão do código 600 por 60 s, o Compose do Identity usa 300), exceto `/health`, `/metrics`, `/openapi` e streams;
  - `POST /sessions`: janela fixa, `RateLimit:Login` (padrão 10 por 60 s);
  - `POST /customers`: janela fixa, `RateLimit:Register` (padrão 5 por 60 s);
  - `POST /sessions/refresh`: janela fixa, `RateLimit:Refresh` (padrão 30 por 60 s), orçamento próprio que não gasta o do login. O console renova a cada cerca de 4 minutos, então 30 por minuto por endereço cobre bem uma rede com muitos usuários atrás do mesmo IP.
  Cada regra aceita `Permit` e `WindowSeconds`; valor menor que 1 impede o serviço de subir. No compose: `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`, `RATE_LIMIT_REFRESH_PERMIT`.
- Estouro devolve 429 com cabeçalho `Retry-After` (segundos, no mínimo 1) e corpo `application/problem+json` com `title = rate_limited`.
- Atrás de proxy: `X-Forwarded-For` só vale quando a conexão vem de um proxy configurado em `Proxy:TrustedProxies` (IPs) ou `Proxy:TrustedNetworks` (CIDR). Sem configuração o cabeçalho é ignorado e vale o endereço da conexão. Com proxy confiável lê-se a entrada mais à direita (`Proxy:Hops`, padrão 1), então uma entrada falsa à esquerda é descartada. IPv6 é agrupado por prefixo /64, para que rotacionar o final do endereço não renove o orçamento.
- Login não enumerável: e-mail desconhecido e senha errada devolvem o mesmo status e o mesmo corpo, e o desconhecido executa uma verificação PBKDF2 de mentira para gastar tempo comparável. O bloqueio por tentativas também vale para e-mail sem conta: depois de 5 falhas o desconhecido responde `429 identity.locked`, igual a uma conta real bloqueada. Em ambos os casos o bloqueio responde antes de calcular o hash.

### O que é garantido (provado por teste)

429 após o limite, com `Retry-After` e problem details; janela que reinicia; endereços independentes (incluindo IPv6); limite global; `/health` livre; `X-Forwarded-For` ignorado sem proxy confiável e respeitado com proxy confiável (cadeia lida da direita); mesma resposta para desconhecido e senha errada; bloqueio de desconhecido idêntico ao de real passo a passo; tempos da mesma ordem de grandeza.

### O que NÃO é garantido

1. **Negação de acesso a uma conta continua possível.** Quem erra a senha 5 vezes bloqueia a conta por 15 minutos. O limite por IP encarece (10 por minuto por endereço), mas um atacante com muitos endereços ainda consegue. Solução real: bloqueio progressivo por (conta, IP), CAPTCHA ou verificação de dispositivo. Não implementado.
2. **A enumeração pelo cadastro foi fechada pela confirmação de e-mail (seção 5).** `POST /customers` devolve sempre **202** com o mesmo corpo (`{"status":"accepted"}`) e sem `Location`, para e-mail novo, pendente ou já cadastrado, e o login só funciona depois de abrir o link enviado ao dono do endereço. Quem cadastra `X` com a senha `Q` e tenta entrar recebe o mesmo 401 de um e-mail inexistente até confirmar, então o oráculo "cadastrar e tentar entrar" deixou de existir. O dono de um e-mail já cadastrado agora é avisado por e-mail. O id do cliente continua vindo no login, não no cadastro. Erros que não dependem da existência (e-mail inválido 422, senha fraca 400, limite 429) continuam como eram. O console não entra mais sozinho depois de cadastrar: mostra "confira seu e-mail" com a mesma mensagem para qualquer endereço.
3. **O contador de e-mails desconhecidos é em memória e por processo**, com teto de 50 mil entradas. Com mais de uma réplica do Identity, cada uma conta separado. Sob inundação acima do teto, e-mails novos deixam de ser rastreados (o limite por IP continua valendo).
4. **O limitador também é por processo.** Com N réplicas o limite efetivo é N vezes maior, a menos que o balanceador use afinidade por IP.
5. **Atrás de NAT corporativo** muitos usuários dividem um IP. Ajuste os limites por variável de ambiente.
6. **O teste de tempo é estatístico** (mediana de 25 rodadas intercaladas, razão entre 0,7 e 1,4, ver "Investigação do teste de tempo do login" abaixo): pega regressão grosseira, não prova ausência de canal de tempo. Com Mongo real o ramo de senha errada ainda faz uma escrita a mais (`ReplaceOne` do contador de falhas) que o ramo de e-mail desconhecido não faz; a diferença é de milissegundos contra um hash de cerca de 90 ms e não foi medida aqui, porque o teste usa o armazenamento em memória.
7. No `docker-compose` local, todo cliente chega ao contêiner com o IP do gateway da rede Docker, então todos dividem o mesmo orçamento. Para e2e pesado, suba os limites por variável de ambiente.

## 3. Validação de e-mail

![Confirmação de e-mail](imagens/diagramas/email-confirmation.pt.png)

*Figura: cadastro, token de uso único e confirmação.*

### O que existe

`Lab.SharedKernel/EmailAddress.cs`, uma regra só para todos os serviços:

- apara espaços das pontas e converte para minúsculas (cultura invariante);
- no máximo 254 caracteres no total e 64 na parte local; cada rótulo do domínio com no máximo 63;
- um único `@`; parte local só com `a-z 0-9 . _ - +`, sem ponto no começo, no fim ou duplo;
- domínio com pelo menos dois rótulos de `a-z 0-9 -` (sem hífen nas pontas), TLD com pelo menos 2 caracteres e não numérico (barra `127.0.0.1`);
- recusa `<`, `>`, aspas, crase, apóstrofo, barra, igual, parênteses, vírgula, ponto e vírgula, contra-barra, espaço, caracteres de controle, qualquer caractere fora de ASCII e a forma `[ip]`.

É mais estrito que a RFC 5322 de propósito: a RFC permite aspas, comentários e pontuação que só servem para injeção. Consequência: endereços com acento (`josé@...`) e IDN em Unicode são recusados; use o domínio em punycode (`xn--...`).

No Identity, e-mail inválido devolve **422** `identity.invalid_email` (problem details) e não cria conta. O e-mail é normalizado antes de gravar; a unicidade já era sobre o valor normalizado, então `ANA@x.com` e `ana@x.com` são o mesmo cadastro (a segunda tentativa recebe a mesma resposta 202 e não altera a conta).

### Outros serviços

- **Orders** (`customerEmail` em `POST /orders`): precisava e agora usa a mesma regra (`OrderRules.Place`), com 400 `order.invalid_customer_email` (o contrato já documentava 400) e e-mail normalizado antes de proteger e gravar.
- Nenhum outro serviço do repositório recebe e-mail de entrada. `Accounts`, `Transfers`, `Ledger` e `Payments` não têm campo de e-mail.

### O que NÃO é garantido

- A validação de forma confirma a sintaxe, não a existência nem a posse do endereço. A posse é provada pela confirmação da seção 5.
- Contas já existentes com e-mail gravado fora desta regra não são migradas nem revalidadas no login (login compara só o valor normalizado).

## 4. Refresh token rotativo

### O que existe

- **Login** (`POST /sessions`) devolve, além do que já devolvia, `refreshToken` e `refreshExpiresInSeconds`. O refresh token é opaco: 32 bytes de `RandomNumberGenerator`, em base64url (43 caracteres), sem estrutura que se possa ler ou forjar.
- **Armazenamento** atrás de `IRefreshTokenStore` (`Lab.Identity/RefreshTokens.cs`), em memória ou Mongo (`MongoRefreshTokenStore`, mesmo banco do `MongoCustomerStore`, coleção `refresh_tokens`). Só o SHA-256 em hexadecimal é gravado, mais `family`, `customer`, `tenant`, `issuedAt`, `expiresAt`, `usedAt` e `replacedBy`. O valor do token não existe em nenhum documento nem em nenhum log. Índice único em `hash` e índice TTL em `expiresAt` (`expireAfterSeconds = 0`, o Mongo apaga o documento vencido).
- **Rotação** (`POST /sessions/refresh`, operação `refreshSession`): consome o token com uma operação atômica (`FindOneAndUpdate` com filtro `hash` + `usedAt = null` + `expiresAt > agora`; em memória, `TryUpdate` por comparação), grava `usedAt` e `replacedBy`, emite um token de acesso novo e um refresh token novo da mesma família. O prazo é absoluto: o token novo herda o `expiresAt` do antigo, então rodar o token para sempre não passa de `Auth:RefreshHours` (padrão 8, aceita 1 a 720) depois do login.
- **Detecção de reuso:** se o token existe, ainda não venceu e já tinha sido usado, a família inteira é apagada, o contador `lab.identity.refresh{outcome="reused"}` sobe e um aviso é logado com o id da família (nunca o token nem o hash). A resposta é o mesmo 401 de um token inválido. Quem tem o token roubado e quem tem o token legítimo perdem a sessão no mesmo instante.
- **Uma resposta só:** token desconhecido, vazio, grande demais (mais de 256 caracteres é tratado como vazio antes do hash), expirado, reusado, de cliente bloqueado ou removido: sempre `401` `identity.invalid_refresh_token`, mesmo corpo `application/problem+json`. Nos ramos de falha o serviço faz uma leitura de cliente de mentira para o trabalho ser da mesma ordem do ramo de sucesso.
- **Métrica** `lab.identity.refresh` com a tag `outcome`: `rotated`, `rejected` (desconhecido ou expirado), `reused` e `denied` (cliente bloqueado ou removido).
- **Logout:** `DELETE /sessions/current` continua revogando o `jti` do token de acesso. Se o corpo trouxer `refreshToken` (opcional) e ele pertencer ao cliente do bearer, a família inteira é apagada. Token de outro cliente, desconhecido ou ausente: o logout continua respondendo 204 e nada mais acontece. Só com o bearer, como antes, o logout segue funcionando.
- **Limite de taxa** próprio (seção 2) e documentado no contrato com 200, 401 e 429 com `Retry-After`.

### O que é garantido (provado por teste)

Testes de unidade (`RefreshTokenTests`) e de integração pelo pipeline HTTP de verdade (`RefreshTests`), mais o armazenamento Mongo real (`MongoRefreshTokenStoreTests`, pulados sem Mongo em `localhost:27017`):

- o token tem 43 caracteres base64url, dura 8 horas e dois logins nunca dividem token nem família;
- o armazenamento guarda só o hash: o valor bruto não aparece em nenhum registro (em memória) nem em nenhum documento Mongo;
- a rotação devolve par novo, marca o antigo como usado, aponta `replacedBy` e mantém família e prazo absoluto (90 rotações seguidas não estendem o prazo);
- reuso apaga a família inteira, incluindo o token mais novo, e não toca o outro login do mesmo cliente;
- 16 trocas simultâneas com o mesmo token em memória, 12 pelo HTTP e 16 no Mongo real: exatamente uma vence;
- desconhecido, vazio, enorme, reusado e expirado produzem estado, tipo de mídia, título, detalhe e `type` idênticos; um segundo antes do vencimento ainda vale e no vencimento não vale;
- cliente bloqueado e cliente removido recebem 401;
- logout com o refresh token no corpo derruba token de acesso e família; só com o bearer segue 204 e o refresh token continua valendo; refresh token alheio não revoga nada e ainda dá 204;
- o aviso de reuso leva o id da família e nenhum token nem hash; a métrica conta `rotated`, `rejected` e `reused`;
- limite de taxa próprio com `Retry-After` e sem gastar o orçamento do login;
- `Auth:RefreshHours` fora de 1 a 720 impede o serviço de subir; o contrato lista `refreshSession` com 200, 401 e 429 e `refreshToken` e `refreshExpiresInSeconds` como obrigatórios em `SessionResponse`;
- no Mongo, índice único em `hash` e TTL em `expiresAt` existem, e o fluxo completo sobrevive a reiniciar o serviço;
- na pilha real, `make smoke` faz login, rotaciona, prova que o token gasto dá 401, que o reuso derruba o token mais novo e que o logout com o refresh token revoga a família.

### O que NÃO é garantido

1. **Resposta perdida vira logout.** Se o servidor roda a troca e a resposta se perde na rede, o cliente ainda tem o token antigo; reenviá-lo é, para o servidor, reuso, e a família é revogada. Não há janela de tolerância (uma defesa comum é aceitar o mesmo token gasto por alguns segundos). O console tenta de novo em até 10 segundos quando a troca falha sem resposta do servidor, e nesse caso específico a nova tentativa cai no reuso e a pessoa entra de novo. Não foi provado em ambiente real, só pelo desenho.
2. **Consumir e depois gravar não é uma transação.** O token antigo é marcado como usado antes de o novo ser inserido. Se o processo morrer entre as duas escritas, a família fica sem token vivo e a pessoa entra de novo. Falha para o lado seguro, mas é uma janela real.
3. **Logout só com o bearer não revoga o refresh token.** O token de acesso não carrega o id da família (o JWT não mudou), então só o corpo do logout identifica a família. Quem só tem o bearer deixa o refresh token vivo até `Auth:RefreshHours`.
4. **Reuso detectado só quando o token gasto aparece antes de vencer.** Depois do vencimento absoluto o registro some (TTL) e o token vira "desconhecido": mesmo 401, mas sem revogação nem métrica de reuso. Também não há alerta de reuso: o contador existe, nenhuma regra de alerta foi escrita.
5. **Roubo sem reuso não é detectado.** Se o atacante usa o token e o dono nunca mais volta, ou se o dono usa primeiro e o atacante apresenta o gasto, só o segundo caso dispara a detecção. Quem rouba e rotaciona antes do dono apenas faz o dono perder a sessão (o dono é quem aciona o reuso).
6. **Tempo não é idêntico entre ramos.** O trabalho é da mesma ordem (um hash, uma leitura no armazenamento, uma leitura de cliente), mas o ramo de reuso ainda apaga a família. Quem mede isso já tem o token gasto, então já sabe que foi usado. Não há teste estatístico de tempo para o refresh como há para o login.
7. **Várias instâncias do Identity.** Em Mongo a rotação é atômica no banco, então várias réplicas dividem a mesma verdade, e isso foi provado com 16 tarefas concorrentes no mesmo processo contra o Mongo real, não com réplicas separadas. Em memória (sem `Mongo:ConnectionString`) o estado é por processo: um refresh token emitido por uma réplica é desconhecido para as outras.
8. **Mongo fora do ar.** Não há teste de queda do Mongo para o refresh. Pelo código a exceção sobe e o ASP.NET responde 500; não há degradação silenciosa para "aceitar" nem para "rejeitar com 401". O console trata qualquer resposta que não seja 401 como "indisponível" e tenta de novo em até 10 segundos sem derrubar a sessão enquanto o token de acesso valer.
9. **O refresh token roubado do navegador** deixou de existir como risco do console: o BFF guarda o refresh token cifrado no servidor e o navegador só tem um cookie `HttpOnly` (ver [BFF.md](BFF.md)). Continua valendo para qualquer outro cliente que guarde o token fora do servidor. O Identity ainda é o único que decide o reuso: duas renovações com o mesmo refresh token revogam a família, e é por isso que o BFF renova com trava entre réplicas.
10. **Não há "sair de todos os dispositivos"**, nem lista das sessões de um cliente, nem ligação do refresh token a um dispositivo ou endereço.

## 5. Confirmação de e-mail

### O que existe

- **Conta pendente.** `POST /customers` grava o cliente com `Pending = true` (contas antigas, sem o campo, valem como confirmadas) e manda um e-mail com o link de confirmação. Cadastrar de novo um e-mail pendente troca a senha e o banco da conta pendente, invalida o link anterior e manda um novo. Cadastrar um e-mail com conta ativa não muda nada e manda ao dono um aviso "você já tem uma conta" (sem link).
- **Token** (`Lab.Identity/ConfirmationTokens.cs`): 32 bytes de `RandomNumberGenerator` em base64url (43 caracteres), só o SHA-256 em `IConfirmationTokenStore` (memória ou Mongo, `email_confirmations`, índice único em `hash`, TTL em `expiresAt`). Uso único por troca atômica (`FindOneAndUpdate` com `usedAt = null` e `expiresAt > agora`; em memória, `TryUpdate`). Prazo `Auth:EmailConfirmationHours` (padrão 24, 1 a 168, fora disso o serviço não sobe). Emitir um token novo apaga os anteriores da conta. Após a troca, o hash recalculado é comparado com o guardado por `CryptographicOperations.FixedTimeEquals`.
- **Link** no fragmento da URL: `{Auth:ConsoleUrl}/#/confirm-email?token=...`. O fragmento não vai em requisição HTTP, então o token não aparece em log de proxy, de servidor nem em `Referer`. O console lê o token, apaga o fragmento da barra de endereço e chama `POST /customers/confirm`.
- **`POST /customers/confirm`** (`confirmEmail`): 204 em sucesso; token desconhecido, vazio, enorme, expirado ou usado: sempre `400 identity.invalid_confirmation_token`, mesmo corpo `application/problem+json`. Limite `RateLimit:Confirm` (10 por 60 s por endereço IP).
- **Login de conta pendente**: segue o ramo de "e-mail desconhecido" (verificação PBKDF2 de mentira, mesmo contador de falhas, mesmo bloqueio de 5 falhas, mesmo 401 `identity.invalid_credentials`). Não importa se a senha está certa.
- **`POST /customers/confirmation`** (`resendConfirmation`): 202 igual para endereço pendente (novo link), ativo (aviso de "já tem conta") e desconhecido (nada é enviado); 422 para formato inválido; 429 com `Retry-After` ao passar do teto por endereço. Limite por IP `RateLimit:Resend` (3 por 60 s).
- **Teto por endereço** (`SendBudget`): no máximo `Auth:EmailMaxPerHour` e-mails (padrão 5) por endereço por hora, somando cadastro e reenvio, contado também para endereços sem conta, então o 429 do reenvio é o mesmo para qualquer endereço. No cadastro o teto estourado só deixa de enviar, a resposta continua 202. O contador é em memória, por processo, com teto de 50 mil endereços.
- **Envio fora do caminho da requisição** (`QueuedEmailSender`): fila limitada (1000), três tentativas com espera, nada de endereço, corpo nem token em log (só tipo da mensagem e nome do tipo da exceção), métrica `lab.identity.email{kind,outcome}`. Um provedor lento ou fora do ar nunca muda a resposta do cadastro.
- **Provedores.** `Email:Provider` é obrigatório (sem padrão: o serviço não sobe sem escolher). `smtp` usa `System.Net.Mail` com `Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password` e `Email:From`; a senha só vem de variável de ambiente e nunca é logada. `fake` guarda as mensagens em memória, **recusa subir em Production** e só expõe `GET`/`DELETE /dev/outbox` com `Email:DevOutbox=true` fora de Production; esse endpoint nem é mapeado nos outros casos e não aparece no contrato. O ambiente é lido de `ASPNETCORE_ENVIRONMENT` e, sem valor, conta como Production.
- **Compose:** Mailpit (`axllent/mailpit`) recebe o SMTP local; a caixa de entrada fica em `http://localhost:8025` (`MAILPIT_UI_PORT`). Seed, demo, carga, smoke e e2e leem o token na API do Mailpit.

### O que é garantido (provado por teste)

Testes de unidade (`EmailConfirmationTests`, `SendBudgetTests`) e de integração pelo pipeline HTTP (`EmailConfirmationHttpTests`, `EmailDeliveryTests`):

- o token tem 43 caracteres base64url, dois cadastros nunca dividem token, o armazenamento tem só o hash e o prazo é o configurado (um segundo antes vale, no prazo não vale);
- confirmar ativa a conta e o login passa a funcionar; antes disso o login devolve o mesmo problema de um e-mail inexistente, passo a passo, inclusive o bloqueio por 5 falhas;
- repetir o token dá 400; token errado, expirado, usado, vazio, nulo e de 50 mil caracteres devolvem o mesmo status, título, detalhe, tipo e mídia; 16 confirmações simultâneas com o mesmo token têm exatamente uma vencedora (em memória e pelo HTTP);
- cadastro de e-mail novo, pendente e já ativo devolve o mesmo status, corpo, cabeçalhos e `Location`; o e-mail ativo recebe o aviso e a senha dele não muda; o tempo de cadastro de e-mail novo e de existente é da mesma ordem (mediana de 7 amostras, razão entre 0,4 e 2,5);
- cadastrar de novo antes de confirmar troca a senha e invalida o link anterior; o reenvio invalida o link anterior;
- o reenvio devolve o mesmo 202 para pendente, ativo e desconhecido; o teto por endereço dá 429 com `Retry-After` e a mesma forma para um endereço que existe e um que não existe; o teto volta quando a janela acaba; martelar o cadastro não manda mais que o teto de e-mails;
- limites por IP próprios de reenvio e de confirmação, sem gastar o orçamento do login;
- provedor que falha não muda a resposta do cadastro; a fila tenta de novo, segue para a próxima mensagem, não loga endereço nem token e descarta em vez de falhar quando enche;
- `SmtpEmailSender` fala SMTP de verdade com um servidor de teste (remetente, destinatário, assunto, corpo) e o serviço inteiro entrega, o token do e-mail confirma e o login passa;
- `Email:Provider` ausente ou desconhecido, `fake` em Production, host SMTP ausente, `Auth:EmailConfirmationHours` fora de 1 a 168, URL do console inválida e `Auth:EmailMaxPerHour` inválido impedem o serviço de subir; o endpoint de dev não existe sem o provedor `fake` e a flag, nem com SMTP;
- o contrato lista `confirmEmail` e `resendConfirmation` e não lista `/dev/outbox`;
- o texto dos e-mails (pt-BR e en) não leva travessão longo nem emoji;
- na pilha real (`make smoke`, `make seed`, e2e do console): o e-mail chega ao Mailpit por SMTP, o token dele confirma, repetir dá 400, o reenvio responde 202 igual e o usuário do seed entra.

### O que NÃO é garantido

1. **Pré-sequestro por cadastro repetido.** Quem cadastra o e-mail da vítima com uma senha que conhece deixa uma conta pendente. Se a vítima cadastrar depois, a senha dela substitui a do atacante (e o link do atacante morre). Se o atacante cadastrar de novo depois da vítima e antes de ela confirmar, a senha dele vence, e a vítima que abrir o e-mail mais novo ativa uma conta com a senha do atacante. O que mitiga: o teto de e-mails por hora, o limite por IP e o texto do e-mail ("se você não pediu, ignore"). O que fecharia: pedir a senha na tela de confirmação, ou ligar a ativação ao dispositivo que cadastrou. Não implementado.
2. **O tempo não é idêntico entre os ramos.** O hash PBKDF2 do cadastro domina e roda em todos, e o envio sai da requisição, mas o ramo de e-mail novo ainda grava a conta e o token. Testado só por razão entre medianas (0,4 a 2,5) no cadastro, não no reenvio nem na confirmação.
3. **Contas pendentes não expiram.** O e-mail fica reservado até o dono cadastrar de novo ou pedir um novo link. Não há limpeza das nunca confirmadas.
4. **O teto de e-mails por endereço é por processo e em memória** (50 mil endereços, acima disso novos endereços deixam de ser contados). Com N réplicas do Identity o teto efetivo é N vezes maior. Reiniciar o serviço zera o contador.
5. **Mensagem perdida.** A fila é em memória: se o processo cai com e-mails na fila, eles se perdem, e o usuário pede o reenvio. Passadas as três tentativas o e-mail é descartado com um aviso e a métrica `failed`.
6. **Entregabilidade real não foi provada.** Só foi provada a entrega por SMTP para um servidor de teste e para o Mailpit. Com um provedor de verdade ainda faltam SPF, DKIM, DMARC, tratamento de rejeição e bounce, e conferir que o provedor aceita `StartTls`.
7. **A confirmação consome o token antes de ativar a conta.** Se o processo morrer entre as duas escritas, o token fica gasto e a conta pendente; o usuário pede um novo link. Falha para o lado seguro.
8. **O limite por IP e o teto por endereço podem ser usados para negar o reenvio** de um endereço alheio (esgotar o teto dele por uma hora). O custo para a vítima é pedir de novo mais tarde.
9. **Quem controla a caixa de entrada controla a conta.** Não há segundo canal; o link é a única prova de posse.
10. **O link em `localhost` não é provado em HTTPS.** Em produção `Auth:ConsoleUrl` precisa ser `https`; a validação só exige http ou https.
11. **Não há recuperação de senha** (o mesmo mecanismo de token serviria, não foi feito).

## Investigação do teste de tempo do login

O teste `An_unknown_email_costs_about_as_much_as_a_wrong_password` falhou três vezes no CI e passou nas repetições: uma vez abaixo da faixa (razão 0,37) e duas acima (3,12 e 2,85). Foi investigado se era vazamento real.

- **O código é simétrico.** E-mail desconhecido, conta pendente e senha errada de conta ativa fazem cada um exatamente uma verificação PBKDF2 com 600 mil iterações. O `DummyHash` é gerado por `Passwords.Hash`, com os mesmos parâmetros dos hashes reais, então a verificação não sai cedo. Não há criação de registro de bloqueio por e-mail novo além de uma entrada em memória no `UnknownLoginTracker`.
- **Medido, 60 pares intercalados, máquina de 8 núcleos.** Medianas de desconhecido contra senha errada: ociosa 92,3 contra 91,9 ms, 92,2 contra 91,6 e 94,8 contra 94,2 (razão 1,00 a 1,01); com 8 laços de CPU 108,4 contra 107,1 (1,01); com 16 laços 300,7 contra 287,6 e 296,0 contra 291,6 (1,05 e 1,02). O mínimo das duas séries é igual (razão 0,99 a 1,03) em todos os cenários. Não existe diferença sistemática.
- **Causa provável da falha: o teste (inferida, não reproduzida no CI).** Ele media um bloco de 7 chamadas de desconhecido e depois um bloco de 7 de senha errada, cada bloco com cerca de 0,6 s. Em runner compartilhado, com outros projetos de teste rodando em paralelo, uma contenção de CPU que dura mais que um bloco infla todas as 7 amostras do mesmo bloco e o mínimo não escapa. O ruído caía em um lado só.
- **Correção do teste.** Aquecimento de 6 rodadas descartadas, 25 rodadas medidas, as três séries (desconhecido, senha errada, pendente) intercaladas com rotação de ordem a cada rodada, mediana de cada série e razão entre 0,7 e 1,4. A faixa foi escolhida pelos dados: razões observadas ficaram entre 0,99 e 1,05, e a omissão do hash do ramo desconhecido leva a razão a cerca de 0,01, muito fora da faixa. O teste cobre também o ramo pendente.

## Resumo do que ainda precisa de decisão do dono

1. ~~Ligar a lista compartilhada nos serviços sem Mongo~~ Feito no Compose (Transfers, Ledger e checkout). Fica a decisão de usar outro armazenamento (Redis) se o Mongo não for aceitável como dependência desses serviços.
2. ~~Reduzir `AUTH_SESSION_MINUTES` e introduzir refresh token~~ Feito (seção 4): 5 minutos de token de acesso e refresh token rotativo de 8 horas. Fica a janela de tolerância para resposta perdida, o alerta de reuso e o BFF com cookie `HttpOnly`.
3. ~~Confirmação por e-mail no cadastro~~ Feito (seção 5). Ficam o pré-sequestro por cadastro repetido, a limpeza de contas pendentes, um provedor SMTP real com SPF e DKIM e a recuperação de senha.
4. Bloqueio por (conta, IP) ou CAPTCHA contra negação de acesso de conta.
5. Limitador distribuído se o Identity passar a ter mais de uma réplica.
