# Sala de espera de transferências

Com esta página você entende o que acontece com uma transferência que chega quando o serviço já está no limite, num dia de pagamento ou numa Black Friday: em vez de um 503 seco, o cliente recebe um lugar numa fila justa entre tenants, acompanha a posição e envia a transferência quando chega a vez, sem risco de o dinheiro sair duas vezes. No fim estão os testes que provam cada parte e o que ainda ficou sem prova.

Versão em inglês: [en/WAITING-ROOM.md](en/WAITING-ROOM.md).

## De onde parte

A admissão de transferências ([LIMITES-E-DEGRADACAO.md](LIMITES-E-DEGRADACAO.md)) conta as sagas em andamento no Postgres e recusa uma transferência nova quando o total passa de `MaxInFlight` ou o tenant passa de `MaxInFlightPerTenant`. Essa recusa protege o executor, mas deixa a ordem por conta da sorte: quem tenta de novo no segundo certo entra, e quem tentou primeiro pode ficar de fora. A sala de espera mantém o mesmo teto e muda só o que acontece acima dele.

## Como funciona para quem chama

1. O `POST /transfers` chega com o serviço cheio, ou com gente já esperando. A resposta é **503** com título `transfer_queued`, `Retry-After` e, no corpo, `queueToken`, `position`, `queued`, `estimatedWaitSeconds` e `expiresAt`. Nada foi gravado.
2. O cliente consulta `GET /transfers/waiting-room` com o cabeçalho `Queue-Token`, no intervalo de `pollAfterSeconds`. A resposta diz `state` (`waiting`, `released` ou `admitted`), a posição, o total na fila e a espera estimada. Quando o estado vira `released`, vem também `submitBefore`.
3. Liberado, o cliente repete o mesmo `POST /transfers`, com a mesma `Idempotency-Key` e o cabeçalho `Queue-Token`, antes de `submitBefore`. A resposta é o 202 de sempre.

Um cliente antigo, que não conhece a fila, continua correto: ele vê um 503 com `Retry-After` e repete com a mesma chave. Como o lugar fica preso ao tenant, ao cliente e à chave, a repetição sem token devolve o mesmo bilhete e a mesma posição, e depois da liberação entra sem precisar do token.

## O token

O token é o id do bilhete e a validade, seguidos de um HMAC-SHA256 sobre esses dois campos, o tenant e o cliente (`QueueTokens`). O tenant e o cliente entram só na assinatura, não no token, de modo que ele não revela de quem é e não vale para mais ninguém. O formato não faz parte do contrato, então o cliente trata o token como texto opaco.

| Tentativa | Resposta |
|---|---|
| Token inventado, alterado ou com a validade empurrada | 403 `queue_token_invalid` |
| Token de outro cliente ou de outro tenant | 403 `queue_token_invalid` |
| Token liberado usado com outra `Idempotency-Key` | 403 `queue_token_invalid` |
| Token vencido, ou bilhete que saiu da fila | 410 `queue_token_expired` |
| Token ainda na fila mandado no `POST` | 503 `transfer_queued` com a posição atual, nada começa |

A chave do HMAC vem de `Transfers:WaitingRoom:SigningKey` quando ela existe, com pelo menos 32 bytes. Sem ela, a chave é derivada de `Auth:SigningKey` com um rótulo fixo, por isso não há segredo novo para distribuir. Sem nenhuma das duas, por exemplo num `dotnet run` sem autenticação, a chave é aleatória e vive o mesmo tempo que o processo e a sua fila.

## Justiça entre tenants

A fila usa enfileiramento justo ponderado. Cada bilhete recebe um tempo virtual de término igual ao maior entre o relógio virtual da fila e o último término do próprio tenant, somado a um custo inversamente proporcional ao peso do tenant. A fila sai em ordem desse tempo. Na prática, um tenant que manda uma rajada fica atrás de si mesmo, e um tenant que chega depois entra perto da frente. O peso reaproveita a cota de escrita por tenant (`TenantQuota.RuleFor`, ou o `WriteQuota` do catálogo, ou o padrão de 3.000), então um tenant com o dobro da cota recebe o dobro de cada lote.

Uma consequência que vale dizer: a posição pode aumentar. Se um tenant novo chega com um bilhete só, ele passa na frente de quem está atrás na rajada de outro tenant, e é exatamente isso que impede a rajada de matar os outros de fome.

## Liberação em lotes

O `WaitingRoomReleaser` roda a cada `ReleaseIntervalMs` (1 s por padrão) e libera no máximo `BatchSize` bilhetes (50), na ordem justa. Antes, ele calcula quanto cabe: o teto global menos as sagas em andamento menos as vagas já prometidas a bilhetes liberados e ainda não usados, e o mesmo por tenant. Um tenant sem vaga própria é pulado e mantém o lugar, sem travar quem vem atrás.

Um bilhete liberado reserva a vaga por `SubmitWindowSeconds` (60 s). Se ninguém usar, a vaga volta. Um bilhete que ninguém consulta por `IdleSeconds` (30 s) sai da fila, e todo bilhete vence em `MaxWaitSeconds` (30 min). A fila aceita até `MaxQueued` bilhetes (5.000). Acima disso, volta o 503 `service_saturated` de antes.

Enquanto houver alguém esperando, quem chega sem token entra na fila mesmo que exista vaga, porque passar na frente de quem espera seria furar a fila. As vagas reservadas contam como ocupadas na admissão, por isso a liberação nunca passa do teto.

## Idempotência

A fila não substitui a `Idempotency-Key`, que continua obrigatória no `POST` com token (sem ela, 400). O bilhete fica preso ao id da transferência, que sai do tenant, do cliente e da chave com que o bilhete foi emitido ([MULTITENANCY.md](MULTITENANCY.md)). Por isso o token liberado admite só aquela transferência, e repetir o mesmo `POST` com o mesmo token devolve a transferência original, sem nova saga. Uma chave já aceita nunca entra na fila.

## Estado no processo, e não no Redis

A fila mora na memória do processo de Transfers (`WaitingRoom`). A decisão foi consciente:

- Transfers roda com uma réplica em todo lugar onde o lab sobe (Compose e a demo da VPS). Com uma réplica, a fila no processo é exata, e cada consulta de posição não paga uma ida ao Redis justo no pico.
- A fila não guarda dinheiro nem a verdade da capacidade. A capacidade continua vindo do Postgres (sagas em andamento), e a garantia de efeito único vem do id da saga. Se o processo reiniciar, perdem-se só as posições: o token continua com assinatura válida, o bilhete não existe mais, e o cliente recebe 410 e volta para a fila. Nenhuma transferência some ou se repete.
- O token já é verificável sem estado, com uma chave que todas as réplicas derivam igual. Levar a fila para o Redis muda só o armazenamento.

Com mais de uma réplica, a fila no processo deixa de servir: um cliente que consulta outra réplica recebe 410. O passo seguinte é a fila no Redis, com um script Lua por operação. Nesse caso a falha teria de ser aberta para o teto que já existe: com o Redis fora, a admissão volta a ser só o teto do Postgres e o 503 `service_saturated`, que é o comportamento anterior e nunca é mais fraco que ele. É o mesmo raciocínio da cota por tenant, que falha aberta porque o teto de sagas e o limite por chamador continuam valendo.

## Console

Quando o `POST` responde `transfer_queued`, a tela de revisão da transferência mostra o painel "Você está na fila" (`data-testid="transfer-queue"`) com a posição e a espera numa região `aria-live="polite"`, e desabilita o botão de confirmar. O console consulta a fila no intervalo que o servidor pede e, quando é liberado, reenvia sozinho com a mesma chave e o `Queue-Token`. O botão "Sair da fila" para a consulta e avisa que nada foi enviado; o servidor tira o bilhete depois de `IdleSeconds` sem consulta. Um token vencido ou recusado limpa o painel e explica como voltar para a fila. O texto existe em português e em inglês.

O BFF repassa o cabeçalho `Queue-Token` para os serviços (`ProxyRules.ForwardedRequestHeaders`).

## Configuração

| Chave | Padrão | Compose |
|---|---|---|
| `Transfers:WaitingRoom:Enabled` | `false` | `true` (`TRANSFERS_WAITING_ROOM_ENABLED`) |
| `Transfers:WaitingRoom:BatchSize` | 50 | 50 (`TRANSFERS_WAITING_ROOM_BATCH`) |
| `Transfers:WaitingRoom:ReleaseIntervalMs` | 1000 | |
| `Transfers:WaitingRoom:SubmitWindowSeconds` | 60 | |
| `Transfers:WaitingRoom:MaxWaitSeconds` | 1800 | |
| `Transfers:WaitingRoom:IdleSeconds` | 30 | |
| `Transfers:WaitingRoom:MaxQueued` | 5000 | |
| `Transfers:WaitingRoom:PollSeconds` | 2 | |
| `Transfers:WaitingRoom:SigningKey` | derivada de `Auth:SigningKey` | |

Desligada, a admissão volta ao 503 `service_saturated` de antes. A demo da VPS não liga a sala de espera.

## O que prova cada parte

| Comportamento | Teste |
|---|---|
| Rajada de um tenant não mata o outro de fome; dois tenants em rajada saem alternados, cada um na própria ordem de chegada | `WaitingRoomTests.A_burst_from_one_tenant_does_not_starve_a_tenant_that_arrives_later`, `Two_tenants_bursting_together_are_released_alternately_and_each_in_its_own_arrival_order` |
| Peso pela cota de escrita; tenant no próprio teto não trava os outros | `A_tenant_with_twice_the_write_quota_gets_twice_the_share_of_each_batch`, `A_tenant_at_its_own_cap_keeps_its_place_and_does_not_block_the_tenants_behind_it` |
| Lote nunca passa do teto, contando as vagas reservadas | `Released_slots_count_as_taken_so_the_release_never_goes_past_the_cap` |
| Token falsificado, adulterado, de outro cliente, de outro tenant, de outra chave ou vencido é recusado | `A_token_reads_back_only_for_the_same_tenant_and_customer_and_only_before_it_expires`, `A_token_whose_expiry_was_pushed_forward_no_longer_matches_its_signature`, `Garbage_is_an_invalid_token_and_never_throws`, `A_released_token_admits_only_its_own_transfer_for_its_own_customer_and_tenant`, `An_expired_token_is_refused_with_410_and_the_status_endpoint_agrees` |
| Ninguém fura a fila, com ou sem token | `A_waiting_token_cannot_skip_the_line_and_a_newcomer_cannot_pass_the_people_waiting` |
| Bilhete ocioso sai e vaga não usada volta | `A_ticket_nobody_polls_leaves_the_line_and_a_released_slot_nobody_uses_returns` |
| De ponta a ponta contra o Postgres real: fila, posição, 400 sem chave, 403 com outra chave, liberação quando a primeira saga termina, uma saga só e saldo exato | `TransferWaitingRoomTests.At_capacity_a_transfer_waits_in_line_cannot_skip_it_and_once_released_starts_exactly_once` |
| Console: posição em região viva, reenvio com a mesma chave e o token, sair da fila, token vencido, inglês | `WaitingRoom.test.tsx` (Vitest), `e2e/waiting-room.spec.ts` (Playwright, com a fila simulada na rota e o resto da pilha real) |
| O contrato publica a rota e o smoke do client tipado a chama | `contracts/openapi/transfers.json`, `clients/typescript/src/smoke.ts` (`getWaitingRoomTicket` com token falso responde 403) |

## O que ainda não foi provado

- Nenhum teste de carga passou pela fila. A estimativa de espera vem da taxa de liberação do último minuto e não foi comparada com esperas reais.
- O custo por consulta cresce com o tamanho da fila (a posição é recalculada percorrendo a fila quando ela muda). Com o teto de 5.000 bilhetes isso não foi medido.
- Mais de uma réplica de Transfers não funciona com esta fila, como explicado acima. A versão no Redis é só desenho.
- O teste de ponta a ponta do console simula as respostas da fila na rota do navegador; a fila real é provada pelo teste de integração do serviço, não pelo navegador.
- A sala de espera cobre só `POST /transfers`. As outras escritas continuam com o 503 e o 429 de antes.
