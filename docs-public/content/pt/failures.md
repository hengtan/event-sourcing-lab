---
title: Falhas
lead: Os jeitos de quebrar que o lab testa, uma linha por modo de falha, com o que o sistema faz em resposta e o teste que prova, agrupados por módulo.
sources:
  - docs/FALHAS.md
  - docs/en/FAILURES.md
links:
  - Requisitos | requirements
  - Escopo e limites | step:9
---
Use esta página para conferir uma afirmação depressa. Cada linha diz uma falha, o que o sistema faz com ela e o teste que prova, com arquivo e método, para você abrir o teste e rodar por conta própria. As linhas estão agrupadas por módulo e foram escolhidas por modo de falha, não por quantidade de testes, por isso um módulo com centenas de testes ganha só algumas linhas, uma para cada jeito de quebrar.

## Como esta página continua certa {#stays-true}

Todo teste citado aqui rodou e passou na execução de referência, a execução 49742338893 do CI em 16 de dezembro de 2026, e nenhum deles está entre os testes que se pulam no runner. A tabela também não envelhece em silêncio: `docs-public/tests/evidence.test.mjs` lê a página nos dois idiomas e nas duas edições e falha quando um arquivo ou método citado deixa de existir, quando o método deixa de ser um teste, porque perdeu o `[Fact]` ou o `[Theory]` ou ganhou um `Skip`, ou quando as listas de testes deixam de bater. Ou seja, renomear ou apagar um teste sem corrigir esta página deixa a checagem dos docs vermelha.

## Contas {#accounts}

| Falha | Resposta | Teste |
|---|---|---|
| O cliente repete um depósito com a mesma `Idempotency-Key` | A resposta original volta e o dinheiro se move uma vez só | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect` |
| A mesma chave volta com outro corpo | 422, e o saldo e o stream ficam como estavam | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Reusing_an_idempotency_key_with_another_payload_is_422` |
| A repetição chega enquanto a primeira tentativa ainda roda | 409 com `Retry-After`, e a segunda tentativa não abre nada | `tests/Integration/Lab.Accounts.IntegrationTests/IdempotencyInProgressTests.cs` `A_key_still_in_progress_answers_409_with_retry_after` |
| O processo cai depois do append e antes de responder | A repetição encontra o que a primeira tentativa gravou e aplica uma vez só | `tests/Integration/Lab.Accounts.IntegrationTests/CrashedIdempotencyRealInfraTests.cs` `Keyed_writes_retried_after_a_crash_and_the_30_second_reservation_apply_once` |
| Dois saques disputam a mesma conta no EventStoreDB | A revisão esperada deixa um vencer por vez, e o saldo nunca fica negativo | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsPersistenceTests.cs` `Concurrent_withdrawals_over_the_real_event_store_never_overdraw` |
| Um saque pede mais do que o saldo | 422 com um documento de problema | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Overdraft_is_422_with_a_problem_document` |
| Um cliente pede uma conta de outro tenant | 404, idêntico à resposta para uma conta que não existe | `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` `Another_tenants_account_answers_exactly_like_one_that_does_not_exist` |
| O Redis está fora do ar | A leitura do saldo cai para o read model, sem erro | `tests/Integration/Lab.Accounts.IntegrationTests/RedisHotPathTests.cs` `With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local` |
| A projeção para enquanto o cliente espera ler a própria escrita | 409 `projection.behind` com `Retry-After` no limite, e a leitura volta quando a projeção volta | `tests/Integration/Lab.Accounts.IntegrationTests/ReadYourWritesTests.cs` `A_stopped_projection_answers_409_with_retry_after_at_the_bound_and_serves_again_once_it_resumes` |
| O read model se perde | Ele é reconstruído a partir do event store e volta igual ao que era | `tests/Integration/Lab.Accounts.IntegrationTests/RealInfraTests.cs` `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store` |

## Transferências {#transfers}

| Falha | Resposta | Teste |
|---|---|---|
| A conta de origem não tem saldo | O primeiro passo recusa, e não há nada para desfazer | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Insufficient_funds_is_refused_by_the_first_step_so_there_is_nothing_to_undo` |
| O destino não existe | O pivô falha e o débito volta para a origem | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `A_missing_destination_fails_the_pivot_and_the_debit_is_really_refunded` |
| O serviço é derrubado no meio de uma saga | Depois do reinício a transferência termina e a origem é debitada uma vez só | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` |
| O Accounts fica inalcançável durante um passo | O passo é repetido com a mesma chave e o débito acontece uma vez só | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `An_unreachable_accounts_service_is_retried_and_the_debit_still_happens_once` |
| Há mais transferências abertas do que o teto permite | 503 para a nova, e uma chave repetida ainda recebe a transferência original | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Past_the_cap_on_open_transfers_a_new_one_is_refused_with_503_and_a_repeated_key_still_returns_the_original` |
| As notificações caem depois que o dinheiro se moveu | O dinheiro continua onde chegou e a transferência fica marcada para atenção, sem nunca ser revertida | `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` `Notification_outage_never_reverses_a_completed_transfer` |
| Alguém apresenta um token falso da sala de espera | O token é recusado e ninguém fura a fila | `tests/Integration/Lab.Transfers.IntegrationTests/TransferWaitingRoomTests.cs` `A_forged_token_is_refused_and_the_status_endpoint_needs_the_header` |
| Alguém que não é o dono consulta um código de comprovante | 404, e o código não confirma que a transferência existe | `tests/Integration/Lab.Transfers.IntegrationTests/TransferReceiptTests.cs` `Only_the_owner_in_its_tenant_can_look_a_code_up_and_everyone_else_gets_404` |

## Razão {#ledger}

| Falha | Resposta | Teste |
|---|---|---|
| Um lançamento não soma zero | Ele é recusado ao ser montado, então nunca chega ao armazenamento | `tests/Unit/Lab.Ledger.Tests/JournalTests.cs` `An_unbalanced_journal_is_refused` |
| Um lançamento levaria um saldo além de 64 bits | O lançamento inteiro é recusado e nada é gravado | `tests/Unit/Lab.Ledger.Tests/OverflowTests.cs` `A_journal_that_would_overflow_a_wallet_is_refused_and_nothing_is_persisted` |
| O banco dá timeout, duplica e reordena, tudo junto | Nenhum dinheiro some e nada é pago duas vezes | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `With_every_fault_on_no_money_vanishes_and_none_is_paid_twice` |
| O banco dá timeout depois de já ter feito o trabalho | A repetição encontra a transferência no banco e nunca cria uma segunda | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `A_timeout_after_the_bank_did_the_work_never_creates_a_second_transfer` |
| O banco responde algo que não é um resultado definitivo | O dinheiro fica retido e abre um item de operações, nunca sucesso nem recusa | `tests/Unit/Lab.Ledger.Tests/FailClosedTests.cs` `An_answer_that_is_not_a_definite_outcome_keeps_the_money_held_and_opens_an_ops_item` |
| Um webhook chega sem assinatura válida | Ele é recusado e não move dinheiro | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `A_webhook_without_a_valid_signature_is_refused`, `A_forged_settlement_moves_no_money` |
| O banco está fora do ar | O disjuntor abre, o razão para de chamar e se recupera quando o banco volta | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `A_bank_that_is_down_opens_the_breaker_and_the_ledger_stops_calling_it_then_recovers` |
| O banco de um tenant falha | Só o disjuntor desse tenant abre, e o outro continua pagando | `tests/Integration/Lab.Ledger.IntegrationTests/TenantBankTests.cs` `A_failing_bank_for_tenant_uk_opens_only_its_own_breaker_and_tenant_us_keeps_paying_out` |
| Um webhook de liquidação se perde | A conciliação abre um item com dono, que fecha sozinho quando o webhook enfim chega | `tests/Integration/Lab.Ledger.IntegrationTests/ReconciliationApiTests.cs` `A_lost_webhook_is_found_worked_by_a_person_and_heals_when_the_webhook_finally_arrives` |
| Uma captura e um estorno disputam o mesmo pagamento no cartão | Só uma das duas vence, e a outra autorização na mesma conta `hold` fica intacta | `tests/Unit/Lab.Ledger.Tests/CardRaceTests.cs` `Capture_and_reverse_racing_never_touch_another_authorization_on_the_same_hold_account` |
| O processo morre entre reservar a chave e responder | Chave e lançamento são gravados juntos, e a repetição conclui uma vez só | `tests/Integration/Lab.Ledger.IntegrationTests/DurableIdempotencyTests.cs` `A_process_killed_between_the_reservation_and_the_response_leaves_key_and_journal_together_and_the_retry_completes_once` |

## Identidade {#identity}

| Falha | Resposta | Teste |
|---|---|---|
| Um refresh token já gasto é apresentado de novo | A família inteira de tokens é revogada, incluindo o mais novo | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` `Reusing_a_spent_token_over_http_revokes_the_family_counts_the_metric_and_the_newest_token_dies_too` |
| Dois refreshes disputam o mesmo token | Exatamente um vence | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` `Concurrent_refreshes_with_the_same_token_over_http_let_exactly_one_win` |
| O armazenamento de refresh está fora do ar | Um erro de servidor, nunca um refresh aceito | `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` `When_the_refresh_store_is_down_the_answer_is_a_server_error_never_an_acceptance` |
| A lista de revogação não pode ser lida | O token não é aceito | `tests/Integration/Lab.Identity.IntegrationTests/RevocationTests.cs` `When_the_revocation_list_is_unavailable_the_token_is_not_trusted` |
| Alguém entra com e-mail desconhecido ou senha errada | O mesmo status e o mesmo corpo nos dois casos, e ninguém descobre quais e-mails existem | `tests/Integration/Lab.Identity.IntegrationTests/RateLimitTests.cs` `An_unknown_email_and_a_wrong_password_give_the_same_status_and_body` |
| As tentativas de login passam do limite por endereço | 429 com `Retry-After` e um corpo de problema | `tests/Integration/Lab.Identity.IntegrationTests/RateLimitTests.cs` `Login_returns_429_with_retry_after_and_a_problem_body_after_the_limit` |
| Um chamador não confiável manda `X-Forwarded-For` | O cabeçalho é ignorado, e ninguém escapa do limite nem incrimina outro endereço | `tests/Integration/Lab.Identity.IntegrationTests/RateLimitTests.cs` `X_forwarded_for_from_an_untrusted_caller_cannot_dodge_or_frame_another_address` |
| Uma rajada de logins passa do que o hash de senha aguenta | 503 com `Retry-After`, nunca um 500 | `tests/Integration/Lab.Identity.IntegrationTests/HashingGateTests.cs` `A_burst_of_sign_ins_past_the_gate_gets_503_with_retry_after_and_never_a_500` |
| Um token chega assinado com HS256 sobre a chave pública, com `none` ou com a chave compartilhada para um cliente | Todos são recusados | `tests/Integration/Lab.Identity.IntegrationTests/JwksRotationTests.cs` `Hs256_signed_with_the_public_key_none_and_a_shared_key_customer_token_are_all_refused` |
| Falta o pepper das senhas fora de desenvolvimento | O serviço se recusa a subir | `tests/Integration/Lab.Identity.IntegrationTests/PasswordHashingConfigurationTests.cs` `Outside_development_a_missing_pepper_stops_the_service` |

## Checkout {#checkout}

| Falha | Resposta | Teste |
|---|---|---|
| Um item está sem estoque | O pedido é cancelado por evento e nada é cobrado | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Out_of_stock_cancels_the_order_by_event_and_nothing_is_charged` |
| O pagamento é recusado | O pedido é cancelado e a reserva de estoque é compensada | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `A_declined_payment_cancels_the_order_and_the_reservation_is_compensated` |
| Um passo que aceita nova tentativa falha duas vezes | A terceira tentativa dá certo e o pedido pago não é cancelado | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `A_retryable_step_that_fails_twice_succeeds_on_the_third_try_without_cancelling_the_paid_order` |
| O cliente repete o pedido com a mesma chave | Um pedido e uma reserva | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Retrying_the_request_with_the_same_idempotency_key_creates_one_order_and_reserves_once` |
| Dois pedidos disputam a última unidade | Exatamente um conclui | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Two_orders_racing_for_the_last_unit_complete_exactly_one` |
| O evento da nota chega antes do evento do pagamento | O pedido conclui mesmo assim, e o pagamento atrasado não muda nada | `tests/Unit/Lab.Checkout.Tests/OrderSagaOrderingTests.cs` `The_invoice_arriving_before_the_payment_event_still_completes_the_order_and_the_late_payment_event_changes_nothing` |
| Um cliente pede para apagar os dados pessoais | A chave é destruída, e o e-mail fica ilegível no tópico, nas tabelas e na API | `tests/Integration/Lab.Checkout.IntegrationTests/CheckoutChoreographyTests.cs` `Erasing_a_customer_makes_the_email_unreadable_in_the_topic_the_tables_and_the_api` |

## BFF {#bff}

| Falha | Resposta | Teste |
|---|---|---|
| Uma escrita chega sem o cabeçalho de CSRF ou de uma origem não permitida | Ela é recusada antes de chegar a um serviço | `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` `Unsafe_methods_need_the_custom_header_and_an_allowed_origin` |
| O armazenamento de sessões está fora do ar | Toda rota responde 503 e nenhum serviço é chamado | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs` `With_the_session_store_down_every_route_is_503_and_no_upstream_is_ever_called` |
| Trinta requisições chegam com um token prestes a vencer | Acontece exatamente um refresh | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs` `Thirty_concurrent_requests_on_an_expiring_token_cause_exactly_one_refresh` |
| O Identity recusa o refresh | A sessão termina com `session_expired` e o cookie é apagado | `tests/Integration/Lab.Bff.IntegrationTests/SessionFlowTests.cs` `A_rejected_refresh_ends_the_session_with_session_expired_and_clears_the_cookie` |
| Um serviço está lento ou inalcançável | 504 para o lento e 502 para o inalcançável | `tests/Integration/Lab.Bff.IntegrationTests/ProxyTests.cs` `A_slow_upstream_is_a_504_and_an_unreachable_one_is_a_502` |
| Um caminho traz travessia codificada | Ele nunca chega a um serviço | `tests/Integration/Lab.Bff.IntegrationTests/ProxyTests.cs` `Encoded_traversal_in_the_path_never_reaches_an_upstream` |
| Um corpo passa do limite de tamanho | 413 antes de qualquer repasse | `tests/Integration/Lab.Bff.IntegrationTests/ProxyTests.cs` `A_body_over_the_limit_is_413_before_anything_is_forwarded` |

## Plataforma {#platform}

| Falha | Resposta | Teste |
|---|---|---|
| O processo morre depois de gravar a linha e antes de publicar | O outbox gravou a mensagem na mesma transação, e nada se perde | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `Outbox_saves_the_row_and_the_message_in_one_transaction_so_a_crash_before_publishing_loses_nothing` |
| O relay cai entre publicar e marcar a linha | A mensagem é entregue de novo e o inbox transacional aplica o efeito uma vez só | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `A_crash_between_publish_and_mark_redelivers_and_the_transactional_inbox_applies_the_effect_once` |
| Uma mensagem falha em todas as tentativas | Ela vai para o tópico de dead letter e não trava a próxima | `tests/Integration/Lab.Messaging.IntegrationTests/KafkaTests.cs` `A_poison_message_goes_to_the_dead_letter_topic_and_does_not_block_the_next_one` |
| Uma mensagem cai num tópico de dead letter | Ela vira um item de operações que nunca expõe o payload | `tests/Integration/Lab.Ledger.IntegrationTests/OpsInfraTests.cs` `A_message_that_landed_in_a_dead_letter_topic_becomes_an_item_and_never_exposes_its_payload` |
| Consumidores entram, saem e morrem com SIGKILL no meio de um backlog | Cada efeito é aplicado uma vez e na ordem de revisão de cada conta | `tests/Integration/Lab.Messaging.IntegrationTests/KafkaOrderingAndRebalanceTests.cs` `A_backlog_survives_members_joining_leaving_and_being_killed_with_every_effect_applied_once_and_in_revision_order` |
| O event store grava um append mas a resposta se perde | O recarregamento encontra o evento e o comando é gravado uma vez só | `tests/Unit/Lab.BuildingBlocks.Tests/AppendOutcomeUnknownTests.cs` `With_the_keyed_policy_an_append_committed_but_unanswered_is_found_on_reload_and_saved_once` |
| Uma réplica de mentira morre sob carga atrás do gateway | Nenhuma leitura e nenhuma escrita com chave falha | `tests/Integration/Lab.Gateway.IntegrationTests/GatewayTests.cs` `Killing_a_replica_under_load_fails_no_read_and_no_keyed_write` |
| O armazenamento compartilhado do limite de taxa está fora do ar | Uma rota fechada responde 503 com `Retry-After`, e uma rota local cai para o limite por réplica | `tests/Unit/Lab.BuildingBlocks.Tests/DistributedRateLimitTests.cs` `With_the_store_down_a_closed_route_is_a_503_that_did_nothing_while_a_local_write_still_runs`, `With_the_store_down_a_local_route_falls_back_to_the_per_replica_limit` |
| Um agente de IA tenta escrever pelas ferramentas do razão | O leitor recusa, e as ferramentas só emitem GET | `tests/Integration/Lab.AgentTools.IntegrationTests/AgentToolsApiTests.cs` `The_reader_refuses_to_write_even_if_asked`, `The_tools_only_ever_issue_GET_requests_to_the_ledger` |

## O que esta página não cobre {#not-covered}

- Queda do broker e membro zumbi num grupo de consumidores nunca foram ensaiados. A linha de rebalance acima cobre membro que entra, sai de forma limpa ou morre com SIGKILL.
- Os testes do outbox com Debezium e os de roteamento de alertas e do Loki existem, mas se pulam no runner do CI, que não sobe Kafka Connect, Alertmanager nem Loki, por isso ficam fora desta tabela.
- Toda falha de banco nas linhas do Razão é encenada pelo FakeBank, um simulador com falhas programáveis. Nenhuma linha é provada contra um banco real.
- Tudo roda num nó só. Perder uma máquina, um disco ou uma região nunca foi testado.
- O teste de propriedade do razão roda sequências geradas contra um modelo de referência, mas nunca derruba um processo no meio de um comando.
