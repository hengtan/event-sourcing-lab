# Segurança do Identity: logout, limite de taxa e e-mail

Fecha três achados de back-end da auditoria web (itens 8, 9 e 10 de `docs/SEGURANCA-WEB.md`). Nada aqui promete "inviolável": o texto diz o que é garantido, o que foi provado por teste e o que continua aberto.

## Modelo de ameaça

| Ameaça | Atacante | Alvo |
|---|---|---|
| Token roubado (XSS, máquina compartilhada, log vazado) continua valendo após "Sair" | Quem obteve o JWT | Sessão do cliente |
| Força bruta e varredura de e-mails em `POST /sessions` e `POST /customers` | Qualquer host na internet | Contas e privacidade dos cadastrados |
| Negação de acesso: errar a senha de propósito para bloquear a conta alheia | Qualquer host | Disponibilidade da conta da vítima |
| Marcação ou caracteres de controle em e-mail chegando a outros consumidores (e-mail, painel, log) | Quem cadastra | Quem renderiza ou envia para esse e-mail |
| Falsificar `X-Forwarded-For` para escapar do limite ou para incriminar outro endereço | Qualquer host | O limitador por IP |

## 1. Logout e revogação

### O que existe

- `DELETE /sessions/current` (operação `logout`): exige um token válido, grava o `jti` do token usado na chamada em uma lista de revogação e devolve 204. Repetir a chamada com o mesmo token continua devolvendo 204 (idempotente). O `jti` vem do token autenticado, nunca do corpo: ninguém revoga a sessão de outra pessoa.
- Toda validação de bearer (Identity, Accounts, Transfers, Ledger, Orders e os demais que usam `AddLabWeb`) consulta a mesma lista no evento `OnTokenValidated`. O código fica em um lugar só: `Lab.Auth/TokenRevocation.cs`. Token revogado vira 401.
- A lista é uma interface (`ITokenRevocationStore`) com duas implementações: em memória (`Lab.Auth`) e Mongo (`Lab.Auth.Mongo`, banco `auth`, coleção `revoked_tokens`). O Mongo guarda `_id = jti` e `expiresAt = exp do token + 30 s`, com índice TTL (`expireAfterSeconds = 0`): o Mongo apaga a entrada sozinho quando o token já estaria expirado de qualquer jeito. A leitura filtra `expiresAt > agora`, então uma entrada vencida nunca conta como revogada mesmo antes de o monitor de TTL (roda a cada cerca de 60 s) apagá-la.
- A implementação em memória apaga as entradas vencidas a cada escrita.
- O tempo de vida do token agora é configurável: `Auth:SessionMinutes` (padrão 30, aceita 1 a 1440). O padrão não mudou.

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
4. **Não há refresh token nem "sair de todos os dispositivos".** O logout revoga um token por vez. Revogar tudo de um cliente exigiria um registro de sessão ou um "revogado antes de" por cliente, não implementado.
5. **Um token sem `jti` ou sem `exp` não pode ser revogado** (`422 session.not_revocable`). Os tokens do próprio Identity sempre têm os dois.
6. **Logout com token já expirado** devolve 401: não há o que revogar e o token já é inválido.
7. **O token roubado continua válido até o logout acontecer.** Quem roubou e usou antes do logout não é desfeito. O que reduz a janela é um tempo de vida menor (`AUTH_SESSION_MINUTES`, recomendação de 5 a 10 minutos com refresh), que é mudança de contrato com o front e fica como decisão do dono.
8. **Latência.** Cada requisição autenticada de cliente faz uma leitura indexada por `_id` no Mongo. Sem cache de propósito: um cache atrasaria a revogação.

## 2. Limite de taxa e login não enumerável

### O que existe

- Limitador do ASP.NET Core (`Microsoft.AspNetCore.RateLimiting`) no Identity, por endereço do cliente. A parte global agora é compartilhada por todos os serviços e está em [LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md); aqui ficam as regras de login e cadastro:
  - global: janela deslizante, `RateLimit:Global` (padrão do código 600 por 60 s, o Compose do Identity usa 300), exceto `/health`, `/metrics`, `/openapi` e streams;
  - `POST /sessions`: janela fixa, `RateLimit:Login` (padrão 10 por 60 s);
  - `POST /customers`: janela fixa, `RateLimit:Register` (padrão 5 por 60 s).
  Cada regra aceita `Permit` e `WindowSeconds`; valor menor que 1 impede o serviço de subir. No compose: `RATE_LIMIT_GLOBAL_PERMIT`, `RATE_LIMIT_LOGIN_PERMIT`, `RATE_LIMIT_REGISTER_PERMIT`.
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

## Resumo do que ainda precisa de decisão do dono

1. ~~Ligar a lista compartilhada nos serviços sem Mongo~~ Feito no Compose (Transfers, Ledger e checkout). Fica a decisão de usar outro armazenamento (Redis) se o Mongo não for aceitável como dependência desses serviços.
2. Reduzir `AUTH_SESSION_MINUTES` e introduzir refresh token (mudança de contrato com o front).
3. Confirmação por e-mail no cadastro (conta inativa até confirmar, aviso ao dono do e-mail) para fechar de verdade a enumeração por `POST /customers`. A resposta única já existe.
4. Bloqueio por (conta, IP) ou CAPTCHA contra negação de acesso de conta.
5. Limitador distribuído se o Identity passar a ter mais de uma réplica.
