# O motor de saga do lab contra o Temporal

Aqui você vê, lado a lado, o que o motor de saga escrito no lab já faz, conferido no código, o que um motor de workflow durável como o Temporal acrescentaria e em que ponto valeria a pena trocar. A pergunta "por que não usar o Temporal?" fica respondida sem construir nada.

Versão em inglês: [en/SAGA-VS-TEMPORAL.md](en/SAGA-VS-TEMPORAL.md).

## O que o motor já tem

O motor mora em `src/BuildingBlocks/Lab.Sagas` (cerca de 300 linhas) e `Lab.Sagas.Postgres`, e hoje roda uma saga só, a de transferência (`TransferSaga`: debitar a origem, creditar o destino, avisar os participantes).

| Capacidade | Como o código faz | Prova |
|---|---|---|
| Estado persistido | `SagaOrchestrator` grava a instância depois de cada transição, na tabela `sagas` do Postgres, com versão otimista (`UPDATE ... WHERE version = @expected`) | `PostgresSagaStateStore` |
| Retomada depois de queda | Não existe um caminho separado de recuperação: o `SagaRunnerService` lista as sagas abertas (`ListOpenAsync`) e chama `ResumeAsync`, que continua do último passo gravado | `A_crashed_runner_resumes_without_repeating_finished_steps` (unidade), `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` (integração) |
| Compensação | Uma recusa clara antes do pivô desfaz os passos anteriores em ordem inversa, com retry; se a compensação também se esgota, a saga para em `NeedsAttention` | `Pivot_failure_compensates_earlier_steps_in_reverse`, `Compensation_is_retried_and_parks_the_saga_when_it_keeps_failing` |
| Resultado desconhecido | Quando todas as tentativas de um passo compensável ou do pivô terminam em exceção (timeout, conexão caída), ninguém sabe se o efeito aconteceu. A saga para em `NeedsAttention` com o histórico `{passo}:outcome_unknown` e não compensa nada: um estorno às cegas duplicaria o dinheiro se o crédito tivesse caído, e terminar como compensada perderia o débito | `A_pivot_whose_outcome_stays_unknown_parks_without_undoing_anything_and_a_resume_runs_it_again_with_the_same_key`, `A_first_step_whose_outcome_stays_unknown_parks_as_unsettled_because_it_may_have_landed` (unidade), `A_credit_that_landed_but_never_answered_parks_without_a_refund_and_a_resume_completes_it_without_crediting_twice` (integração) |
| Retomada e compensação manuais | `ResumeParkedAsync` continua do ponto gravado (do cursor, se a saga parou compensando). `CompensateParkedAsync` só aceita uma saga que parou compensando, e aí continua do cursor; numa saga parada num passo de ida ela é recusada, com `saga.past_pivot` depois do pivô e com `saga.outcome_unknown` antes dele. Nenhuma compensação é segura com o resultado desconhecido, porque não desfazer o passo perde o débito que caiu e desfazê-lo devolve um dinheiro que talvez nunca tenha saído, ou paga em dobro um crédito que já chegou. Só repetir o passo com a mesma chave descobre o que aconteceu, por isso quem decide é a retomada. As duas só aceitam saga parada (`saga.not_parked`) e reaproveitam a mesma chave de idempotência por passo | `A_parked_compensation_resumes_from_its_cursor_and_finishes_once`, `A_saga_parked_past_its_pivot_resumes_forward_and_refuses_a_compensation`, `A_saga_parked_with_an_unknown_outcome_refuses_a_forced_compensation_and_stays_parked_until_a_resume_settles_it`, `Only_a_parked_saga_can_be_resumed_or_compensated_by_hand` (unidade), `A_forced_compensation_is_refused_while_a_credit_outcome_is_unknown_and_a_resume_settles_it_without_paying_twice` (integração) |
| Fila de atenção | Toda transferência parada vira um item com passo, motivo, valor em risco em unidades mínimas, dono e prazo (4 h com dinheiro em risco, 24 h sem), no molde da fila do razão. A equipe assume, retoma ou compensa por `/ops/transfers`, com `Idempotency-Key`, escopo de tenant e trilha de auditoria, e retomar ou compensar exige motivo. Repetir uma chave devolve a primeira resposta, a atribuição inclusive, então o retry atrasado de uma atribuição antiga não tira o item de quem é dono agora; o item fecha sozinho quando a transferência termina | `A_transfer_whose_credits_are_refused_for_good_parks_with_its_exact_amount_and_a_resume_finishes_it_exactly_once`, `Only_staff_of_the_transfer_tenant_see_or_release_it_and_the_audit_trail_names_who_acted`, `An_assignment_is_recorded_and_a_retry_of_an_old_one_replays_its_answer_without_taking_the_item_back` |
| Dinheiro em trânsito | `GET /ops/transfers/in-transit` soma os débitos que não chegaram ao destino nem voltaram, por moeda e por faixa de idade, e os medidores `lab_saga_parked` e `lab_saga_unsettled_oldest_age_seconds` alimentam dois alertas que ficam acesos enquanto houver dinheiro parado | `Money_in_transit_counts_debits_that_have_neither_landed_nor_come_back_per_currency_and_age`, `A_debit_that_landed_but_never_answered_counts_as_money_in_transit_and_a_resume_completes_the_transfer_once`, `infra/observability/tests/alerts_test.yml` |
| Tipos de passo | `SagaDefinition.Create` recusa uma definição fora da ordem compensável, pivô, retentável; um passo retentável que falha nunca desfaz a saga | `Definition_enforces_compensable_pivot_retryable_order`, `Retryable_failure_after_the_pivot_never_undoes_the_saga` |
| Idempotência por passo | `SagaStepContext.IdempotencyKey` é `{SagaId}:{StepName}`, igual em todo retry e toda retomada, e o Accounts não repete o efeito | `An_unreachable_accounts_service_is_retried_and_the_debit_still_happens_once` |
| Retry com espera | `SagaRetryPolicy.Exponential`, 5 tentativas a partir de 100 ms por padrão (`Transfers:RetryAttempts`) | `Retryable_step_recovers_after_transient_failures` |
| Dois executores sem corromper | Cada gravação confere a versão; o perdedor recebe `SagaConcurrencyException` e desiste | `SagaRunnerService` |
| Visibilidade | Histórico com horário de cada passo (`Timeline`), `GET /transfers/{id}`, SSE em `/transfers/{id}/stream`, spans por passo e métricas de passo e de fim de saga | `TransferStreamTests`, `The_credit_names_the_source_as_counterparty_and_every_step_is_timestamped_in_order` |
| Teto por tenant | `CountOpenAsync` conta as sagas abertas de um tenant, e acima do teto o `POST /transfers` responde 503 | `Past_the_cap_on_open_transfers_a_new_one_is_refused_with_503_and_a_repeated_key_still_returns_the_original` |

## O que o motor não tem

- Timeout. O motor não tem prazo próprio por passo nem por saga: um passo só termina quando a chamada volta ou lança exceção, e o limite vem do cliente HTTP. Uma saga que espera para sempre não é detectada pelo motor.
- Timer durável. A espera entre tentativas é um `Task.Delay` em memória. Se o processo cai no meio da espera, a retomada repete o passo com a contagem de tentativas zerada, ou seja, o retry não sobrevive à queda, só o passo. E não há como dizer "espere três dias e então continue", que é o que um prazo de liquidação pediria.
- Sinal externo. A saga não pausa esperando um evento de fora, como a confirmação de um banco; ela só chama e espera a resposta.
- Versionamento de workflow. A instância guarda o índice do próximo passo (`NextStep`) e o contexto em JSON. Mudar a ordem dos passos ou o formato de `TransferContext` com sagas em andamento faz essas sagas continuarem num passo errado ou falharem ao ler o contexto, e nada no motor impede isso.
- Ferramenta de operação completa. Uma saga parada já tem dono, prazo e os botões de retomar e compensar, mas não existe "pular um passo", não há busca entre sagas de outros tipos nem tela para ver o histórico de todas. A fila é da transferência, e uma segunda saga precisaria da sua.

Vale lembrar que o lab já resolve um timer durável em outro lugar: a expiração de uma reserva de saldo no razão é uma linha numa agenda no Postgres, lida por um worker com `FOR UPDATE SKIP LOCKED` ([LEDGER.md](LEDGER.md)). O padrão existe, só não está no motor de saga.

## O que o Temporal traria

- Timers duráveis. `workflow.Sleep` de minutos ou meses sobrevive a qualquer queda, porque o timer mora no servidor do Temporal e não no processo.
- Timeouts de primeira classe, por atividade (do agendamento ao início, do início ao fim, batimento) e por workflow, com o retry da atividade guardado no servidor, então a contagem de tentativas sobrevive à queda.
- Sinais e consultas, para pausar o workflow até um evento de fora e perguntar o estado dele sem ler o banco.
- Versionamento de workflow (`GetVersion` e o versionamento por build do worker), que permite mudar o código com execuções em andamento sem quebrá-las.
- Visibilidade: o histórico completo de eventos de cada execução, busca por atributos, uma interface web e reset de uma execução para um ponto anterior.

O preço também é real. O Temporal é um cluster a mais para operar (o servidor e o banco dele), ou um serviço pago, o código do workflow precisa ser determinístico, já que é reexecutado a partir do histórico, e a lógica da saga passa a depender do SDK. Além disso, ele não substitui nada do que protege o dinheiro: a idempotência no Accounts, a revisão esperada e o razão que soma zero continuam necessários, porque o Temporal também entrega uma atividade pelo menos uma vez.

## Quando trocar

O motor próprio basta enquanto as sagas forem poucas, curtas (segundos) e sem espera longa, que é o caso da transferência. A troca passa a compensar quando aparecer pelo menos um destes sinais:

1. Um fluxo que espera horas ou dias, como liquidação, chargeback ou onboarding com análise manual, e precisaria de timer durável.
2. Um fluxo que espera um evento de fora no meio do caminho, como o webhook do banco confirmando um payout.
3. Mudanças frequentes na definição das sagas com execuções em andamento, que pediriam versionamento.
4. Mais de uns poucos tipos de saga, quando a falta de busca, tela e ferramenta de operação começa a custar horas de plantão.

## O buraco que a fila de atenção fechou

Até esta mudança, a documentação dizia que uma transferência com resultado desconhecido "para em `NeedsAttention`", mas o motor não fazia isso. Um pivô que esgotava as tentativas em exceção estornava a origem, e um débito na mesma situação terminava como `Compensated` sem estorno nenhum. No primeiro caso o dinheiro podia sair em dobro, se o crédito tivesse caído e só a resposta se perdido; no segundo, sumia. Agora as duas situações param a saga sem desfazer nada, e o item da fila mostra o valor exato. Quem retoma repete o passo com a mesma chave, e o Accounts devolve o resultado gravado em vez de aplicar de novo. Forçar a compensação nesse ponto é recusado com `saga.outcome_unknown`: na primeira versão da fila ela era aceita, e um débito sem resposta terminava `Compensated` sem estorno enquanto um crédito que tinha caído ganhava um estorno por cima, de novo os dois buracos de antes. Agora só a retomada sai desse estado, e é o resultado real do passo que decide se a transferência termina ou compensa.

Antes disso, dá para fechar as lacunas mais baratas dentro do próprio motor: um prazo por passo, a espera entre tentativas gravada numa agenda no Postgres, como a das reservas, e um número de versão da definição gravado em cada instância.
