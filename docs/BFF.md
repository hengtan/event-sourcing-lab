# BFF: o navegador nunca vê um token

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


Aqui você vê como o console web autentica sem que o navegador jamais tenha um token na mão. O console conversa com um servidor da mesma origem, o BFF (`src/Services/Bff`, porta 5094), e a sessão do navegador é só um cookie `HttpOnly` com um id opaco. O token de acesso e o refresh token ficam no servidor, cifrados, e é o BFF que os repassa aos serviços. Por isso nenhum JavaScript da página, nem mesmo o de um XSS, consegue ler esses tokens: eles nunca chegam lá.

## Arquitetura

```mermaid
flowchart LR
  B[Navegador<br/>cookie HttpOnly] -->|/bff/session<br/>/api/service/path| X[BFF :5094]
  X -->|Authorization: Bearer| S[Accounts, Transfers, Ledger, Orders...]
  X -->|login, refresh, revoke| I[Identity :5088]
  X <-->|sessão cifrada| R[(Redis)]
```

- `POST /bff/session` recebe e-mail, senha e código TOTP, chama o Identity, guarda os tokens e responde só com o perfil (`customerId`, `tenantId`, `email`, `roles`, `expiresAt`), além de definir o cookie.
- `GET /bff/session` devolve o mesmo perfil e conta como atividade. O console chama essa rota ao abrir a página, que é o que mantém a pessoa logada depois de recarregar, e também a usa como keepalive.
- Só quatro rotas do Identity funcionam sem sessão, numa lista fixa em `ProxyRules`: `POST /customers`, `POST /customers/confirm`, `POST /customers/confirmation` e `GET /banks`. Todo o resto de `/api/identity` exige sessão, e `/sessions*` nunca passa pelo proxy.
- `DELETE /bff/session` revoga a sessão no Identity, apaga do store e limpa o cookie. A chamada é idempotente, ou seja, responde 204 mesmo sem sessão.
- `/api/{service}/{**path}` é o proxy reverso. O `service` sai de uma lista fixa (identity, accounts, transfers, ledger, orders, inventory, payments, invoices, notifications, antifraud) e as URLs internas vêm de `Bff:Upstreams:*`, então um serviço desconhecido responde 404 `bff.unknown_route`. O caminho também não aceita `..`, `//`, `\`, `%` nem caracteres de controle.

No caminho até o serviço, o proxy:

- Monta o `Authorization: Bearer` a partir da sessão, e o `Cookie` e o `Authorization` do cliente nunca seguem adiante.
- Repassa só uma lista de cabeçalhos de requisição (`Accept`, `Content-Type`, `Idempotency-Key`, `traceparent`, `Last-Event-ID`, `X-Correlation-Id`, `If-Match` e poucos mais) e uma lista de cabeçalhos de resposta, descartando os cabeçalhos hop-by-hop.
- Devolve o status e o `application/problem+json` do serviço sem tocar neles, inclusive um status que veio sem corpo, que o BFF não transforma em problema próprio (`RelayAsIs`). A única mudança é que um `Location` relativo ganha o prefixo `/api/{service}`.
- Repassa o IP do cliente em `X-Forwarded-For`, para o limite por IP do Identity continuar valendo (o Identity confia nesse cabeçalho só vindo da rede do compose, `Proxy:TrustedNetworks`).
- Passa SSE sem buffer: usa `ResponseHeadersRead`, faz flush a cada pedaço, propaga o cancelamento e mantém intactos o `Last-Event-ID` e o heartbeat de 15 s do serviço.
- Continua o trace, já que o `traceparent` segue para o serviço. Assim o Jaeger mostra o BFF e o serviço na mesma árvore.

## Sequência

```mermaid
sequenceDiagram
  participant B as Navegador
  participant X as BFF
  participant R as Redis
  participant I as Identity
  participant S as Serviço
  B->>X: POST /bff/session (Origin, X-Lab-Csrf)
  X->>I: POST /sessions (X-Forwarded-For)
  I-->>X: access + refresh
  X->>R: grava sessão cifrada (id novo de 256 bits)
  X-->>B: 200 perfil + Set-Cookie HttpOnly (sem token no corpo)
  B->>X: POST /api/accounts/accounts (cookie, X-Lab-Csrf)
  X->>R: lê a sessão
  alt access vence em menos de 30 s
    X->>R: trava (SET NX PX)
    X->>I: POST /sessions/refresh
    X->>R: grava (compare-and-swap)
  end
  X->>S: Authorization: Bearer
  S-->>X: resposta
  X-->>B: resposta intacta
```

![Login, refresh rotativo e sessão do BFF](imagens/diagramas/auth-session.pt.png)

*Figura: o navegador só tem o cookie, e os tokens ficam no servidor.*

## Sessão no servidor

- O id tem 256 bits de um gerador criptográfico, em base64url, com 43 caracteres. Um id em formato errado é recusado sem nem ir ao store.
- O store é a interface `ISessionStore`, com duas implementações: memória, para testes e execução avulsa com uma réplica só, e Redis (`Redis:ConnectionString`). No Redis, cada sessão é um hash, e scripts Lua cuidam de criar, trocar com comparação de versão, tocar e liberar a trava.
- A falha é fechada: se o store não responde, a requisição vira 503 `bff.session_store_unavailable` com `Retry-After`. Nunca existe fallback para "deixa passar" nem para a memória.
- A sessão vence com 15 minutos de inatividade (`Bff:IdleMinutes`) ou 8 horas absolutas (`Bff:AbsoluteHours`), o que vier primeiro. O prazo absoluto também fica limitado pelo refresh token do Identity.
- Em repouso, a sessão é cifrada com AES-256-GCM. A chave deriva de `Bff:SessionKey` (`BFF_SESSION_KEY` no compose e no `.env.example`, no mínimo 32 bytes, `openssl rand -base64 48`) por HKDF-SHA256, e o BFF se recusa a subir sem ela. O id da sessão entra como dado associado (AAD), por isso copiar um registro cifrado para outro id não o abre. Os tokens e o e-mail vão cifrados, enquanto o resto (papéis, prazos) fica em claro.
- O id muda no login e na mudança de privilégio (ao confirmar o TOTP), e o antigo deixa de valer na hora. É isso que fecha a porta para session fixation.

## Renovação silenciosa

Quando o token de acesso vence em menos de 30 s (`Bff:RefreshLeadSeconds`), o BFF renova o token antes de repassar a chamada. Alguns pontos importam aqui:

- A renovação é single-flight. Na mesma réplica, chamadas simultâneas esperam a mesma renovação; entre réplicas, há uma trava no Redis (`SET NX PX`) e, depois de obtê-la, a sessão é lida de novo, de modo que quem perdeu a corrida usa o resultado de quem ganhou. Isso existe porque o Identity trata um refresh token já usado como roubo e revoga a família inteira, então duas réplicas renovando com o mesmo token derrubariam o usuário.
- Se o Identity recusa o refresh token, o BFF apaga a sessão e responde 401 `session.expired`, e o console sai com o motivo `expired`.
- Quando o serviço responde 401, o BFF força uma renovação e repete a chamada uma vez. Se vier um segundo 401, ele volta ao cliente. Uma chamada com `X-Admin-Key` não é repetida.
- Com o Identity fora do ar, a chamada segue enquanto o token ainda vale. Com o token vencido, o resultado é 503 `bff.identity_unavailable`, e não uma sessão apagada.

## Cookie

| Atributo | Valor | Motivo |
|---|---|---|
| `HttpOnly` | sempre | script da página não lê o cookie |
| `Secure` | `Bff:SecureCookies` (padrão `true`; o compose local usa `false`) | só viaja por HTTPS fora do localhost |
| `SameSite` | `Strict` | veja abaixo |
| `Path` | `/` | exigido pelo prefixo `__Host-` |
| `Domain` | ausente | cookie preso ao host, sem subdomínios |
| Nome | `__Host-lab_session` em HTTPS, `lab_session` em HTTP local | o prefixo `__Host-` exige `Secure`, que o navegador não aceita em `http://localhost` |
| Validade | cookie de sessão (sem `Max-Age`) | fechar o navegador encerra; o prazo real é do servidor |

O `SameSite=Strict` foi escolhido porque o console é um app de uma origem só e o login é um formulário próprio, sem redirecionamento de um provedor de identidade que precise devolver a pessoa com o cookie (o caso que obriga a `Lax`). Com `Strict`, uma página de outro site não consegue nem mandar o cookie numa requisição forjada. O custo é que um link de fora para o console abre a página sem cookie, mas o console é uma SPA: ele carrega os arquivos estáticos e depois chama `GET /bff/session` por `fetch` do próprio site, que leva o cookie. Se o login passar a usar OIDC com redirecionamento, a escolha precisa ser revista (`Lax`).

## CSRF

Toda requisição de método não seguro (tudo que não é GET, HEAD ou OPTIONS) em `/bff/*` e `/api/*` precisa de:

1. o cabeçalho `X-Lab-Csrf: 1`; e
2. um `Origin` permitido (`Bff:AllowedOrigins`); sem `Origin`, o `Referer` serve de reserva.

Qualquer falha resulta em 403 `csrf.rejected`. As duas checagens andam juntas porque uma cobre a outra. Um site de outra origem não consegue mandar o cabeçalho customizado sem um preflight, e o preflight falha porque o CORS está desligado (`Cors:Disabled`). Já o `Origin` é o navegador que define sozinho, e o JavaScript não consegue forjá-lo. GET não muda estado, por isso dispensa a checagem. `Bff:AllowedOrigins` alimenta só essa checagem: o BFF não responde a nenhum preflight e não emite `Access-Control-Allow-*`.

## Limites, métricas e logs

- O limitador de taxa e o `WriteCapacity` são os de `Lab.Web`. Para o BFF, métodos não seguros contam como escrita (`WritesOnUnsafeMethods`), então a janela de escrita vale sem exigir `Idempotency-Key` no próprio BFF.
- As métricas seguem o estilo do `LabMetrics`: `lab.bff.sessions` (evento e motivo), `lab.bff.refresh` (resultado), `lab.bff.csrf_rejections` (motivo), `lab.bff.upstream.duration` (por serviço e classe de status) e `lab.bff.upstream.failures`.
- Os logs não trazem token, cookie, corpo nem cabeçalho de autorização. Um teste captura a saída do logger durante login, proxy, renovação e logout e procura esses valores nela.
- O corpo da requisição é lido para memória até 1 MiB (`Bff:MaxRequestBodyBytes`); acima disso, a resposta é 413 `bff.body_too_large`. Ler o corpo inteiro simplifica a repetição depois de um 401.
- Os erros do próprio proxy são 502 `bff.upstream_unreachable` e 504 `bff.upstream_timeout`.

## O que foi provado e como

Tudo abaixo rodou nesta fase, com os números do relatório final:

| O quê | Como |
|---|---|
| Cifra, CSRF (matriz de métodos, origens, Referer), lista de serviços, cabeçalhos, single-flight, falha fechada, cifra em repouso, fixação de sessão | testes unitários `Lab.Bff.Tests` |
| Proxy contra upstream real (Kestrel), SSE sem buffer, `Last-Event-ID`, cancelamento, 401 com repetição, Redis real, Identity real em processo, IP por cliente | testes de integração `Lab.Bff.IntegrationTests` |
| Regras de dependência (o BFF não conhece código de serviço) | `Lab.ArchitectureTests` |
| Contrato publicado e completo para o cliente gerado | `make openapi`, `make audit`, `make client` |
| Cookie HttpOnly sem token no corpo, chamada proxy, 403 sem cabeçalho, 403 com Origin errado, replay do cookie depois do logout, evento de saldo por SSE | seção BFF do `make smoke` |
| Renovação transparente com token de 1 minuto | `make web-e2e-refresh` (smoke e `refresh.spec.ts`) |
| `document.cookie` sem sessão, storage sem token, nenhuma requisição com `Authorization`, flags do cookie, POST forjado, recarregar mantém a sessão, logout mata | `security-bff.spec.ts` (Playwright) |

## O que não está provado ou não existe

- Um XSS ainda age como o usuário enquanto a página está aberta. Como roda na origem, um script injetado consegue chamar `/api/*` com o cookie e o cabeçalho certos. O que ele não consegue mais é levar um token embora, porque não há token para ler e o cookie é `HttpOnly`, ou seja, o ataque não sobrevive à aba aberta. A defesa contra chegar até aí continua sendo a CSP.
- O store em memória serve para uma réplica só. Com várias réplicas, use Redis.
- Se o BFF cair entre a resposta do Identity a um refresh e a gravação no store, o refresh token novo se perde e o antigo já foi usado. O próximo refresh é lido como reuso, a família é revogada e a pessoa precisa entrar de novo.
- Não há rotação de `Bff:SessionKey`, então trocar a chave invalida todas as sessões e as pessoas precisam entrar de novo.
- O timer de inatividade do servidor conta requisições, por isso quem só lê a tela depende do keepalive do console (um `GET /bff/session` a cada 4 minutos enquanto há atividade); sem ele o servidor encerraria a sessão aos 15 minutos.
- O IP do cliente em `X-Forwarded-For` só vale se o Identity só aceitar tráfego da rede do BFF. Como o compose publica a porta do Identity no host, alguém com acesso direto a ela e à rede confiada poderia forjar o cabeçalho. Em produção, o Identity não deve ser alcançável de fora.
- O BFF não foi exercitado atrás de um proxy TLS real nem com o prefixo `__Host-` no navegador (o ambiente local é HTTP). O `Caddyfile` foi validado com `caddy validate`, mas o `nginx.conf` não, porque o nginx não está instalado aqui.
- A rota `GET /admin/reconciliation` não foi auditada para mudança de estado.
- Um 401 de serviço por `X-Admin-Key` errada não é repetido, de propósito.
