# Razão, depósito a prazo e cartão (Fase 14)

> **Qual razão é este?** Este é o razão que **vale**: o serviço `Lab.Ledger` em Postgres, a fonte da verdade do dinheiro. O [RAZAO.md](RAZAO.md) descreve o razão derivado anterior (projeção `accounts-journal` no Mongo). Em dúvida, vale este documento. Inglês: [en/LEDGER.md](en/LEDGER.md).
>
> Última verificação contra o código: 13 de dezembro de 2026. Os testes de Postgres são pulados sem infraestrutura.

O serviço `Lab.Ledger` guarda o dinheiro. O saldo de uma pessoa nunca é um campo que alguém atualiza: é a soma dos lançamentos que tocam a conta dela.

## Modelo

- **Valores em unidade menor** (`long`: pence, cents, centavos). Nenhum `decimal`, nenhum arredondamento escondido. A moeda precisa estar na tabela ISO 4217 de `Lab.SharedKernel.Currency`, que dá o expoente, e as contas com pontos-base passam por `Money.ApplyBasisPoints`, sem transbordo. Ver [DINHEIRO.md](DINHEIRO.md).
- **Lançamento (journal)** é um grupo de linhas assinadas que soma zero. Positivo aumenta a conta, negativo diminui.
- **Conta** se chama `tenant:tipo:dono:moeda`. O tenant e a moeda estão no nome, então um banco nunca toca a conta de outro e uma linha da moeda errada é recusada antes de gravar.
- **Tipos:** `wallet`, `hold` (reserva do cartão), `deposit` (principal travado), `merchant`, `reward` (quem paga a recompensa), `clearing` (contrapartida do banco). As quatro primeiras nunca ficam negativas.
- **Referência única por tenant.** Postar a mesma referência com as mesmas linhas é um no-op (`Duplicate`); com linhas diferentes é conflito (`ledger.reference_reused`). É isso que torna qualquer retry seguro.

## Quem garante o quê

| Garantia | Onde mora | Como se prova |
|---|---|---|
| Lançamento soma zero | Domínio (`Journal.Create`) e gatilho deferido no Postgres | teste unitário e teste que contorna o serviço e tenta commitar linha solta |
| Livro só cresce | Gatilho `BEFORE UPDATE OR DELETE` nas duas tabelas | teste que tenta `UPDATE` e `DELETE` direto no banco |
| Saldo nunca negativo | Verificação no postar e `CHECK` na tabela de saldos | 20 gastos concorrentes de 30 sobre 100 deixam exatamente 3 passarem, no Postgres real |
| Saldo = soma dos lançamentos | `BalancesFromPostingsAsync` | teste compara o saldo guardado com o recalculado |
| Retry não duplica | Referência determinística por passo | repetir `open`, `authorize`, `fund` e as transições não move dinheiro duas vezes |

## Depósito a prazo (o produto)

`Opened → Funded → Active → (Matured) → Redeemed`, ou `Cancelled`.

1. Abrir trava o principal: `wallet −P`, `deposit +P`.
2. Ativar paga a recompensa **à vista**, financiada pelo comerciante: `reward −R`, `wallet +R`, com `R = P × pontos-base / 10.000`.
3. Resgate no vencimento devolve o principal e a recompensa fica com o cliente.
4. Resgate **antecipado** devolve o principal menos a recompensa, que volta ao comerciante.
5. Sem saldo para travar o principal, o depósito é cancelado e nada se move.

## Cartão

`Authorized → Captured → Settled`, com `Reversed` (antes da captura) e `Refunded` (depois).

- Autorizar reserva o valor (`wallet → hold`), sem gastar.
- Capturar move para o comerciante só o valor capturado e devolve a sobra ao cliente (captura parcial).
- Liquidar leva o saldo do comerciante para o `clearing` do banco.
- Capturar, liquidar e estornar depois da captura são do banco ou da rede de cartão (papel `service`, `operator` ou `admin`). O cliente só autoriza e cancela a própria reserva.

## Ordem das escritas, sem transação distribuída

O lançamento é postado **antes** do evento do agregado, com referência igual em toda tentativa. Se o processo cai entre os dois, o retry posta de novo (no-op) e o evento entra. A ordem inversa deixaria um evento sem dinheiro por trás, que é o pior defeito.

## API

`POST /wallets/fund` (só banco), `GET /wallets/{cliente}/{moeda}` e `/statement`, `POST /deposits` e `/{id}/advance|redeem|cancel`, `POST /card-payments` e `/{id}/capture|settle|reverse|refund`, `POST /payouts` e `/{id}/advance`, `GET /ledger/trial-balance` (só equipe) e o webhook do banco (ver [BANCO-SIMULADO](BANCO-SIMULADO.md)). Toda escrita exige `Idempotency-Key` e responde `Idempotency-Replayed: true` quando é repetição. Contrato em `contracts/openapi/ledger.json`, client tipado em `clients/typescript`.

## Tenant e catálogo

O razão só roda para um tenant que o catálogo (`Lab.Tenancy`) conhece e mantém ligado ([MULTITENANCY.md](MULTITENANCY.md)):

- Toda rota admite o tenant do token antes de rodar. Desconhecido: 403 `tenant.unknown`. Desligado: 403 `tenant.disabled`. Vale para leitura e escrita.
- Financiar carteira, abrir depósito, autorizar cartão e pedir pagamento ao banco conferem também a moeda: fora de `AllowedCurrencies` do tenant é 422 `tenant.currency_not_allowed`, antes de qualquer lançamento. Tenant sem lista não tem restrição de moeda.
- Os passos seguintes (avançar, resgatar, capturar, liquidar, estornar, devolver) agem sobre um agregado que já nasceu admitido, na moeda dele.
- Um tenant nunca lê carteira, extrato, depósito, cartão, pagamento ou balancete de outro: a conta tem o tenant no nome, e o recurso lido pelo id responde 404 `aggregate.not_found`.

O razão ainda não aplica `MaxOperation` nem `KycRequired` do catálogo.

## Células: um armazenamento de lançamentos por grupo de tenants

Com `Ledger:Cells` configurado, cada tenant mora numa célula (`Tenants:{id}:Settings:Cell`, padrão `shared`), e cada célula é um Postgres próprio (banco ou schema), com pool e bulkhead de escrita próprios. O desenho completo, a migração e o que falta estão em [MULTITENANCY.md](MULTITENANCY.md). O que muda no razão:

- **Domínio e handlers iguais.** `CellRoutedJournalStore` implementa `IJournalStore` e manda cada chamada para a célula do tenant. As garantias da tabela acima (soma zero, só cresce, saldo nunca negativo) valem dentro de cada célula, porque cada uma tem as mesmas tabelas e gatilhos. O teste de gatilho com dois schemas confirma que o gatilho é criado em cada schema.
- **Cerca do tenant.** Toda postagem pega um advisory lock compartilhado do tenant e lê `ledger_tenant_fences` dentro da transação. Uma cerca `frozen` (migração em curso) ou `moved` (o tenant mora em outra célula) faz a postagem não lançar nada e responder 503 `ledger.tenant_migrating` com `Retry-After`. É a mesma chave de idempotência que se repete depois.
- **Migração provada pela soma.** `cells move TENANT CELULA` congela, copia com os mesmos ids, compara as duas células por um checksum (lançamentos, linhas, soma por conta e moeda, saldos, balancete por moeda e um SHA-256) e só então vira a alocação. Qualquer diferença aborta e o tenant fica na origem.
- **Métricas por célula.** `lab.ledger.journal.duration` (histograma em segundos, com `cell`, `operation` = `post` ou `read`, e `outcome` = `posted`, `duplicate`, `refused`, `frozen`, `saturated` ou `error`) e `lab.ledger.journal.errors` (com `cell`, `operation` e `reason` = `timeout`, `lock`, `database`, `canceled`, `saturated` ou `exception`).

Saída real da migração no teste `Moving_a_tenant_copies_every_journal_and_both_cells_add_up_to_the_same_money` (o digest muda a cada rodada, porque os ids mudam):

```text
$ cells move grow whale-1  (exit 0)
placement of grow: shared -> whale-1, state migrating
writes frozen in shared and whale-1 (in-flight writes drained)
shared: journals=7 lines=14 accounts=8 trial balance GBP=0 digest=06224eec238f68de
copied 7 of 7 journals into whale-1 (0 were already there)
whale-1: journals=7 lines=14 accounts=8 trial balance GBP=0 digest=06224eec238f68de
checksums match: same journals, lines, sums per account and currency, balances and trial balance
placement flipped: grow lives in whale-1, writes open there; shared keeps a fence that refuses the tenant
outcome: moved
```

## O que está provado

- 45 testes unitários, incluindo 5 sequências aleatórias de 300 passos (sementes fixas) que conferem, a cada passo, balanço zero e nenhuma conta protegida negativa.
- 19 testes de integração: 8 contra o Postgres real e 11 pela API com token, tenant, papel e idempotência.
- Catálogo de tenants no razão: `LedgerTenantCatalogTests` (integração, 5 testes, 2 deles com dois casos), `TenantCatalogTests` (unitário, 4 testes, um com três casos) e `One_tenant_cannot_read_or_advance_another_tenants_payout` em `TenantBankTests`.
- 4 regras de arquitetura (domínio puro, aplicação sem infraestrutura, contratos sem dependências nossas, sem referência a outro serviço).
- As 46 operações da API passam pelo client TypeScript, 15 delas do Ledger.
- Células: `LedgerCellTests` (integração, 13 testes contra o Postgres real, um banco por célula) e `CellPlacementTests` (unitário, 16 casos). O que cada um prova está em [MULTITENANCY.md](MULTITENANCY.md).

## O que não está provado

- **Lançamento órfão:** se o processo cai depois de postar e antes do evento, e ninguém tenta de novo, fica um lançamento sem evento. A conciliação da Fase 16 é quem vai achar isso.
- **Idempotência em memória:** a chave de idempotência do serviço se perde se ele reinicia (o lançamento em si é seguro, porque a referência está no Postgres).
- **Um servidor Postgres só**, sem réplica, sem backup testado, sem teste de carga. As células foram testadas como bancos (e schemas) do mesmo servidor; a demo e os contêineres rodam sem células.
- **Células só para lançamentos.** Os streams dos agregados, a fila de operações e a idempotência continuam compartilhados. A migração congela o tenant durante a cópia inteira e não foi medida com volume grande.
- **Sem juros, IOF, câmbio ou tarifas.** Um tenant pode ter mais de uma moeda permitida, mas não há conversão entre elas. A recompensa é um valor fixo na abertura.
- **O comerciante é só um nome numa conta.** Quem de fato paga a recompensa e quando chega o dinheiro é assunto do banco simulado (Fase 15) e da rede de cartão (Fase 19).
