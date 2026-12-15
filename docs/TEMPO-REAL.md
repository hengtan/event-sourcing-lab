# Tempo real: Server-Sent Events

O console recebe as mudanças por push em vez de ficar perguntando, e o polling continua no lugar como plano B. Aqui você vê o que existe, como foi provado e onde ainda não vale.

## O que existe

| Rota | Quem | O que emite |
|---|---|---|
| `GET /accounts/{id}/stream` | Accounts (5080) | Um evento `balance` a cada mudança do read model da conta, com `balance`, `currency`, `revision` e `occurredAt`. O `id` do frame é a `revision`. |
| `GET /transfers/{id}/stream` | Transfers (5087) | Um evento `transfer` a cada transição da saga, com `state`, `step`, `at`, `revision` e `failureReason`. O `id` do frame é a versão da saga, e quando a saga chega a um estado terminal o servidor manda `end` e fecha. |

Os dois contratos estão em `contracts/openapi/` como `text/event-stream`, e o tipo do payload sai de `AccountChangedEvent` e `TransferStateEvent`.

O fluxo tem este formato:

```
: open
id: 7
event: balance
data: {"balance":150,"currency":"BRL","revision":7,"occurredAt":"2026-12-10T12:00:00+00:00"}

: heartbeat
event: end
data: {"reason":"token_expired"}
```

O `end` tem três motivos possíveis: `completed` (transferência terminal), `token_expired` e `revoked`.

![Server-Sent Events com Last-Event-ID](imagens/diagramas/realtime-sse.pt.png)

*Figura: abertura, eventos, heartbeat, fim e retomada.*

## Como o servidor decide

1. A autenticação é a mesma das outras rotas: JWT no header `Authorization`. Como o `EventSource` não manda header, o cliente usa `fetch` (veja abaixo).
2. Na abertura, a verificação é igual à de `GET /accounts/{id}` e `GET /transfers/{id}`: sem token, 401; token revogado, 401 (mesma lista de `jti`); conta de outro cliente do mesmo tenant, 403 (`account.forbidden`); conta de outro tenant ou inexistente, 404. A rota de transferência só confere o tenant, assim como o `GET` dela.
3. Cada cliente pode ter 5 streams abertos (`Streams:MaxPerCustomer`), e o sexto recebe 429 `stream.too_many`. O limite vale por instância e conta só streams abertos, por isso um stream que chega ao estado terminal manda `end`, fecha e libera a vaga na hora, do mesmo jeito que um cliente que desconecta.
4. Depois de 15 s de silêncio, o servidor manda um comentário `: heartbeat` (`Streams:HeartbeatSeconds`).
5. O stream fecha sozinho quando o token expira (`exp`), com `end` e `token_expired`. A cada heartbeat o servidor confere de novo a lista de revogação, então um token revogado no meio do stream recebe `end` e `revoked` em até um intervalo de heartbeat.
6. Com `Last-Event-ID`, o servidor só reenvia o estado atual se a revisão dele for maior que a informada. Sem o header, o primeiro frame é o estado atual.

## De onde vem o sinal

Depois de gravar o read model, a `AccountReadModelProjection` publica um `AccountChange` em `IAccountChangeNotifier`. A implementação `InProcessAccountChangeNotifier` entrega a mudança ao canal de cada conexão aberta daquela conta, e cada canal guarda só o último valor: quem está lento recebe o estado mais novo, não uma fila. Como cada evento carrega o estado completo (saldo e revisão), pular um intermediário não perde informação.

O `PublishAsync` não pode lançar exceção nem esperar um consumidor lento, porque roda no caminho quente da projeção. A interface existe justamente para trocar a implementação sem mexer na projeção nem no endpoint. Com `Redis__ConnectionString` preenchido, o `RedisAccountChangeNotifier` entrega também aos clientes de outras instâncias via Redis Pub/Sub (veja [Cache quente e Redis](CACHE-QUENTE.md)); sem ele, vale o notificador em memória.

A rota de transferência não usa notificador. A saga roda no mesmo processo, mas persiste no Postgres, e a rota lê a saga a cada 250 ms (`Streams:TransferPollMillis`) enquanto o stream está aberto, emitindo só quando a versão muda. Ou seja, é polling no servidor, não push do banco.

## Cliente tipado (`clients/typescript/src/stream.ts`)

`openAccountStream` e `openTransferStream` usam `fetch`. Fora do navegador (no smoke), eles mandam o bearer no header. No console não há token: a opção `credentials: "same-origin"` faz o navegador mandar o cookie de sessão, e o BFF acrescenta o `Authorization` ao chamar o serviço. O cliente traz um parser de SSE incremental (`SseParser`) e reconecta com backoff (500 ms, 1 s, 2 s, 4 s, 8 s), mandando `Last-Event-ID`.

A contagem de falhas só zera quando chega dado. O cliente para de vez em 401, 403, 404 e 429, no evento `end`, depois de 5 falhas seguidas ou quando é fechado, e uma conexão muda por mais de 45 s é derrubada e reaberta.

## Console (`clients/web`)

O `useStream` (`src/lib/useStream.ts`) só abre o stream com sessão ativa e aba visível, e o fecha ao desmontar, ao sair, ao expirar por inatividade (a sessão some e o efeito limpa) e quando a aba fica oculta. O estado pode ser `off`, `connecting`, `live` ou `polling`.

- Numa aba oculta, o stream fecha e o estado vira `off`, por isso a aba deixa de ocupar uma das 5 vagas do cliente e uma das 6 conexões do navegador. Quando a aba volta a ficar visível, abre um stream novo, sem `Last-Event-ID`, e o primeiro frame é o estado atual. Como esse estado chega com a revisão mais nova, a conta relê saldo e extrato e o recibo relê a transferência pelo mesmo caminho de sempre, ou seja, nada do que aconteceu com a aba escondida se perde.

- Na conta, um evento com revisão maior que a exibida dispara a leitura de saldo e extrato, e a animação de saldo é a mesma de sempre. O eco da própria escrita não provoca releitura. Se o stream desiste, a tela lê a conta a cada 10 s enquanto a aba está visível.
- No recibo de transferência, o polling para enquanto o stream está ativo, e cada transição faz uma leitura. Se o stream cai depois de ativo, o polling antigo volta.
- No indicador, o selo "Sincronizado" ganha o ponto pulsante (`data-live`) e o texto ", ao vivo", que só leitores de tela leem. Não há região `aria-live` nova, então não há anúncio de status; o anúncio de saldo é o que já existia (`Amount`, `aria-live="polite"`, só quando o valor muda).
- Na segurança, o `connect-src` da CSP é só `'self'`. O stream vai para `/api/accounts/accounts/{id}/stream` ou `/api/transfers/transfers/{id}/stream` na própria origem, pelo BFF, que repassa o SSE sem buffer (flush a cada pedaço, `Last-Event-ID` e o heartbeat de 15 s intactos, cancelamento propagado). Antes de sair do navegador, a abertura passa pelo mesmo `requestGuard` (origem permitida e segmento de caminho seguro).
- Quando o token expira, o serviço fecha o stream com `end` e `token_expired` no vencimento do JWT que o BFF mandou, já que o BFF só renova no próximo pedido. O cliente, que não tem token para renovar, reconecta uma vez com `Last-Event-ID`, e essa nova conexão passa pelo BFF, que renova a sessão antes de abrir. O `refresh.spec.ts` (`make web-e2e-refresh`, token de 1 minuto) prova a reconexão e a renovação.

## Métricas

Todo stream aberto por `ServerSentEvents.PumpAsync` entra em duas métricas do medidor `Lab`, então você vê quantas conexões cada réplica segura e quanto o push demora sem precisar de teste de carga.

| Métrica | Tipo | Rótulos | O que mede |
|---|---|---|---|
| `lab.sse.open_streams` | up-down counter (no Prometheus, `lab_sse_open_streams`) | `service`, `stream` (`account`, `transfer`), `tenant` | Streams abertos agora. Sobe quando o stream começa e desce quando ele termina por qualquer motivo: fim normal, `end`, token expirado ou revogado, dreno e cliente que desconecta sem avisar |
| `lab.sse.delivery_latency` | histograma, em segundos | `service`, `stream` | Tempo entre o evento acontecer (`occurredAt` do depósito ou o `at` da transição da saga) e o frame ser gravado e descarregado no socket |

O `service` vem de `Otel:ServiceName` e, sem ele, do nome da aplicação. O `tenant` vem do claim do token, e `none` quando falta, já que o número de tenants é pequeno e o rótulo não explode a cardinalidade. Id de conta e de cliente ficam de fora pelo mesmo motivo.

Só os frames ao vivo entram no histograma. O primeiro frame de cada stream é o estado atual, que pode ser de horas atrás, por isso ele sai sem hora do evento e não é medido. No stream de transferência, a latência inclui o intervalo de polling do servidor (250 ms), já que a mudança só é vista na próxima leitura do Postgres. A hora do evento vem do relógio de quem gravou o evento, então, entre máquinas diferentes, a medida também carrega a diferença de relógio.

Para medir de fora, `scripts/load/sse-load.mjs` abre N streams pelo BFF, dispara depósitos e calcula os percentis de entrega. A execução e os números estão em [Carga de SSE](CARGA-SSE.md).

## Prova

| O quê | Onde |
|---|---|
| Notificador, publicação pela projeção, cap, formato do frame | `Lab.Accounts.Tests`, `Lab.BuildingBlocks.Tests` |
| 401, 403, 404, token revogado antes e durante, estado inicial, `Last-Event-ID`, heartbeat, cap com 429, fim por expiração | `AccountStreamTests` |
| Estados da saga até o terminal, `end`, `Last-Event-ID`, 401, 404 de outro tenant, 429 com o limite ocupado por streams abertos numa transferência segurada em `Running`, e a vaga de volta quando um deles fecha | `TransferStreamTests` (precisa do Postgres) |
| Contra os containers: o evento chega depois de um depósito, 401 sem token, 403 para outro cliente, 404 para outro tenant e para conta inexistente, e a transferência termina com `end` | `make smoke` (`clients/typescript/src/smoke.ts`) |
| Parser, reconexão, backoff, parada, hook, fallback, cleanup | `stream.test.ts`, `useStream.test.tsx`, `AccountStream.test.tsx`, `TransferStream.test.tsx` |
| Um depósito feito pela API aparece no console aberto sem recarregar, sem `Authorization` na requisição do navegador, pela origem do BFF; fallback com 429; axe no tema claro e no escuro | `e2e/realtime.spec.ts` |
| O gauge sobe e desce com cada stream, inclusive quando o cliente desconecta, quando a fonte termina com frame final e quando a fonte de frames lança uma exceção; a latência mede do evento ao flush, e frame sem hora do evento não é medido | `StreamMetricsTests` (`Lab.BuildingBlocks.Tests`) |
| Na conta, um stream aberto conta no gauge com `stream=account` e `tenant`, um depósito ao vivo registra uma latência e a desconexão devolve o gauge a zero; na transferência, o stream conta até o `end` e só as transições ao vivo são medidas | `AccountStreamTests`, `TransferStreamTests` (precisa do Postgres) |
| A aba oculta fecha o stream, e a visível abre outro, que volta a entregar eventos | `useStream.test.tsx` |
| O SSE atravessa o BFF sem buffer, com `Last-Event-ID`, cancelamento e heartbeat; evento de saldo por cookie; reconexão depois do fim por expiração de token | `ProxyTests` (`Lab.Bff.IntegrationTests`), seção BFF do `make smoke`, `e2e/refresh.spec.ts` |

## Limites (leia antes de afirmar algo)

- Sem Redis configurado, só existe uma instância, porque o notificador fica na memória do processo. Com Redis, a entrega entre instâncias foi provada no nível do notificador (dois objetos, um Redis), e depois foi exercitada à mão, sem teste automatizado, com duas réplicas reais atrás do gateway, uma delas projetando: os streams abertos na réplica que não projeta receberam todos os depósitos ([GATEWAY.md](GATEWAY.md)). O limite de 5 streams continua contado por réplica, e se o Redis sai do ar o push entre instâncias para e o console cai no polling.
- O sinal sai do read model, que é eventualmente consistente. O evento chega depois que a projeção gravou, a tela relê o razão e o extrato, e o loop de sincronização que já existia cobre o atraso do extrato.
- A revogação no meio do stream é conferida a cada heartbeat (15 s), não na hora.
- Cada stream de transferência consulta o Postgres a cada 250 ms. Isso serve para o laboratório, não para milhares de conexões.
- O navegador limita as conexões HTTP/1.1 por origem (6). Os streams de conta e de transferência estão em portas diferentes, mas várias abas da mesma conta disputam o mesmo limite.
- O fechamento da aba oculta foi provado no hook, com `visibilitychange` simulado no jsdom. Nenhum teste de navegador real esconde a aba.
- O BFF e o proxy do Vite foram exercitados com SSE. O Caddy e o nginx de `clients/web/deploy` foram configurados para não bufferizar (`flush_interval -1`, `proxy_buffering off`), mas só o Caddyfile foi validado, e só na sintaxe. Nenhum CDN foi testado. O servidor manda `Cache-Control: no-store` e `X-Accel-Buffering: no`, e um proxy que acumule a resposta quebra o push sem aviso.
- A métrica de streams abertos e o histograma de entrega existem e têm teste, mas nenhum painel do Grafana nem alerta usa os dois ainda. O teste de carga de SSE rodou numa máquina só, e o número dele não é capacidade ([Carga de SSE](CARGA-SSE.md)).
- O manifesto de k3s e os cabeçalhos de deploy do front não foram alterados nem testados com SSE.
