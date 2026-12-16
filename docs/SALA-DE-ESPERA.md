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

A chave do HMAC vem de `Transfers:WaitingRoom:SigningKey` quando ela existe, com pelo menos 32 bytes. Sem ela, a chave é derivada de `Auth:SigningKey` com um rótulo fixo, por isso não há segredo novo para distribuir. Sem nenhuma das duas, por exemplo num `dotnet run` sem chave nenhuma, a chave é aleatória e vive o mesmo tempo que o processo e a sua fila. Por isso a fila no Redis exige uma das duas chaves e o serviço nem sobe sem ela: com uma chave aleatória por réplica, o token emitido numa réplica seria recusado em todas as outras.

## Justiça entre tenants

A fila usa enfileiramento justo ponderado. Cada bilhete recebe um tempo virtual de término igual ao maior entre o relógio virtual da fila e o último término do próprio tenant, somado a um custo inversamente proporcional ao peso do tenant. A fila sai em ordem desse tempo. Na prática, um tenant que manda uma rajada fica atrás de si mesmo, e um tenant que chega depois entra perto da frente. O peso reaproveita a cota de escrita por tenant (`TenantQuota.RuleFor`, ou o `WriteQuota` do catálogo, ou o padrão de 3.000), então um tenant com o dobro da cota recebe o dobro de cada lote.

Uma consequência que vale dizer: a posição pode aumentar. Se um tenant novo chega com um bilhete só, ele passa na frente de quem está atrás na rajada de outro tenant, e é exatamente isso que impede a rajada de matar os outros de fome.

## Liberação em lotes

O `WaitingRoomReleaser` roda a cada `ReleaseIntervalMs` (1 s por padrão) e libera no máximo `BatchSize` bilhetes (50), na ordem justa. Antes, ele calcula quanto cabe: o teto global menos as sagas em andamento menos as vagas já prometidas a bilhetes liberados e ainda não usados, e o mesmo por tenant. Um tenant sem vaga própria é pulado e mantém o lugar, sem travar quem vem atrás.

Um bilhete liberado reserva a vaga por `SubmitWindowSeconds` (60 s). Se ninguém usar, a vaga volta. Um bilhete que ninguém consulta por `IdleSeconds` (30 s) sai da fila, e todo bilhete vence em `MaxWaitSeconds` (30 min). A fila aceita até `MaxQueued` bilhetes (5.000). Acima disso, volta o 503 `service_saturated` de antes.

A conta das vagas reservadas acontece dentro da própria liberação. O liberador mede no Postgres quanto cabe contando só as sagas em andamento, e a fila desconta as vagas já prometidas no mesmo passo em que libera. Na fila em memória esse passo é o lock do processo; na fila no Redis é o script Lua, que o Redis executa sozinho. Assim cada réplica pode rodar o próprio liberador, e dois liberadores ao mesmo tempo nunca entregam a mesma vaga livre duas vezes. A única folga é a janela curta entre a leitura do Postgres e o script, descrita em "O que ainda não foi provado".

Enquanto houver alguém esperando, quem chega sem token entra na fila mesmo que exista vaga, porque passar na frente de quem espera seria furar a fila. As vagas reservadas contam como ocupadas na admissão, por isso a liberação nunca passa do teto.

## Idempotência

A fila não substitui a `Idempotency-Key`, que continua obrigatória no `POST` com token (sem ela, 400). O bilhete fica preso ao id da transferência, que sai do tenant, do cliente e da chave com que o bilhete foi emitido ([MULTITENANCY.md](MULTITENANCY.md)). Por isso o token liberado admite só aquela transferência, e repetir o mesmo `POST` com o mesmo token devolve a transferência original, sem nova saga. Uma chave já aceita nunca entra na fila.

## Uma fila no processo ou uma fila no Redis

A fila tem duas implementações atrás da mesma interface (`IWaitingRoom`), e o portão e o liberador não sabem qual delas está rodando. A escolha é só de configuração: sem `Transfers:WaitingRoom:Redis`, a fila mora na memória do processo (`WaitingRoom`); com ela, mora no Redis (`RedisWaitingRoom`) e todas as réplicas de Transfers enxergam a mesma fila.

A fila em memória continua sendo o padrão, porque Transfers roda com uma réplica no Compose e na demo da VPS. Com uma réplica ela é exata, e cada consulta de posição não paga uma ida ao Redis justo no pico. Com mais de uma réplica ela deixa de servir, já que um cliente que consulta outra réplica recebe 410.

### Como a fila fica no Redis

Cada tenant tem um sorted set com os seus bilhetes em espera, pontuados pelo tempo virtual de término do enfileiramento justo, e um sorted set global com os mesmos membros dá a posição com um `ZRANK`. O membro é o número de chegada com zeros à esquerda seguido do id do bilhete, de modo que dois bilhetes com o mesmo término saem na ordem de chegada, igual à fila em memória. Os dados do bilhete (tenant, cliente, transferência, estado, validade, última consulta) ficam num hash, e o relógio virtual, o último término de cada tenant e as liberações do último minuto ficam em chaves próprias.

Cada operação é um script Lua: entrar na fila, consultar, achar o bilhete de uma transferência, reivindicar o bilhete liberado, contar as vagas reservadas, listar os tenants que esperam e liberar. O Redis executa um script de cada vez, por isso uma entrada numa réplica nunca se intercala com uma liberação na outra, e a fila tem uma ordem global só. A liberação faz o enfileiramento justo dentro do script: pega a cabeça de cada tenant que ainda tem vaga, escolhe a de menor término, avança aquele tenant e repete até acabar o orçamento.

O relógio vem de quem chama (o `TimeProvider` do serviço), e não do Redis. Assim as duas filas vencem bilhetes pelas mesmas regras e os testes conseguem avançar o tempo. O custo é que réplicas com relógios muito diferentes discordariam sobre quando um bilhete venceu, o que não foi testado. Todas as chaves ficam sob a mesma hash tag (`{lab:transfers:waiting-room}` por padrão), então os scripts também rodam num Redis Cluster, embora isso não tenha sido testado.

O token não mudou. Ele continua sendo verificado sem estado, e o bilhete que ele aponta agora mora no Redis. Nada do token vai para o Redis: só o id do bilhete, que sozinho não vale nada sem a assinatura.

### Quando o Redis cai

A fila não guarda dinheiro nem a verdade da capacidade. A capacidade continua vindo do Postgres (sagas em andamento), e a garantia de efeito único vem do id da saga. Por isso a falha é aberta para o teto que já existia: se o Redis não responde em 1 s, o portão volta a decidir só pelo teto do Postgres, com o 503 `service_saturated` acima dele, e um disjuntor evita bater no Redis pelos 5 s seguintes. É o comportamento de antes da sala de espera e nunca é mais fraco que ele. A consulta de posição responde 503 `service_saturated` enquanto o Redis estiver fora, e o liberador só registra o aviso e tenta de novo.

Perder a fila custa só as posições, nunca uma transferência. O token continua com assinatura válida, o bilhete não existe mais, e o cliente recebe 410 e volta para a fila. O mesmo vale para a fila em memória quando o processo reinicia. No Compose o Redis roda com `allkeys-lru` e 128 MB, por isso, sob pressão de memória, ele pode despejar só uma parte das chaves da fila, o que é pior do que perder tudo. Um bilhete cujo hash sumiu ficaria preso nos sorted sets, e a primeira versão da liberação girava nele para sempre, travando o Redis inteiro com um script que nem o `SCRIPT KILL` interrompe. Agora a liberação tira da frente de cada tenant qualquer membro que não seja um bilhete vivo em espera, devolve ao conjunto de tenants e ao sorted set do tenant os primeiros 100 bilhetes da fila global, e um bilhete em espera que perdeu o lugar na fila global conta como vencido. Mesmo assim, o certo para a fila compartilhada é um Redis que não despeje essas chaves, como `noeviction` ou `volatile-lru`, já que nenhuma chave da fila tem TTL.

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
| `Transfers:WaitingRoom:Redis` | vazia: fila na memória | vazia (`TRANSFERS_WAITING_ROOM_REDIS`) |
| `Transfers:WaitingRoom:RedisPrefix` | `lab:transfers:waiting-room` | |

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
| Duas réplicas, cada uma com a própria conexão, entrando ao mesmo tempo no Redis formam uma ordem global só, que as duas enxergam igual, e a liberação alternada entre elas segue essa ordem | `RedisWaitingRoomTests.Joins_racing_on_two_replicas_land_in_one_global_order_that_both_replicas_see_the_same_way` |
| Justiça entre tenants que entram por réplicas diferentes, com peso | `Two_tenants_bursting_through_different_replicas_are_released_alternately_and_each_in_its_own_arrival_order`, `A_tenant_with_twice_the_weight_gets_twice_the_share_even_when_the_tenants_join_on_different_replicas` |
| Liberadores rodando ao mesmo tempo nas duas réplicas nunca passam das vagas livres nem liberam o mesmo bilhete duas vezes | `Releasers_running_at_once_on_both_replicas_never_hand_out_more_than_the_free_slots` |
| Token emitido numa réplica vale na outra e não pode ser reaproveitado para outra transferência, outro cliente ou outro tenant; vencido, 410 | `A_token_issued_on_one_replica_is_honoured_on_the_other_and_cannot_be_replayed_for_anything_else` |
| Bilhete ocioso e liberação não usada vencem para as duas réplicas, e a vaga volta | `Idle_tickets_and_unused_releases_expire_for_both_replicas_and_the_slot_returns` |
| O Redis não guarda o token | `What_redis_holds_carries_no_token_and_lives_under_one_hash_tag` |
| Chaves despejadas não travam a liberação: um bilhete sem hash sai da frente, e o conjunto de tenants e o sorted set de um tenant que sumiram são refeitos a partir da fila global | `Keys_lost_to_eviction_never_hang_the_release_and_the_line_heals_around_them` |
| O bilhete de uma transferência pertence ao tenant e ao cliente que entraram com ela, mesmo que outro chamador mande o mesmo id | `The_ticket_held_for_a_transfer_belongs_to_its_tenant_and_customer_even_when_another_caller_sends_the_same_id` |
| Dois hosts de Transfers no mesmo Postgres e no mesmo Redis: fila entrada por um e consultada pelo outro, posições compartilhadas, envio pelo primeiro e repetição pelo segundo, uma saga só e saldo exato | `TransferWaitingRoomTests.Two_replicas_on_one_redis_share_the_line_so_a_token_from_one_is_polled_and_used_on_the_other` |
| Com o Redis fora, a admissão volta ao teto do Postgres e nunca deixa entrar mais; a fila no Redis exige chave de token compartilhada; a fila em memória desconta as próprias reservas | `SharedWaitingRoomTests` |
| Console: posição em região viva, reenvio com a mesma chave e o token, sair da fila, token vencido, inglês | `WaitingRoom.test.tsx` (Vitest), `e2e/waiting-room.spec.ts` (Playwright, com a fila simulada na rota e o resto da pilha real) |
| O contrato publica a rota e o smoke do client tipado a chama | `contracts/openapi/transfers.json`, `clients/typescript/src/smoke.ts` (`getWaitingRoomTicket` com token falso responde 403) |

## O que ainda não foi provado

- Nenhum teste de carga passou pela fila. A estimativa de espera vem da taxa de liberação do último minuto e não foi comparada com esperas reais.
- O custo por consulta cresce com o tamanho da fila (a posição é recalculada percorrendo a fila quando ela muda). Com o teto de 5.000 bilhetes isso não foi medido.
- A fila no Redis foi provada com duas instâncias no mesmo processo de teste, cada uma com a sua conexão, e com dois hosts de Transfers, contra um Redis só. Não rodou com réplicas em máquinas diferentes, com relógios divergentes, com Redis Cluster nem com failover do Redis.
- Nenhuma medida compara a latência da consulta de posição no Redis com a da fila em memória, e o custo do script de liberação com milhares de bilhetes e muitos tenants não foi medido.
- A queda do Redis foi provada com um endereço que recusa conexão. Um Redis lento, que responde perto do limite de 1 s, não foi testado.
- O caminho direto, sem fila, continua com a corrida que já existia: duas réplicas podem ler o mesmo número de sagas em andamento e admitir juntas acima do teto por pouco.
- A liberação também tem uma janela curta, que já existia com uma réplica só. O liberador lê o Postgres antes de rodar o script, e um bilhete reivindicado nesse meio tempo sai das vagas reservadas antes de a saga dele aparecer no Postgres, de modo que por um instante ele não é contado em lugar nenhum. O lote pode então passar do teto por até o número de reivindicações em voo. O teste com liberadores simultâneos usa um número fixo de vagas livres e não cobre essa janela.
- A recuperação de chaves despejadas foi provada apagando chaves à mão. Um despejo real sob pressão de memória não foi reproduzido, e um bilhete órfão que esteja além dos 100 primeiros da fila só é limpo quando chega à frente.
- O teste de ponta a ponta do console simula as respostas da fila na rota do navegador; a fila real é provada pelo teste de integração do serviço, não pelo navegador.
- A sala de espera cobre só `POST /transfers`. As outras escritas continuam com o 503 e o 429 de antes.
