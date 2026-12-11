# Segurança do Identity: logout, refresh token, limite de taxa e e-mail

Fecha três achados de back-end da auditoria web (itens 8, 9 e 10 de `docs/SEGURANCA-WEB.md`). Nada aqui promete "inviolável": o texto diz o que é garantido, o que foi provado por teste e o que continua aberto. A seção 4 acrescenta o refresh token rotativo.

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
2. **O cadastro agora responde igual para e-mail novo e já existente, mas a enumeração não está fechada de verdade.** `POST /customers` devolve sempre **202** com o mesmo corpo (`{"status":"accepted"}`) e sem `Location`, para e-mail novo ou já cadastrado; a conta existente não muda (a senha enviada na repetição é descartada, provado por teste). O custo de CPU é o mesmo nos dois caminhos (o hash da senha roda antes de tentar gravar). Erros que não dependem da existência (e-mail inválido 422, senha fraca 400, limite 429) continuam como eram. O que sobra, dito com honestidade: (a) quem registra `X` com a senha `Q` e em seguida faz login com `X`/`Q` descobre se `X` era novo (o login só funciona se a conta foi criada agora), então o oráculo passou do cadastro para "cadastrar e tentar entrar", ao custo de criar uma conta quando `X` for novo; (b) o dono de um e-mail já cadastrado não é avisado de que alguém tentou cadastrar o mesmo e-mail (não há infraestrutura de e-mail); (c) o id do cliente deixou de vir no cadastro, vem no login (`SessionResponse.customerId`). O fechamento real exige confirmação por e-mail (conta inativa até confirmar, aviso ao dono do e-mail), não implementado. O limite por IP apenas reduz a velocidade da varredura. O console cadastra e entra em seguida; se o login falha depois do cadastro, mostra uma mensagem única ("não foi possível concluir o cadastro... se já tem conta, use Entrar") que não confirma nem nega a existência.
3. **O contador de e-mails desconhecidos é em memória e por processo**, com teto de 50 mil entradas. Com mais de uma réplica do Identity, cada uma conta separado. Sob inundação acima do teto, e-mails novos deixam de ser rastreados (o limite por IP continua valendo).
4. **O limitador também é por processo.** Com N réplicas o limite efetivo é N vezes maior, a menos que o balanceador use afinidade por IP.
5. **Atrás de NAT corporativo** muitos usuários dividem um IP. Ajuste os limites por variável de ambiente.
6. **O teste de tempo é estatístico** (mediana de 5 amostras, razão entre 0,4 e 2,5): pega regressão grosseira, não prova ausência de canal de tempo.
7. No `docker-compose` local, todo cliente chega ao contêiner com o IP do gateway da rede Docker, então todos dividem o mesmo orçamento. Para e2e pesado, suba os limites por variável de ambiente.

## 3. Validação de e-mail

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

- A validação confirma a forma, não a existência nem a posse do endereço. Não há verificação por e-mail.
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

## Resumo do que ainda precisa de decisão do dono

1. ~~Ligar a lista compartilhada nos serviços sem Mongo~~ Feito no Compose (Transfers, Ledger e checkout). Fica a decisão de usar outro armazenamento (Redis) se o Mongo não for aceitável como dependência desses serviços.
2. ~~Reduzir `AUTH_SESSION_MINUTES` e introduzir refresh token~~ Feito (seção 4): 5 minutos de token de acesso e refresh token rotativo de 8 horas. Fica a janela de tolerância para resposta perdida, o alerta de reuso e o BFF com cookie `HttpOnly`.
3. Confirmação por e-mail no cadastro (conta inativa até confirmar, aviso ao dono do e-mail) para fechar de verdade a enumeração por `POST /customers`. A resposta única já existe.
4. Bloqueio por (conta, IP) ou CAPTCHA contra negação de acesso de conta.
5. Limitador distribuído se o Identity passar a ter mais de uma réplica.
