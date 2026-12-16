---
title: O roteiro de 12 minutos
lead: Um caminho só pela demo ao vivo e pelo código por trás dela, em cinco paradas, em que cada afirmação aponta o teste que a prova ou um número que foi medido.
sources:
  - README.md
  - docs/REQUISITOS.md
  - docs/FALHAS.md
  - docs/SLO.md
  - clients/web/e2e/tour.spec.ts
links:
  - Falhas | failures
  - Requisitos | requirements
  - Escopo e limites | step:9
---
Use esta página quando você tiver doze minutos e quiser ver a plataforma funcionando e, logo depois, conferir que o que viu se apoia em algo que você mesmo pode rodar. Deixe a [demo ao vivo](demo) aberta numa aba e o repositório em outra. Cada parada diz o que fazer no console e depois lista as afirmações que faz, e cada afirmação cita um teste, por arquivo e método, ou um número medido junto com o documento que registra como ele foi medido. Toda parada também termina dizendo o que não prova, por isso nada aqui soa maior do que a evidência por trás.

## 1. O saldo é a soma dos eventos (0:00 a 2:00) {#events}

Entre na demo, abra uma conta, deposite 150 e saque 40. A lista de eventos da conta mostra os dois movimentos, e o saldo que você vê é a soma desses eventos, não uma coluna que alguém atualizou. Se você abrir a referência da API e repetir o depósito com a mesma `Idempotency-Key`, recebe a resposta original e o saldo não muda.

| Afirmação | Evidência |
|---|---|
| Um depósito repetido com a mesma chave move o dinheiro uma vez só | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect` |
| Uma queda depois do append e antes da resposta ainda se aplica uma vez só na nova tentativa | `tests/Integration/Lab.Accounts.IntegrationTests/CrashedIdempotencyRealInfraTests.cs` `Keyed_writes_retried_after_a_crash_and_the_30_second_reservation_apply_once` |
| Dois saques concorrentes na mesma conta nunca a deixam negativa | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsPersistenceTests.cs` `Concurrent_withdrawals_over_the_real_event_store_never_overdraw` |
| Um read model perdido é reconstruído a partir do event store | `tests/Integration/Lab.Accounts.IntegrationTests/RealInfraTests.cs` `Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store` |

Esta parada não prova nada sobre volume de escrita em produção, já que a demo roda um único nó do EventStoreDB.

## 2. Uma transferência que falha no meio (2:00 a 4:30) {#saga}

Abra a tela de transferências e mande 25 para outra pessoa, colando o id de uma conta que não existe. A saga debita a origem, falha no crédito e volta atrás, por isso a tela termina em "Transferência desfeita" e o saldo da origem volta inteiro.

| Afirmação | Evidência |
|---|---|
| Um destino inexistente faz o pivô falhar e o débito é devolvido | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `A_missing_destination_fails_the_pivot_and_the_debit_is_really_refunded` |
| Derrubar o serviço no meio da saga e reiniciá-lo debita a origem uma vez só | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice` |
| Um Accounts fora do ar é chamado de novo e o débito acontece uma vez só | `tests/Integration/Lab.Transfers.IntegrationTests/TransferOrchestrationTests.cs` `An_unreachable_accounts_service_is_retried_and_the_debit_still_happens_once` |
| Uma queda das notificações nunca desfaz dinheiro que já se moveu | `tests/Unit/Lab.Transfers.Tests/TransferSagaTests.cs` `Notification_outage_never_reverses_a_completed_transfer` |

Esta parada não prova quantas transferências por segundo a saga aguenta, porque a única medida de carga rodou numa máquina local e não é uma afirmação de capacidade.

## 3. O razão sempre fecha (4:30 a 7:00) {#ledger}

Na mesma conta, troque para a visão do razão e veja o que entrou e o que saiu. Depois, no repositório, abra o razão de partidas dobradas: todo lançamento soma zero, o balancete é uma rota de staff e um teste de propriedade dirige sequências de comandos geradas contra um modelo de referência.

| Afirmação | Evidência |
|---|---|
| Um lançamento que não soma zero é recusado antes de chegar ao banco | `tests/Unit/Lab.Ledger.Tests/JournalTests.cs` `An_unbalanced_journal_is_refused` |
| O balancete é só para staff e fecha em zero | `tests/Integration/Lab.Ledger.IntegrationTests/LedgerApiTests.cs` `The_trial_balance_is_staff_only_and_balanced` |
| Sequências geradas de cartão, bloqueio, pagamento, repetição e reinício no Postgres batem com um modelo de referência | `tests/Unit/Lab.Ledger.Tests/LedgerModelPropertyTests.cs` `The_ledger_on_postgres_behaves_like_the_model` |
| Um processo derrubado entre reservar a chave e responder deixa chave e lançamento juntos | `tests/Integration/Lab.Ledger.IntegrationTests/DurableIdempotencyTests.cs` `A_process_killed_between_the_reservation_and_the_response_leaves_key_and_journal_together_and_the_retry_completes_once` |
| Com todas as falhas do banco ligadas ao mesmo tempo, nenhum dinheiro some e nada é pago duas vezes | `tests/Integration/Lab.Ledger.IntegrationTests/BankChaosTests.cs` `With_every_fault_on_no_money_vanishes_and_none_is_paid_twice` |

Esta parada não prova nada sobre um banco de verdade, porque o banco por trás do razão é o FakeBank, um simulador com falhas programáveis.

## 4. Quebrar de propósito (7:00 a 9:30) {#break-it}

Comece no console e tente sacar mais do que o saldo: a API recusa por saldo insuficiente e o saldo fica onde estava. Essa é a única falha que dá para provocar pelo navegador, por isso, em seguida, abra a página de [falhas](failures), escolha uma linha e abra o teste que ela cita. As linhas depois da primeira são as que derrubam processos e o broker de verdade, e a última é uma execução ao vivo em que o banco parceiro foi parado com tráfego constante.

| Afirmação | Evidência |
|---|---|
| Um saque maior que o saldo é recusado por saldo insuficiente | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsApiTests.cs` `Overdraft_is_422_with_a_problem_document` |
| Uma queda depois de gravar a linha e antes de publicar não perde mensagem | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `Outbox_saves_the_row_and_the_message_in_one_transaction_so_a_crash_before_publishing_loses_nothing` |
| Uma queda entre publicar e marcar a linha aplica o efeito uma vez só | `tests/Integration/Lab.Messaging.IntegrationTests/DualWriteTests.cs` `A_crash_between_publish_and_mark_redelivers_and_the_transactional_inbox_applies_the_effect_once` |
| Derrubar o Kafka por um minuto com pedidos chegando sem parar não perde nada e cobra uma vez só | `tests/Integration/Lab.Checkout.IntegrationTests/BrokerChaosTests.cs` `Killing_the_broker_for_a_minute_under_continuous_orders_loses_nothing_charges_once_and_drains_the_outbox` |
| Uma instância de Payments congelada no meio da cobrança e retomada nunca cobra duas vezes | `tests/Integration/Lab.Checkout.IntegrationTests/BrokerChaosTests.cs` `A_payments_instance_frozen_mid_charge_and_resumed_as_a_zombie_never_charges_an_order_twice` |
| Com o banco parado, o alerta de queima rápida chama em poucos minutos | Medido: 40% das chamadas de conciliação voltaram 503 e os alertas dispararam em cerca de 2 minutos, numa execução ao vivo registrada em `docs/SLO.md` |

Esta parada não prova o comportamento num cluster de três brokers com replicação, sob partição de rede ou com um pager de verdade, porque nada disso chegou a rodar.

## 5. Tenants, o navegador e os limites (9:30 a 12:00) {#limits}

Abra as ferramentas do navegador na demo e olhe o armazenamento: o console guarda um cookie opaco e nenhum token. Por trás dele, a API responde a um pedido pela conta de outro tenant com o mesmo 404 que dá para uma conta que não existe, então adivinhar um id não confirma nada. Feche em [escopo e limites](step:9), que lista o que está provado, o que é simulado e o que não está provado de jeito nenhum.

| Afirmação | Evidência |
|---|---|
| A conta de outro tenant responde exatamente como uma conta que não existe | `tests/Integration/Lab.Accounts.IntegrationTests/TenantIsolationTests.cs` `Another_tenants_account_answers_exactly_like_one_that_does_not_exist` |
| Uma requisição insegura precisa do cabeçalho de CSRF e de uma origem permitida | `tests/Integration/Lab.Bff.IntegrationTests/CsrfTests.cs` `Unsafe_methods_need_the_custom_header_and_an_allowed_origin` |
| Toda rota de todo serviço pede uma política ou é uma rota anônima revisada | `tests/Architecture/Lab.ArchitectureTests/EndpointAuthorizationRules.cs` `Every_route_asks_for_a_policy_or_is_a_reviewed_anonymous_route` |
| A suíte de testes está verde numa execução de CI identificada | Medido: na execução 49742338893 do CI, 4.302 execuções de teste passaram, 334 foram puladas e nenhuma falhou, com a divisão por etapa em `docs/REQUISITOS.md` |

Esta parada não prova um banco de verdade, uma rede de cartões de verdade, uma implantação no Azure nem capacidade de produção, e a página de escopo e limites diz isso para cada um deles.

## Como esta página continua verdadeira {#stays-true}

Uma checagem no CI lê esta página nos dois idiomas e falha quando um arquivo ou método de teste citado deixa de existir, quando o método deixa de ser um teste, quando um número medido some do documento que ele cita, quando as contagens da execução se afastam da página de requisitos ou do README, ou quando as cinco paradas deixam de somar doze minutos. Toda execução do CI também grava a parte de console de cada parada contra os serviços rodando e guarda o vídeo como o artefato `tour-video` da execução, feito pelo spec em `clients/web/e2e/tour.spec.ts`. A gravação deposita, saca e repete um depósito com a mesma chave, manda a transferência que termina desfeita, abre a visão do razão, tem um saque a descoberto recusado, confere que todo cookie é HttpOnly e que nenhum token fica no armazenamento do navegador, e então entra como cliente de outro banco e abre a conta do primeiro cliente, que responde exatamente como uma conta que não existe. As quedas de processo e de broker da parada 4 não acontecem no navegador, por isso o vídeo não as mostra: elas rodam nos jobs de integração da mesma execução do CI.
