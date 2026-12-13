# Tempo real: Server-Sent Events

O console recebe mudanças por push em vez de perguntar. O polling continua no lugar como plano B. Este documento diz o que existe, como foi provado e onde ainda não vale.

## O que existe

| Rota | Quem | O que emite |
|---|---|---|
| `GET /accounts/{id}/stream` | Accounts (5080) | Evento `balance` a cada mudança do read model da conta: `balance`, `currency`, `revision`, `occurredAt`. O `id` do frame é a `revision`. |
| `GET /transfers/{id}/stream` | Transfers (5087) | Evento `transfer` a cada transição da saga: `state`, `step`, `at`, `revision`, `failureReason`. O `id` do frame é a versão da saga. Ao chegar a um estado terminal o servidor manda `end` e fecha. |

Os dois contratos estão em `contracts/openapi/` como `text/event-stream`. O tipo do payload sai de `AccountChangedEvent` e `TransferStateEvent`.

Formato do fluxo:

```
: open
id: 7
event: balance
data: {"balance":150,"currency":"BRL","revision":7,"occurredAt":"2026-12-10T12:00:00+00:00"}

: heartbeat
event: end
data: {"reason":"token_expired"}
```

Motivos de `end`: `completed` (transferência terminal), `token_expired`, `revoked`.

![Server-Sent Events com Last-Event-ID](imagens/diagramas/realtime-sse.pt.png)

*Figura: abertura, eventos, heartbeat, fim e retomada.*

## Como o servidor decide

1. Mesma autenticação das outras rotas: JWT no header `Authorization`. `EventSource` não manda header, por isso o cliente usa `fetch` (ver abaixo).
2. Verificação na abertura, igual a `GET /accounts/{id}` e `GET /transfers/{id}`: sem token 401; token revogado 401 (mesma lista de `jti`); conta de outro cliente do mesmo tenant 403 (`account.forbidden`); conta de outro tenant ou inexistente 404. A rota de transferência só confere tenant, como o `GET` dela.
3. Limite por cliente: 5 streams abertos (`Streams:MaxPerCustomer`); o sexto recebe 429 `stream.too_many`. O limite vale por instância e conta só streams abertos: um stream que chega ao estado terminal manda `end`, fecha e libera a vaga na hora, assim como um cliente que desconecta.
4. Heartbeat: um comentário `: heartbeat` a cada 15 s de silêncio (`Streams:HeartbeatSeconds`).
5. O stream fecha sozinho quando o token expira (`exp`), com `end` e `token_expired`. A cada heartbeat o servidor confere de novo a lista de revogação; token revogado no meio do stream recebe `end` e `revoked`, em até um intervalo de heartbeat.
6. `Last-Event-ID`: o servidor só reenvia o estado atual se a revisão dele for maior que a informada. Sem o header, o primeiro frame é o estado atual.

## De onde vem o sinal

`AccountReadModelProjection` publica um `AccountChange` em `IAccountChangeNotifier` depois de gravar o read model. A implementação `InProcessAccountChangeNotifier` entrega ao canal de cada conexão aberta daquela conta. Cada canal guarda só o último valor: quem está lento recebe o estado mais novo, não uma fila. Como cada evento carrega o estado completo (saldo e revisão), pular um intermediário não perde informação.

`PublishAsync` não pode lançar nem esperar um consumidor lento, porque roda no caminho quente da projeção. A interface existe para trocar a implementação sem tocar na projeção nem no endpoint. Com `Redis__ConnectionString` preenchido, `RedisAccountChangeNotifier` entrega também aos clientes de outras instâncias por Redis Pub/Sub (ver [Cache quente e Redis](CACHE-QUENTE.md)). Sem ele, vale o notificador em memória.

A rota de transferência não usa notificador: a saga roda no mesmo processo mas persiste no Postgres, e a rota lê a saga a cada 250 ms (`Streams:TransferPollMillis`) enquanto o stream está aberto, emitindo só quando a versão muda. É polling no servidor, não push do banco.

## Cliente tipado (`clients/typescript/src/stream.ts`)

`openAccountStream` e `openTransferStream` usam `fetch`. Fora do navegador (smoke) mandam o bearer no header; no console não há token: a opção `credentials: "same-origin"` faz o navegador mandar o cookie de sessão e o BFF acrescenta o `Authorization` ao chamar o serviço, um parser de SSE incremental (`SseParser`) e reconexão com backoff (500 ms, 1 s, 2 s, 4 s, 8 s) mandando `Last-Event-ID`. A contagem de falhas só zera quando chega dado. Para de vez em 401, 403, 404, 429, no evento `end`, depois de 5 falhas seguidas ou ao fechar. Uma conexão muda por mais de 45 s é derrubada e reaberta.

## Console (`clients/web`)

`useStream` (`src/lib/useStream.ts`) abre o stream só com sessão ativa e fecha ao desmontar, ao sair e ao expirar por inatividade (a sessão some e o efeito limpa). O estado é `off`, `connecting`, `live` ou `polling`.

- Conta: um evento com revisão maior que a exibida dispara a leitura de saldo e extrato; a animação de saldo é a mesma de sempre. Eco da própria escrita não relê. Se o stream desiste, a tela lê a conta a cada 10 s enquanto a aba está visível.
- Recibo de transferência: com o stream ativo o polling para; cada transição faz uma leitura. Se o stream cai depois de ativo, o polling antigo volta.
- Indicador: o selo "Sincronizado" ganha o ponto pulsante (`data-live`) e o texto ", ao vivo" só para leitores de tela. Não há região `aria-live` nova, então não há anúncio de status. O anúncio de saldo é o que já existia (`Amount`, `aria-live="polite"`, só quando o valor muda).
- Segurança: o `connect-src` da CSP é só `'self'`: o stream vai para `/api/accounts/accounts/{id}/stream` ou `/api/transfers/transfers/{id}/stream` na própria origem, pelo BFF, que repassa o SSE sem buffer (flush a cada pedaço, `Last-Event-ID` e o heartbeat de 15 s intactos, cancelamento propagado). A abertura passa pelo mesmo `requestGuard` (origem permitida e segmento de caminho seguro) antes de sair do navegador.
- Fim por expiração do token: o serviço fecha o stream com `end` e `token_expired` quando o JWT que o BFF mandou vence (o BFF só renova no próximo pedido). O cliente, sem token para renovar, reconecta uma vez com `Last-Event-ID`; a nova conexão passa pelo BFF, que renova a sessão antes de abrir. O `refresh.spec.ts` (`make web-e2e-refresh`, token de 1 minuto) prova essa reconexão e a renovação.

## Prova

| O quê | Onde |
|---|---|
| Notificador, projeção publica, cap, formato do frame | `Lab.Accounts.Tests`, `Lab.BuildingBlocks.Tests` |
| 401, 403, 404, token revogado antes e durante, estado inicial, `Last-Event-ID`, heartbeat, cap com 429, fim por expiração | `AccountStreamTests` |
| Estados da saga até o terminal, `end`, `Last-Event-ID`, 401, 404 de outro tenant, 429 com o limite ocupado por streams abertos numa transferência segurada em `Running`, e a vaga de volta quando um deles fecha | `TransferStreamTests` (precisa do Postgres) |
| Contra os containers: evento chega depois de um depósito, 401 sem token, 403 outro cliente, 404 outro tenant e conta inexistente, transferência termina com `end` | `make smoke` (`clients/typescript/src/smoke.ts`) |
| Parser, reconexão, backoff, parada, hook, fallback, cleanup | `stream.test.ts`, `useStream.test.tsx`, `AccountStream.test.tsx`, `TransferStream.test.tsx` |
| Depósito feito pela API aparece no console aberto sem recarregar, sem `Authorization` na requisição do navegador, pela origem do BFF; fallback com 429; axe claro e escuro | `e2e/realtime.spec.ts` |
| O SSE atravessa o BFF sem buffer, com `Last-Event-ID`, cancelamento e heartbeat; evento de saldo por cookie; reconexão depois do fim por expiração de token | `ProxyTests` (`Lab.Bff.IntegrationTests`), seção BFF do `make smoke`, `e2e/refresh.spec.ts` |

## Limites (leia antes de afirmar algo)

- Sem Redis configurado, uma instância só: o notificador é em memória do processo. Com Redis, a entrega entre instâncias foi provada no nível do notificador (dois objetos, um Redis), não com duas réplicas reais da API rodando projeções. O limite de 5 streams continua contado por réplica. Redis fora do ar tira o push entre instâncias e o console cai no polling.
- O sinal sai do read model, que é eventualmente consistente. O evento chega depois que a projeção gravou; a tela relê o razão e o extrato, e o loop de sincronização que já existia cobre o atraso do extrato.
- A revogação no meio do stream é conferida a cada heartbeat (15 s), não na hora.
- Cada stream de transferência consulta o Postgres a cada 250 ms. Serve para o laboratório, não para milhares de conexões.
- O navegador limita conexões HTTP/1.1 por origem (6). Streams de conta e de transferência estão em portas diferentes, mas várias abas da mesma conta competem pelo mesmo limite.
- Aba oculta continua com o stream aberto.
- O BFF e o proxy do Vite foram exercitados com SSE; o Caddy e o nginx de `clients/web/deploy` foram configurados para não bufferizar (`flush_interval -1`, `proxy_buffering off`), mas só o Caddyfile foi validado, e só em sintaxe. Nenhum CDN foi testado. O servidor manda `Cache-Control: no-store` e `X-Accel-Buffering: no`; um proxy que acumule resposta quebra o push sem aviso.
- Sem teste de carga e sem métrica de streams abertos.
- O manifesto de k3s e os cabeçalhos de deploy do front não foram alterados nem testados com SSE.
