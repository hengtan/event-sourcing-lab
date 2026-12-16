# Razão, depósito a prazo e cartão (Fase 14)

> Este é o razão que **vale**: o serviço `Lab.Ledger` em Postgres, a fonte da verdade do dinheiro. O [RAZAO.md](RAZAO.md) descreve o razão derivado que veio antes (a projeção `accounts-journal` no Mongo), por isso, na dúvida, siga este documento. Versão em inglês: [en/LEDGER.md](en/LEDGER.md).
>
> Última verificação contra o código: 16 de dezembro de 2026. Os testes de Postgres são pulados quando a infraestrutura não está de pé.

Aqui você entende como o `Lab.Ledger` guarda o dinheiro, que garantias ele dá e como cada uma é provada. A ideia central é simples: o saldo de uma pessoa nunca é um campo que alguém atualiza, e sim a soma dos lançamentos que tocam a conta dela.

## Modelo

- **Valores em unidade menor** (`long`: pence, cents, centavos), sem `decimal` e sem arredondamento escondido. A moeda precisa estar na tabela ISO 4217 de `Lab.SharedKernel.Currency`, que fornece o expoente, e as contas com pontos-base passam por `Money.ApplyBasisPoints`, que não transborda. Os detalhes estão em [DINHEIRO.md](DINHEIRO.md).
- **Lançamento (journal)** é um grupo de linhas assinadas que soma zero: valor positivo aumenta a conta e negativo diminui.
- **Conta** tem o nome `tenant:tipo:dono:moeda`. Como o tenant e a moeda fazem parte do nome, um banco nunca toca a conta de outro, e uma linha na moeda errada é recusada antes de gravar.
- **Tipos** de conta: `wallet`, `hold` (reserva do cartão, do saque e de fundos), `deposit` (principal travado), `merchant`, `reward` (quem paga a recompensa), `clearing` (contrapartida do banco) e `suspense` (onde a correção de um incidente estaciona um valor que o livro mostrou sem origem, veja [Como fechar um incidente](#como-fechar-um-incidente)). As quatro primeiras nunca ficam negativas.
- **Referência única por tenant**: postar a mesma referência com as mesmas linhas é um no-op (`Duplicate`), enquanto postar com linhas diferentes é conflito (`ledger.reference_reused`). É isso que torna qualquer retry seguro.

## Quem garante o quê

| Garantia | Onde mora | Como se prova |
|---|---|---|
| Lançamento soma zero | Domínio (`Journal.Create`) e gatilho deferido no Postgres | teste unitário e um teste que contorna o serviço e tenta commitar uma linha solta |
| Livro só cresce | Gatilho `BEFORE UPDATE OR DELETE` em lançamentos e linhas, gatilho `BEFORE TRUNCATE` nas três tabelas do livro e um papel de serviço (`ledger_app`) que não pode mexer em nenhum deles | teste que tenta `UPDATE` e `DELETE` direto no banco, e `LeastPrivilegeTests`, que tenta mudar, apagar, truncar e desproteger o livro como `ledger_app` e confere o SQLSTATE de cada recusa |
| Saldo nunca negativo | Verificação ao postar e `CHECK` na tabela de saldos | 20 gastos concorrentes de 30 sobre 100 deixam passar exatamente 3, no Postgres real |
| Saldo = soma dos lançamentos | `BalancesFromPostingsAsync` e a conferência diária, que abre um item de operação para cada conta divergente | teste que compara o saldo guardado com o recalculado, e testes que editam o livro como superusuário e veem a conferência apontar a conta e o lançamento |
| Retry não duplica | Referência determinística por passo | repetir `open`, `authorize`, `fund` e as transições não move dinheiro duas vezes |
| Nenhuma escrita concorrente se perde | `SELECT ... FOR UPDATE` nas linhas de saldo, em ordem fixa de conta, sob Read Committed | 60 créditos simultâneos na mesma carteira somam exatamente 60, e 60 transferências em sentidos opostos terminam sem deadlock ([NIVEIS-DE-ISOLAMENTO.md](NIVEIS-DE-ISOLAMENTO.md)) |
| Um tenant não lê nem grava o dinheiro de outro | Filtro por tenant em cada consulta e, nos contêineres, row level security forçada em lançamentos, linhas, saldos e fila de operações, com o tenant declarado por transação em `lab.tenant` | `RowLevelSecurityTests`, que lê sem filtro e tenta gravar para outro tenant como `ledger_app` e confere que o Postgres devolve só o tenant declarado e recusa a escrita com 42501 |

## Depósito a prazo (o produto)

O depósito segue o ciclo `Opened → Funded → Active → (Matured) → Redeemed`, ou termina em `Cancelled`.

1. Abrir trava o principal: `wallet −P`, `deposit +P`.
2. Ativar paga a recompensa **à vista**, financiada pelo comerciante: `reward −R`, `wallet +R`, com `R = P × pontos-base / 10.000`.
3. No resgate no vencimento, o principal volta e a recompensa fica com o cliente.
4. No resgate **antecipado**, o principal volta descontada a recompensa, que retorna ao comerciante.
5. Se não há saldo para travar o principal, o depósito é cancelado e nada se move. Repetir a abertura com a mesma chave responde 422 `deposit.cancelled`, e outra tentativa precisa de chave nova.

## Cartão

O pagamento com cartão segue `Authorized → Captured → Settled`, com `Reversed` para o cancelamento antes da captura e `Refunded` para a devolução depois dela.

- Autorizar reserva o valor (`wallet → hold`) sem gastar.
- Capturar leva ao comerciante só o valor capturado e devolve a sobra ao cliente, o que permite captura parcial.
- Liquidar transfere o saldo do comerciante para o `clearing` do banco.
- Capturar, liquidar e estornar depois da captura cabem ao banco ou à rede de cartão (papel `service`, `operator` ou `admin`). O cliente só autoriza e cancela a própria reserva.

Captura e estorno fecham a autorização e, por isso, postam na mesma referência, `card:{id}:close`, do mesmo jeito que a reserva de fundos. A unicidade `(tenant, referência)` do livro aceita o primeiro fechamento e recusa o outro com `ledger.reference_reused`, então só um deles move dinheiro, mesmo quando outra autorização do mesmo cliente mantém a conta `hold` acima de zero e o `CHECK` de saldo não teria como barrar o segundo. Antes, cada passo tinha a sua referência (`card:{id}:capture` e `card:{id}:reverse`), os dois lançamentos entravam e o dinheiro da outra autorização ia parar na carteira.

Quem perde no livro responde 409 `card.already_closed`. Antes de responder, ele grava no stream o evento que o livro já diz (captura, se o lançamento tem a linha do comerciante, ou estorno, se não tem), na revisão que leu, já que o vencedor pode ter caído entre o lançamento e o evento. Se isso acontece enquanto o vencedor ainda está a caminho, o append do vencedor perde por concorrência, ele relê, encontra o pagamento fechado exatamente como pediu e responde sucesso, porque o dinheiro dele foi o que se moveu.

Os eventos não mudaram, então os streams já capturados ou estornados continuam fazendo replay como antes. Um pagamento que ficou só com o lançamento na referência antiga, sem evento, é tratado antes de qualquer fechamento novo: o evento é gravado a partir desse lançamento e nada é postado de novo em `card:{id}:close`. Não existe captura parcial em várias etapas no cartão, a captura é uma só e continua limitada por `MaxCapture` (a autorização mais a tolerância da rede).

## Reserva de fundos com expiração

Uma reserva (`FundHold`) separa dinheiro da carteira até um prazo, como a autorização de um hotel ou de uma bomba de combustível: `Active → Captured | Released | Expired`, e cada reserva termina uma vez só.

### Onde mora e por quê

A reserva mora no razão, e não em Accounts, porque o razão já é o dono do saldo disponível: a conta `wallet` é o que o cliente pode gastar e a conta `hold` é o que está reservado. Reservar é o lançamento `wallet −A, hold +A`, ou seja, "disponível = saldo menos reservas ativas" não é uma conta feita na leitura, é o próprio saldo da carteira. Assim, o `CHECK` que impede carteira negativa garante que uma reserva nunca deixa o disponível abaixo de zero. `GET /wallets/{cliente}/{moeda}` devolve `balanceMinor` (disponível) e `heldMinor` (reservado).

Accounts tem `CardPurchaseAuthorized`, que debita direto e não tem reserva. Colocar reservas lá criaria um segundo dono do disponível.

### Lançamentos

| Passo | Referência | Linhas |
|---|---|---|
| Reservar | `fund-hold:{id}:place` | `wallet −A`, `hold +A` |
| Capturar C (C ≤ A) | `fund-hold:{id}:close` | `hold −A`, `merchant +C`, `wallet +(A − C)` |
| Liberar ou expirar | `fund-hold:{id}:close` | `hold −A`, `wallet +A` |

### Um vencedor só

Capturar, liberar e expirar postam na mesma referência de fechamento. A unicidade `(tenant, referência)` do livro aceita a primeira e recusa outras linhas com `ledger.reference_reused`, por isso só um fechamento move dinheiro. Liberar e expirar têm as mesmas linhas, então o segundo vira um `Duplicate`, a revisão esperada do stream decide qual evento fica e o dinheiro volta uma vez de qualquer jeito. Sem essa referência única, como o lançamento vem antes do evento, duas transições diferentes poderiam postar cada uma o seu lançamento antes de uma delas perder no stream.

### Expiração durável

A hora de vencimento fica na tabela `ledger_fund_hold_due` do Postgres, gravada **antes** de qualquer dinheiro se mover, com tudo o que a reserva sabia. O `FundHoldExpiryWorker` roda em todo processo, lê essa tabela a cada `Holds:ExpiryPollSeconds` (5 por padrão) e pega as linhas vencidas com `FOR UPDATE SKIP LOCKED` e um arrendamento de 30 segundos, de modo que duas réplicas raramente pegam a mesma linha. Quando isso acontece, o livro ainda deixa um só fechar. Não há timer em memória nem TTL do Redis, já que a reserva não usa Redis nem como dica. Para desligar o worker num processo, use `Holds:ExpiryWorker = false`.

### Ordem na reserva e o que cada queda deixa

A reserva grava primeiro a linha da agenda, depois o lançamento e por último o evento. Cada queda no meio desse caminho tem saída:

- Se o processo cai depois da linha, o worker não acha lançamento, fecha a linha como `never_placed` e lê o livro de novo. Uma reserva que estava só lenta posta o lançamento e depois reabre a linha, então ou o worker vê o lançamento ou a reserva vê a linha fechada.
- Se cai depois do lançamento, o worker reconstrói a reserva a partir da linha (mesmo id, mesmo prazo) e a expira.
- Se uma captura ganhou o livro e caiu antes do evento, o worker lê o lançamento de fechamento, vê a linha do comerciante e grava a captura, não a expiração.

### Prazo

`expiresInSeconds` vai de 1 segundo a 30 dias. Capturar na hora do vencimento ou depois recebe 422 `fund_hold.expired`, mesmo que o worker ainda não tenha rodado, porque o prazo é conferido no relógio do processo que decide, no momento em que decide.

### Idempotência

O id da reserva vem do tenant e do `Idempotency-Key` (SHA-256), então repetir a reserva depois de um reinício, com o cache de idempotência vazio, cai na mesma reserva e nas mesmas referências, e a mesma chave com outro corpo recebe 422 `idempotency.key_reuse`. A autorização de cartão pela API, o pedido de payout e a abertura de depósito a prazo seguem a mesma regra, com o id tirado de `DerivedId` ([GATEWAY.md](GATEWAY.md#o-mesmo-buraco-no-ledger)). Nos passos, a repetição devolve a resposta guardada byte a byte, mesmo depois de um reinício, porque a chave mora no Postgres junto com o razão (ver [Idempotência durável](#idempotência-durável)).

### Erros

Os erros são 400 `fund_hold.invalid`, `fund_hold.invalid_amount` e `fund_hold.invalid_expiry`; 422 `ledger.insufficient_funds`, `fund_hold.capture_too_large` e `fund_hold.expired`; e 409 `fund_hold.wrong_state` e `fund_hold.already_closed`. Capturar cabe ao banco ou ao adquirente (`service`, `operator`, `admin`), enquanto o cliente reserva e libera a própria reserva.

### Testes

O unitário `tests/Unit/Lab.Ledger.Tests/FundHoldTests.cs` tem 30 casos. Eles cobrem a máquina de estados, o replay do stream, a reserva maior que o disponível, 20 reservas concorrentes de 30 sobre 100 (exatamente 3 passam), a captura parcial e as três recuperações acima, além de 300 corridas de captura contra expiração e 200 de liberação contra expiração, cada uma com exatamente um vencedor e o dinheiro movido uma vez.

O de integração, `tests/Integration/Lab.Ledger.IntegrationTests/FundHoldTests.cs`, tem 7 testes: 3 pela API e 4 contra EventStoreDB e Postgres reais. Esses 4 provam a expiração depois de descartar o processo que reservou, com replay do stream e repetição sem efeito; duas instâncias expirando juntas 20 reservas, cada uma fechada uma vez; 40 corridas de captura contra expiração; e a captura parcial conferida pelo recálculo das partidas.

## Ordem das escritas, sem transação distribuída

O lançamento é postado **antes** do evento do agregado, com a mesma referência em toda tentativa. Assim, se o processo cai entre os dois, o retry posta de novo (um no-op) e o evento entra. A ordem inversa poderia deixar um evento sem dinheiro por trás, que é o pior defeito possível.

## Idempotência durável

Toda rota do Ledger que move dinheiro (as 15 escritas de carteira, depósito a prazo, cartão, reserva e payout) passa pelo filtro `DurableIdempotency`, e a chave fica na tabela `ledger_idempotency`, no mesmo banco do razão. Por isso a pergunta "mesma chave, mesma resposta?" tem a mesma resposta antes e depois de um reinício, e também quando a repetição cai em outra réplica.

O caminho de uma escrita com chave é este:

1. **Reserva.** Um `INSERT ... ON CONFLICT DO NOTHING` grava a chave com o tenant, quem chama, a rota, o hash do pedido (método, caminho e corpo) e um token da reserva. Só um pedido ganha a chave e, enquanto ele roda, um `LeaseHeartbeat` renova a reserva a cada terço do prazo, então a repetição recebe 409 durante todo o tempo em que o dono estiver vivo.
2. **Lançamento.** Cada lançamento que a rota posta entra em `journal_references` da chave **dentro da transação do próprio lançamento** (`PostgresJournalStore` com `recordsIdempotency`). Assim, a chave e o dinheiro que ela moveu são gravados juntos ou não são gravados. Se a reserva já não é deste pedido, porque outro a assumiu depois que o prazo dela venceu, o lançamento é desfeito. Um lançamento cuja referência já está no razão vira `Duplicate` antes mesmo da checagem da reserva, e isso é seguro: quem assumiu a chave manteve as `journal_references`, e a própria referência impede que o dinheiro se mova duas vezes.
3. **Resposta.** Quando a rota dá certo (2xx), o status, o `Location`, o tipo de conteúdo e os bytes exatos do corpo vão para a chave, e a resposta sai desses mesmos bytes. Toda repetição devolve o mesmo corpo com `Idempotency-Replayed: true`, mesmo que o recurso já tenha mudado: repetir uma captura depois da liquidação devolve a captura, não o estado atual. A resposta só é gravada enquanto a reserva ainda é deste pedido. Um pedido que perdeu a chave nunca responde com o próprio resultado, nem quando deu certo: ele responde com o que a chave guarda agora, ou seja, a resposta de quem a assumiu ou 409 com o prazo que falta para esse outro pedido, se ele ainda está rodando. Assim, uma chave nunca dá dois sucessos diferentes.
4. **Falha.** Uma recusa (4xx ou 5xx) ou uma exceção devolve a chave, para que a mesma chave funcione quando a causa for corrigida. A exceção é a chave que já postou um lançamento: ela continua no banco, com o prazo da reserva encerrado, para que nunca se esqueça do dinheiro que moveu e a próxima repetição a assuma na hora.

As regras de quem chega com uma chave que já existe ficam assim:

| Estado da chave | Resposta |
|---|---|
| Concluída, mesmo pedido | A resposta original, byte a byte, com `Idempotency-Replayed: true` |
| Qualquer estado, outro pedido | 422 `idempotency.key_reuse` |
| Reservada e dentro do prazo (30 s por padrão) | 409 `idempotency.in_progress` com `Retry-After` igual ao tempo que falta |
| Reservada com o prazo vencido (o dono passou um prazo inteiro sem renovar) | O pedido assume a reserva, mantém os lançamentos já postados e roda de novo; a referência de cada lançamento impede que o dinheiro se mova duas vezes |
| Concluída e fora da retenção, ou já varrida | A rota roda de novo, mas a chave não vira uma operação nova (veja abaixo) |

O prazo só vence quando o dono para de renová-lo: o processo morreu ou ficou um prazo inteiro (30 s por padrão) sem alcançar o Postgres. Um dono nesse estado pode continuar rodando quando a repetição assume a chave, então por um tempo dois pedidos com a mesma chave podem rodar lado a lado. A cerca da reserva protege os lançamentos e a resposta guardada, mas não os appends no EventStoreDB nem as chamadas ao banco, e o que os mantém únicos é o nome que eles carregam: as referências determinísticas dos lançamentos (`Books.*`, `fund:{tenant}:{chave}`), os ids tirados da chave com `DerivedId`, a revisão esperada do stream e a referência da transferência enviada ao banco, que é o id do payout.

Quando uma chave concluída passa da retenção, os bytes guardados deixam de responder, mas o domínio continua lembrando da chave, já que as referências e os ids acima saem dela. Repetir um crédito em carteira com a mesma chave e o mesmo corpo roda a rota, encontra o lançamento `fund:{tenant}:{chave}` já no razão (`Duplicate`) e responde 201 com a carteira como está hoje, sem creditar de novo. Com outro valor, o razão responde 409 `ledger.reference_reused`. A autorização de cartão, a abertura de depósito a prazo, a reserva de saldo e o pedido de payout caem no agregado que a chave criou da primeira vez, por isso o devolvem ou o retomam de onde parou, e um corpo diferente recebe 422 `idempotency.key_reuse`; nenhum deles cria um novo. Ou seja, reusar a chave depois da retenção nunca move dinheiro duas vezes nem cria um segundo recurso, e o que se perde é só a cópia byte a byte da primeira resposta.

A repetição é respondida antes das checagens de tenant e de cliente da própria rota. Isso é seguro porque a chave pertence ao tenant, a quem chama e à rota ao mesmo tempo, então nenhum outro chamador consegue ler uma resposta guardada.

A retenção é de 30 dias e se configura em `Ledger:Idempotency:RetentionDays`. O `LedgerIdempotencySweeper` roda a cada hora (`Ledger:Idempotency:SweepMinutes`), em lotes de 500 (`Ledger:Idempotency:SweepBatch`), e apaga só chaves concluídas com a retenção vencida. Uma reserva em andamento nunca é apagada, nem quando o processo dela morreu. O prazo da reserva é `Ledger:Idempotency:LeaseSeconds` e `Ledger:Idempotency:Sweeper=false` desliga a varredura. Sem Postgres, o mesmo filtro usa um registro em memória que reserva, renova, conclui e varre do mesmo jeito e que se perde no reinício. Como o razão em memória não grava lançamentos na chave, ali uma falha sempre devolve a chave.

O `IdempotentCommandHandler` com o registro em memória continua por baixo do filtro. Ele atende quem chama os handlers sem HTTP, como a rede de cartão e o webhook do banco, que se protegem pela referência do lançamento e pelo id do evento do banco.

O Accounts guarda as chaves no Mongo (`MongoIdempotencyStore`) com a mesma retenção: o resultado ganha um `ExpiresAt` em data BSON quando é gravado, e o índice TTL `ttl_expires_at` o remove depois de 30 dias (`Idempotency:RetentionDays`). Uma chave em andamento não tem `ExpiresAt`, então o TTL nunca a remove. Os documentos gravados antes dessa mudança também não têm, e ficam até alguém apagá-los.

## Papel mínimo no Postgres e conferência do livro

Os gatilhos protegem o livro de um bug no serviço, mas só enquanto o serviço não consegue desligá-los. Até aqui o razão conectava como `lab`, o superusuário dono das tabelas, e um superusuário pode apagar um gatilho, truncar uma tabela ou trocar a função que recusa a mudança. Agora o acesso fica dividido em dois papéis:

| Papel | Quem usa | O que pode |
|---|---|---|
| Dono da migração (`lab` nos contêineres) | o job `migrate`, uma vez a cada subida | criar e alterar tabelas, gatilhos e funções, e criar o papel do serviço |
| `ledger_app` | o serviço `Lab.Ledger` | `SELECT` e `INSERT` em lançamentos e linhas; `SELECT`, `INSERT` e `UPDATE` só da coluna `balance` em saldos; leitura das cercas de tenant e dos lançamentos aceitos pelo dono; leitura e escrita da fila de operações, da agenda de reservas e das chaves de idempotência |

O `ledger_app` não tem `UPDATE` nem `DELETE` em lançamentos e linhas, não consegue trocar a conta nem o tenant de um saldo, não trunca nenhuma tabela do razão, não cria gatilho, não é dono de nada e não cria objeto nenhum, nem mesmo tabela temporária. Ele também não é membro de nenhum outro papel, já que uma filiação entrega os privilégios do outro papel por `SET ROLE` mesmo quando o papel é `NOINHERIT`. Além disso, as três tabelas do livro (`ledger_journals`, `ledger_postings` e `ledger_balances`) ganharam um gatilho `BEFORE TRUNCATE ... FOR EACH STATEMENT` que recusa o comando até para o dono, já que `TRUNCATE` não dispara os gatilhos de linha.

A tabela temporária importa por causa da checagem de soma zero. O gatilho adiado que recusa um lançamento desbalanceado roda com as permissões de quem grava e lê `ledger_postings` pelo nome, e o Postgres procura uma tabela primeiro em `pg_temp`. Na primeira versão desta divisão, uma revisão mostrou que o `ledger_app` podia criar uma tabela temporária vazia chamada `ledger_postings` e confirmar um lançamento de uma linha só: a checagem somava a tabela vazia e deixava passar 1.000.000 numa carteira. Agora as duas funções dos gatilhos rodam com `search_path = pg_catalog, <schema>, pg_temp`, com `pg_temp` por último, e a migração revoga `TEMPORARY` no banco de `PUBLIC` e do papel. Basta uma das duas medidas para fechar o caminho, e o teste prova cada uma separadamente.

### O job de migração

`dotnet Lab.Ledger.Api.dll migrate` usa duas conexões: `Postgres:MigrationConnectionString` é o dono, e `Postgres:ConnectionString` é a do próprio serviço, cujo usuário vira o papel e cuja senha ele recebe. Tudo acontece numa transação só, sob o mesmo advisory lock que o serviço usa para criar o schema:

1. Aplica os mesmos comandos de schema que o serviço rodava na subida (`CREATE TABLE IF NOT EXISTS`, e funções e gatilhos criados só quando faltam), então um livro que já existe guarda todas as linhas.
2. Cria o papel só com `LOGIN`, ou tira de um papel que já existe o que ele não deveria ter (`CREATEDB`, `CREATEROLE`, `REPLICATION`, `BYPASSRLS`, `NOINHERIT`). Revoga cada filiação do papel em outro papel, com o `GRANTED BY` de quem a concedeu, e define a senha a partir da configuração. O Postgres recebe só o verificador SCRAM-SHA-256 calculado no processo, nunca a senha, então nem um servidor que registra cada comando e seus parâmetros guarda a senha no log. Por isso a senha precisa ser ASCII imprimível, como as que o deploy gera.
3. Em cada tabela, revoga tudo e concede de novo exatamente a lista acima, mais `USAGE` na sequência dos lançamentos e no schema, e revoga `TEMPORARY` no banco de `PUBLIC` e do papel. Por isso rodar de novo converge para as mesmas permissões, mesmo que alguém tenha dado `GRANT ALL` à mão.
4. Antes do commit, lê no catálogo o que o papel consegue fazer (`LedgerPrivileges`) e desfaz tudo se ele for superusuário, dono de alguma tabela, membro de outro papel, se puder criar objeto ou tabela temporária, ou se tiver em alguma tabela do razão um privilégio fora da lista, não importa quem o concedeu. Um `REVOKE ALL` do dono só tira o que o dono concedeu, então um `GRANT` feito por outro papel sobreviveria em silêncio. Com essa leitura, ele faz a migração recusar.

O job se recusa a rodar, sem tocar em nada, quando o serviço e o dono são o mesmo usuário, quando as duas conexões apontam para bancos diferentes, quando a conexão do serviço não tem senha ou ela não é ASCII imprimível, quando há células configuradas e quando o papel já existe como superusuário, porque ele nunca rebaixa um papel que não criou. Esta é a saída real de duas execuções seguidas contra o Postgres 16, a primeira num banco novo e a segunda sobre ele:

```text
$ dotnet Lab.Ledger.Api.dll migrate  (exit 0)
ledger migrate: database ledger, owner lab, application role ledger_app
schema applied as the owner: journals, postings, balances, fences, ops items, fund hold schedule, idempotency keys, accepted journals, the append-only and no-truncate triggers, and their functions with a pinned search_path
role ledger_app created: login only, no superuser, createdb, createrole, replication or bypassrls, member of no other role, password set from Postgres:ConnectionString as a SCRAM verifier
grant ledger_journals: SELECT, INSERT
grant ledger_postings: SELECT, INSERT
grant ledger_balances: SELECT, INSERT, UPDATE (balance)
grant ledger_tenant_fences: SELECT
grant ledger_ops_items: SELECT, INSERT, UPDATE
grant ledger_fund_hold_due: SELECT, INSERT, UPDATE
grant ledger_idempotency: SELECT, INSERT, UPDATE, DELETE
grant ledger_accepted_journals: SELECT
checked: ledger_app is no superuser, owns no ledger table, cannot UPDATE or DELETE a journal or a posting, holds no privilege beyond the grants above whoever granted it, is a member of no role, and cannot create objects, not even temporary tables
outcome: migrated
```

Na segunda execução, a única linha que muda é a do papel, que passa a dizer `role ledger_app already there`.

### A conferência do livro

A conferência recalcula, numa transação `REPEATABLE READ READ ONLY`, o saldo de cada conta a partir das linhas e a soma de cada lançamento, em todos os tenants. Uma escrita que confirma no meio aparece inteira ou não aparece, então nunca vira uma divergência falsa. As somas são comparadas como `numeric` dentro do Postgres e só depois limitadas a 64 bits para o relatório, por isso um valor editado para estourar a soma continua aparecendo. Uma linha cujo lançamento sumiu ainda conta para a conta dela, com o tenant tirado do nome da conta, e um lançamento sem nenhuma linha aparece como desbalanceado.

Duas portas usam a mesma conferência:

- O `BookIntegrityWorker` roda uma vez por dia às 03:00 UTC (`Ledger:Integrity:DailyAtUtc`, no formato HH:mm, e um valor inválido impede a subida). Ele abre um item de operação `ledger.balance_drift` para cada conta divergente e um `ledger.unbalanced_journal` para cada lançamento que não soma zero, os dois com prazo de 4 horas. Rodar de novo com o item aberto não abre outro, e o item nunca fecha sozinho: um livro mudado por fora é um incidente. Um item resolvido reabre enquanto o achado continuar lá, e a seção seguinte mostra o que o faz sumir. `Ledger:Integrity:Worker=false` desliga o worker num processo, e o log leva só contagens, nunca conta nem valor.
- `make ledger-verify` executa `verify` dentro do contêiner do razão, com a conexão do próprio serviço, e imprime uma linha por tenant. Ele só lê e não abre item. O código de saída é 0 quando tudo bate, 2 quando há divergência e 1 quando a conferência não conseguiu rodar. A saída mostra a diferença, nunca o saldo.

Esta é a saída real depois de lançar três créditos como `ledger_app` e de mudar uma linha como superusuário, com `session_replication_role = replica` para que nenhum gatilho dispare:

```text
$ dotnet Lab.Ledger.Api.dll verify  (exit 2)
tenant uk: 3 accounts, 2 journals, DRIFT
  account uk:wallet:bia:GBP: the stored balance is off by -10000 from the sum of its postings
  journal fund-bia (22222222222242228222222222222222): 2 lines that add up to +10000 instead of zero
tenant us: 2 accounts, 1 journal, clean
outcome: drift, 1 account whose balance does not match its postings and 1 journal that does not add up to zero
```

### Como fechar um incidente

Nada que o serviço lança limpa um achado da conferência. O `PostgresJournalStore` grava as linhas de um lançamento e move os saldos delas na mesma transação, por isso um lançamento feito por ele muda o saldo guardado e a soma das linhas pelo mesmo valor e deixa a diferença onde estava. O serviço também nunca acrescenta linha a um lançamento que já existe, e nenhuma rota lança um movimento qualquer entre duas contas. Se alguém resolve o item sem consertar o livro, a próxima conferência das 03:00 o reabre com um prazo novo de 4 horas, e isso se repete toda noite. Quem fecha o incidente é o dono, com três comandos do mesmo binário, que rodam no job `ledger-migrate` (o único com a conexão do dono):

- `correct-journal <tenant> <referência> <conta> <motivo>` fecha um lançamento cujas linhas foram mudadas por fora. Numa transação só, com as três tabelas do livro travadas em modo `SHARE ROW EXCLUSIVE`, ele lança `correction:<referência>`, um lançamento balanceado que tira a diferença inteira do lançamento da `<conta>` e a põe na conta de suspense do tenant, `<tenant>:suspense:incidents:<moeda>`. Depois acerta o saldo guardado das duas contas pelo que as linhas delas somam e aceita o lançamento com o motivo e o nome da correção. Assim, quando só a linha foi editada, o saldo guardado, que é o que o serviço usa para gastar, já estava certo e não se mexe; quando o saldo foi editado junto com a linha, ele volta. Nos dois casos a edição nunca vira dinheiro que o cliente consegue gastar, e o valor fica visível na conta de suspense até alguém decidir o destino dele. A conta precisa ser uma das linhas do próprio lançamento, e nada muda quando o lançamento não existe, já soma zero, não tem linha, já foi aceito com as linhas que tem agora, ou quando alguma das duas contas tem linha de outro lançamento que o livro não consegue garantir, ou ficaria negativa ou além de 64 bits. Ele também recusa quando outra conta do lançamento diverge do saldo guardado exatamente pela diferença do lançamento e a conta indicada não: é ali que está a linha editada, e tirar o valor de um cliente que nunca o recebeu só mudaria o estrago de lugar.
- `repair-balances` reconstrói cada linha de `ledger_balances` do banco que diverge a partir das linhas da conta, com o tenant dos lançamentos dela, e cria a linha que falta quando as linhas da conta não somam zero. As linhas são o livro e o saldo é só o total corrente delas, então nenhum lançamento nem linha muda. Antes de ler as somas, o comando trava as três tabelas do livro em modo `SHARE`: uma escrita em andamento termina primeiro e a próxima espera o fim da reconstrução, que nunca grava por cima de um saldo que um lançamento acabou de mover. Nada muda quando uma conta divergente tem linha de um lançamento que não soma zero e não foi corrigido nem aceito, ou uma linha cujo lançamento sumiu. É essa recusa que protege o dinheiro: uma linha editada para pôr 100,00 a mais numa carteira deixa o saldo guardado certo e as linhas erradas, e somá-las daria os 100,00 ao cliente. Ele também recusa quando as linhas de uma conta somam além de 64 bits, pertencem a lançamentos de mais de um tenant ou dariam saldo negativo a uma carteira, reserva, depósito ou conta de lojista.
- `accept-journal <tenant> <referência> <motivo>` registra em `ledger_accepted_journals` que o dono conhece um lançamento que não soma zero e acertou o dinheiro dele de outro jeito. Ele não lança nada nem confere nada sobre dinheiro: o motivo é a palavra do dono, e daí em diante o `repair-balances` confia nas linhas desse lançamento. Para uma linha mudada por um valor, o comando certo é o `correct-journal`, que faz o lançamento e o aceite juntos. O registro guarda um hash das linhas do lançamento naquele momento, com o tamanho de cada conta na frente dela, para que nenhum separador dentro do nome de uma conta faça dois conjuntos de linhas darem o mesmo hash, e qualquer mudança posterior nelas faz o lançamento aparecer de novo. O `ledger_app` só lê essa tabela, por isso o serviço não consegue aceitar um lançamento. Isso não torna a conferência noturna independente do serviço, já que ela roda dentro dele e um serviço comprometido poderia pulá-la ou estacionar os itens dela; o sinal independente é o `verify`, rodado por fora.

Os três imprimem o que mudaram como diferença, nunca como saldo, e terminam rodando a mesma conferência do `verify`: o código de saída é 0 quando o livro fica limpo, 2 quando ainda sobra achado e 1 quando o comando recusou e nada mudou. Depois disso, resolva os itens: com o achado fora, a conferência não os reabre.

Para uma linha editada por fora, como a do exemplo acima, o roteiro é curto: descubra como a edição aconteceu e qual linha ela tocou, e rode o `correct-journal` na conta dessa linha. O `repair-balances` se recusa a rodar antes, de propósito. Para um saldo editado sozinho, basta o `repair-balances`, depois de confirmar que as linhas estão certas. Para linhas apagadas, insira-as de volta como dono a partir de um backup, já que o livro recusa mudança e remoção mas aceita acréscimo, e o gatilho de soma zero só deixa o lançamento fechar inteiro. Esta é a saída real desse roteiro sobre o livro do exemplo, do binário do razão contra um Postgres 16 descartável:

```text
$ dotnet Lab.Ledger.Api.dll repair-balances  (exit 1)
ledger repair-balances: database ledger, as the owner lab
refused: the postings of uk:wallet:bia:GBP include journal fund-bia of tenant uk, which does not add up to zero; correct it with correct-journal first
outcome: refused, the transaction was rolled back and no balance changed

$ dotnet Lab.Ledger.Api.dll correct-journal uk fund-bia uk:wallet:bia:GBP "Incident 7: line edited by +10000 outside the service"  (exit 0)
ledger correct-journal: database ledger, as the owner lab
booked correction:fund-bia: -10000 on uk:wallet:bia:GBP and +10000 on uk:suspense:incidents:GBP
  account uk:wallet:bia:GBP: the stored balance already matched its postings and did not move
  account uk:suspense:incidents:GBP: had no balance row, so one was added from its postings
accepted journal fund-bia (22222222222242228222222222222222) of tenant uk with 2 lines adding up to +10000, corrected by correction:fund-bia; a change to its lines reports it again
tenant uk: 4 accounts, 3 journals, clean
tenant us: 2 accounts, 1 journal, clean
outcome: clean, 2 tenants, every balance matches its postings and every journal adds up to zero

$ dotnet Lab.Ledger.Api.dll correct-journal uk fund-bia uk:wallet:bia:GBP "again"  (exit 1)
ledger correct-journal: database ledger, as the owner lab
refused: journal fund-bia of tenant uk was already accepted with the lines it has now
outcome: refused, the transaction was rolled back and nothing was booked
```

A carteira da Bia fica nos 100,00 que ela de fato recebeu, e os 100,00 que a edição criou ficam em `uk:suspense:incidents:GBP`. Nos contêineres, o mesmo roteiro roda com `make ledger-correct-journal TENANT=uk REF=fund-bia ACCOUNT=uk:wallet:bia:GBP REASON='...'`, `make ledger-repair-balances` e `make ledger-accept-journal TENANT=uk REF=fund-bia REASON='...'`, que usam o job `ledger-migrate`. Na VPS, os comandos estão no [DEPLOY.md](DEPLOY.md#papéis-do-razão-no-postgres-que-já-existe).

### Como sobe

No Compose, `make up-ledger` roda o `ledger-migrate` antes do razão, e o razão só começa depois que o job termina com sucesso (`service_completed_successfully`). O razão conecta como `ledger_app` com `Postgres__ApplySchemaOnStartup=false` e, nessa configuração, confere o próprio papel na subida e se recusa a subir se ele for superusuário ou puder mudar o livro. A senha vem de `LEDGER_APP_PASSWORD`, que o `.env.example` traz como `ledger_app` e o CI troca por uma aleatória. O arquivo do Compose não guarda senha padrão nenhuma: num `.env` antigo, sem essa linha, o `ledger-migrate` recusa e explica o que falta, e o razão não sobe. Na VPS, o deploy aplica a mesma migração no Postgres que já existe, sem apagar volume, como explica o [DEPLOY.md](DEPLOY.md#papéis-do-razão-no-postgres-que-já-existe).

Sem `Postgres__ApplySchemaOnStartup=false`, o serviço continua criando o próprio schema na subida, como antes. É assim que rodam os testes de integração que não tratam do papel, o Kubernetes, o Bicep e as células.

### Isolamento por tenant no próprio Postgres

Até aqui, o que separava um tenant do outro no razão era o `WHERE tenant_id = ...` de cada consulta. Bastava uma consulta nova esquecer esse filtro, ou um método que recebe só a conta montar o SQL errado, para o serviço ler ou gravar o dinheiro de outro banco, e nada no Postgres impediria. Agora o próprio banco recusa, porque a migração liga row level security nas quatro tabelas que guardam dinheiro e trabalho de um tenant: `ledger_journals`, `ledger_postings`, `ledger_balances` e `ledger_ops_items`.

Cada uma recebe `ENABLE` e `FORCE ROW LEVEL SECURITY` e uma política só, `ledger_tenant_isolation`, que vale para todo comando e todo papel. Uma linha só aparece, e só pode ser gravada, quando o tenant dela é o que a transação declarou em `lab.tenant`:

```sql
CREATE POLICY ledger_tenant_isolation ON ledger_balances
  USING (tenant_id = NULLIF(current_setting('lab.tenant', true), ''))
  WITH CHECK (tenant_id = NULLIF(current_setting('lab.tenant', true), ''));
```

A linha de lançamento não tem coluna de tenant, então o tenant dela é o primeiro segmento da conta (`uk:wallet:...`), já que a conta sempre começa pelo tenant. Uma linha nova ainda precisa pertencer a um lançamento que o tenant enxerga, e o lançamento de outro tenant nunca é visível, por isso não dá para pendurar uma linha da própria conta no lançamento alheio. Sem `lab.tenant`, ou com ele vazio, a comparação dá nulo e nenhuma linha aparece.

Quem declara o tenant é o `LedgerTenantSession`. Cada chamada dos armazenamentos abre a própria transação e roda `set_config('lab.tenant', tenant, true)` antes de tudo, que é o `SET LOCAL`: o valor morre com a transação, então uma conexão devolvida ao pool nunca leva um tenant para o pedido seguinte. O tenant vem da própria chamada, ou seja, do argumento de tenant, do tenant do lançamento ou do primeiro segmento da conta, e não de um valor que o pedido consiga escolher para outro tenant. As consultas continuam com o filtro por tenant, de modo que o filtro e a política se cobrem: se um falhar, o outro segura.

A fila de operações também mudou de contrato. `IOpsStore.GetAsync` e as ações `AssignAsync` e `ResolveAsync` do `OpsService` agora recebem o tenant, e o item de outro tenant volta como inexistente já no armazenamento, inclusive no de memória, antes da checagem que as rotas já faziam.

A conferência diária precisava ler todos os tenants, e como `ledger_app` ela agora não enxerga nenhum sem declarar um. Por isso o razão mantém um registro, `ledger_tenants`, sem row level security e só com nomes de tenant: cada lançamento acrescenta o seu tenant na mesma transação, e a migração preenche o registro a partir das linhas que já existem. A conferência abre um snapshot `REPEATABLE READ READ ONLY`, lê o registro e entra em cada tenant dentro do mesmo snapshot, então cada consulta vê um tenant só e o livro inteiro continua conferido num instante só. Um dono que passa por cima da row level security, como o superusuário dos contêineres, também encontra um tenant que só uma linha gravada por fora do serviço menciona.

A migração aplica tudo isso depois do schema e na mesma transação. Antes, ela tira o `FORCE` das tabelas para que um dono que não é superusuário consiga preencher o registro com todas as linhas, e no fim liga de novo. Rodar de novo converge: a política é apagada e criada outra vez, e o registro só ganha o que falta, então um banco com dados não perde nada nem precisa ser recriado. A checagem do catálogo que o serviço roda na subida (`LedgerPrivileges`) também passou a exigir row level security ligada e forçada nas quatro tabelas, com exatamente uma política, a `ledger_tenant_isolation`, para todo comando e todo papel, cujo `USING` e cujo `WITH CHECK` sejam exatamente os que a migração escreve. A checagem lê os dois de volta com `pg_get_expr` e compara o texto inteiro que o Postgres 16 imprime, com casts e parênteses, ignorando só os espaços, com o texto guardado em `LedgerRowSecurity`; ela não procura pedaços dele. Assim, uma política que ainda cita a coluna, o `lab.tenant` e o `NULLIF`, mas compara com `<>` ou `IS DISTINCT FROM` e mostraria as linhas de todos os outros tenants, falha, e falha também um `WITH CHECK` das linhas que perdeu o `EXISTS` no lançamento. Um Postgres que imprimisse a mesma política de outro jeito também falharia, e o serviço se recusaria a subir em vez de rodar sem checagem. Uma política a mais, mesmo permissiva, faz a subida e a migração recusarem, porque a migração não apaga política que não criou.

O que isso não resolve vale dizer com clareza. O `lab.tenant` é uma configuração da sessão, e quem executa SQL arbitrário como `ledger_app` pode declarar o tenant que quiser. A política protege contra uma consulta que esqueceu o filtro e contra um comando que, com um tenant declarado, tenta alcançar as linhas de outro; ela não protege contra um processo do razão já comprometido. Um superusuário também ignora a row level security, com ou sem `FORCE`, e o `FORCE` só prende um dono que não é superusuário.

## API

`POST /wallets/fund` (só banco), `GET /wallets/{cliente}/{moeda}` e `/statement`, `POST /deposits` e `/{id}/advance|redeem|cancel`, `POST /card-payments` e `/{id}/capture|settle|reverse|refund`, `POST /fund-holds`, `GET /fund-holds/{id}` e `/{id}/capture|release`, `POST /payouts` e `/{id}/advance`, `GET /ledger/trial-balance` (só equipe) e o webhook do banco (ver [BANCO-SIMULADO](BANCO-SIMULADO.md)). Toda escrita exige `Idempotency-Key` e, quando é repetição, responde `Idempotency-Replayed: true`. O contrato está em `contracts/openapi/ledger.json` e o client tipado em `clients/typescript`.

Para entender uma divergência da conciliação, `GET /ops/divergence-evidence` (só equipe, somente leitura) junta o payout reconstruído dos próprios eventos numa data ou revisão, os lançamentos dele, o saldo da conta de liquidação naquela data e a linha do banco, com limite de eventos e de janela. É o que a ferramenta de agente `explain_divergence` lê ([EXPLICAR-DIVERGENCIA.md](EXPLICAR-DIVERGENCIA.md)).

## Tenant e catálogo

O razão só atende um tenant que o catálogo (`Lab.Tenancy`) conhece e mantém ligado ([MULTITENANCY.md](MULTITENANCY.md)):

- Toda rota admite o tenant do token antes de rodar, tanto na leitura quanto na escrita. Tenant desconhecido recebe 403 `tenant.unknown`, e tenant desligado recebe 403 `tenant.disabled`.
- Financiar carteira, abrir depósito, autorizar cartão e pedir pagamento ao banco também conferem a moeda: fora de `AllowedCurrencies` do tenant, a resposta é 422 `tenant.currency_not_allowed`, antes de qualquer lançamento. Um tenant sem lista não tem restrição de moeda.
- Os passos seguintes (avançar, resgatar, capturar, liquidar, estornar, devolver) agem sobre um agregado que já nasceu admitido, na moeda dele.
- Um tenant nunca lê carteira, extrato, depósito, cartão, pagamento ou balancete de outro, porque a conta tem o tenant no nome e o recurso lido pelo id responde 404 `aggregate.not_found`.

O razão ainda não aplica `MaxOperation` nem `KycRequired` do catálogo.

## Células: um armazenamento de lançamentos por grupo de tenants

Com `Ledger:Cells` configurado, cada tenant mora numa célula (`Tenants:{id}:Settings:Cell`, padrão `shared`), e cada célula é um Postgres próprio (banco ou schema), com pool e bulkhead de escrita próprios. O desenho completo, a migração e o que falta estão em [MULTITENANCY.md](MULTITENANCY.md). No razão, isso muda o seguinte:

- O domínio e os handlers continuam iguais. `CellRoutedJournalStore` implementa `IJournalStore` e encaminha cada chamada para a célula do tenant. As garantias da tabela acima (soma zero, só cresce, saldo nunca negativo) valem dentro de cada célula, já que todas têm as mesmas tabelas e gatilhos, e o teste de gatilho com dois schemas confirma que o gatilho é criado em cada um.
- Uma cerca protege o tenant. Toda postagem pega um advisory lock compartilhado do tenant e lê `ledger_tenant_fences` dentro da transação. Se a cerca está `frozen` (migração em curso) ou `moved` (o tenant mora em outra célula), a postagem não lança nada e responde 503 `ledger.tenant_migrating` com `Retry-After`, para que o cliente repita depois com a mesma chave de idempotência.
- A migração é provada pela soma. `cells move TENANT CELULA` congela o tenant, copia com os mesmos ids, compara as duas células por um checksum (lançamentos, linhas, soma por conta e moeda, saldos, balancete por moeda e um SHA-256) e só então vira a alocação. Qualquer diferença aborta a migração, e o tenant fica na origem.
- As métricas saem por célula: `lab.ledger.journal.duration` (histograma em segundos, com `cell`, `operation` = `post` ou `read`, e `outcome` = `posted`, `duplicate`, `refused`, `frozen`, `saturated` ou `error`) e `lab.ledger.journal.errors` (com `cell`, `operation` e `reason` = `timeout`, `lock`, `database`, `canceled`, `saturated` ou `exception`).

Esta é a saída real da migração no teste `Moving_a_tenant_copies_every_journal_and_both_cells_add_up_to_the_same_money` (o digest muda a cada rodada, porque os ids mudam):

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

## Teste de propriedade contra um modelo de referência

`tests/Unit/Lab.Ledger.Tests/LedgerModelPropertyTests.cs` gera sequências de comandos com o [CsCheck](https://github.com/AnthonyLloyd/CsCheck) e roda cada uma, lado a lado, no Ledger de verdade e num modelo puro (`Model/LedgerModel.cs`). O modelo guarda só o que se espera: o saldo de cada carteira, `hold`, comerciante, `clearing` e recebível de cartão por tenant e moeda, o estado de cada cartão, reserva e payout, e a resposta que cada `Idempotency-Key` já recebeu. Ele não chama código de produção para decidir nada; do Ledger, usa apenas os nomes de conta, os enums de status e a derivação do id a partir da chave.

Cada sequência tem até 80 passos sobre dois tenants (`uk` e `ie`), dois clientes por tenant e duas moedas (GBP e EUR). Os passos são depósito na carteira; autorização, captura (com e sem a tolerância da bandeira), liquidação, estorno e reembolso de cartão; reserva de fundos com captura, liberação e expiração, com o relógio avançando e o worker de expiração rodando; payout com os eventos do banco (criado, liquidado, falho e com valor errado); repetição de um comando já enviado com a mesma chave; reinício do processo, que perde o cache de idempotência em memória e mantém o event store, o livro e a agenda de reservas; e corridas. Uma corrida põe dois comandos em threads separadas e segura o primeiro lançamento de cada um até os dois chegarem lá, então eles disputam o livro de fato: captura contra estorno do mesmo cartão, captura contra liberação da mesma reserva, liberação contra o worker de expiração e dois gastos na mesma carteira. A corrida passa quando o Ledger termina exatamente onde termina uma das duas ordens seriais no modelo.

Depois de cada passo, o teste confere a resposta (aceito ou recusado, e o id derivado da chave), todos os saldos dos dois tenants contra o modelo, o balancete zerado em cada moeda, nenhuma conta protegida negativa, o número de lançamentos de cada tenant, nenhuma referência lançada duas vezes e o estado de cada cartão, reserva e payout lido do event store. No fim, o livro inteiro é relido conta a conta: soma zero, referências únicas e saldo guardado igual à soma das partidas.

A mesma classe roda sobre os dois livros. Em memória, sobre o `InMemoryJournalStore`; no Postgres, sobre o `PostgresJournalStore` e a agenda de reservas em Postgres, cada sequência num schema próprio que é apagado no fim.

| Perfil | Onde roda | Quanto |
|---|---|---|
| Curto | Todo push: em memória no job de testes unitários e no Postgres no job de integração `accounts` | 300 sequências em memória (cerca de 10.000 passos, em 1 ou 2 s) e 120 no Postgres (cerca de 4.000 passos, em 30 a 40 s numa máquina de desenvolvimento) |
| Longo | Toda noite, em `.github/workflows/ledger-model.yml`, com `LAB_MODEL_PROFILE=long` | 600 s por livro. Numa máquina de desenvolvimento, 10 s davam cerca de 5.000 sequências em memória e 50 no Postgres |

Cada sequência tira a própria semente. Quando uma falha, a mensagem traz a semente da menor sequência que o CsCheck encontrou, e `make ledger-model SEED=<semente>` (ou `CsCheck_Seed=<semente>` no `dotnet test`) roda essa sequência primeiro. O job noturno escreve no resumo da execução quantas sequências e passos rodaram em cada livro, quantos passos de cada tipo foram aceitos e recusados e, quando falha, a semente.

### Encolhimento

O CsCheck encolhe a falha procurando ao acaso sequências menores que ainda falham. Como a busca é aleatória, o `PropertyCheck` continua o trabalho de forma determinística sobre as cinco menores sequências que falharam e fica com o menor resultado. Ele tira cada passo e renumera os slots dos passos seguintes, para que continuem apontando para o mesmo cartão, reserva, payout ou comando; junta dois depósitos, payouts ou reservas da mesma carteira num só; troca uma corrida por um dos lados e uma repetição pelo comando que ela repetia; e baixa os slots. Cada mudança só fica se a falha continuar, e o processo para quando nada mais muda. `The_minimizer_cuts_a_counterexample_down_to_the_steps_the_bug_needs` prende cada uma dessas regras com uma sequência que, sem ela, parava com 5 a 11 passos; tirar qualquer uma das regras faz ao menos um caso falhar.

### O bug antigo, encontrado de novo

Para provar que a propriedade pega o que deve, a referência antiga voltou ao código de produção numa cópia local: em `Books.cs`, a captura passou a lançar em `card:{id}:capture` e o estorno em `card:{id}:reverse`. As duas propriedades falharam e encolheram a falha para três passos. Em memória (semente `bnL5EF3I4Sq7`, que repete a mesma falha):

```text
  1. fund uk/customer1/EUR 91.06
  2. race [authorize a card on uk/customer1/EUR for 15.79 at shop] against [authorize a card on uk/customer1/EUR for 17.60 at pump]
  3. race [capture card slot 0 at 53% of the authorization] against [reverse card slot 0]

After step 3 the Ledger and the model disagree:
  the race matches neither serial order.
  first then second: uk:hold:00000000000040008000000000000001:EUR is 1.81 in the book, 17.60 in the model; uk:wallet:00000000000040008000000000000001:EUR is 80.89 in the book, 65.10 in the model; uk has 5 journals in the book, the model expects 4
  second then first: the model answers refused / ok, the Ledger answered ok / refused (card.wrong_state)
```

A captura venceu e o estorno foi recusado, mas o lançamento do estorno ficou: a carteira recebeu de volta os 15,79 de uma autorização que a captura já tinha fechado, e o `hold` caiu para 1,81, comendo a reserva de 17,60 da outra autorização. No Postgres (semente `5pfnZmVQrAB8`), o contraexemplo também teve três passos: depósito de 77,63, duas autorizações de 32,46 e 43,16 em corrida, e captura de 94% contra estorno do primeiro cartão. Ali o estorno venceu, e o lançamento da captura recusada deixou 30,51 com o comerciante que o modelo não tem. Os três passos são exatamente o que o bug precisa: dinheiro na carteira, a autorização que vai ser fechada, outra na mesma conta `hold` para o livro aceitar os dois fechamentos, e a corrida. Com a correção de volta, as duas propriedades passam. A cada push, `The_property_catches_and_shrinks_the_old_card_reference_bug` repete a prova com um decorador que regrava a referência na frente do livro e exige um contraexemplo de no máximo cinco passos com a corrida entre captura e estorno; em 40 rodadas seguidas, ele parou em três ou quatro.

Uma segunda mutação tirou o `FOR UPDATE` da leitura de saldo no `PostgresJournalStore`. A propriedade em memória passou, como devia, e a do Postgres falhou e encolheu para três passos: depósito de 111,87, autorização de 15,37 e duas reservas de 17,52 e 85,22 em corrida, que juntas passam do disponível. Sem a trava, as duas leram o mesmo saldo e as duas foram aceitas, coisa que o modelo não aceita em nenhuma ordem. É o tipo de defeito que só aparece no armazenamento real.

## O que está provado

- 45 testes unitários, entre eles 5 sequências aleatórias de 300 passos (sementes fixas) que conferem, a cada passo, balanço zero e nenhuma conta protegida negativa.
- `LedgerModelPropertyTests` compara o Ledger com um modelo de referência em sequências geradas de cartão, reserva, payout, repetição de chave, reinício e corrida, com dois tenants e duas moedas, no livro em memória e no Postgres, e encolhe a falha aos passos que a causam. Com a referência antiga do cartão de volta, ele achou o vazamento nos dois livros em três passos; sem o `FOR UPDATE`, achou no Postgres uma reserva a mais aceita. O que ele cobre e como repetir uma falha estão na seção acima.
- 19 testes de integração: 8 contra o Postgres real e 11 pela API, com token, tenant, papel e idempotência.
- A idempotência durável é provada em `DurableIdempotencyTests` (integração, 27 casos contra EventStoreDB e Postgres reais). Para cada uma das 14 escritas de dinheiro que a API alcança, o teste descarta o processo, sobe outro, repete a chamada e confere o mesmo status, o mesmo `Location` e os mesmos bytes, nenhum 409, nenhum lançamento novo e cada referência gravada uma vez só. Outro caso mata o processo antes e depois de o lançamento da captura confirmar: antes, não há chave concluída nem lançamento; depois, a chave em andamento já aponta para o lançamento. Em ambos, a repetição recebe 409 enquanto a reserva vale e, vencido o prazo, termina uma vez, com um lançamento e a resposta guardada. Os demais provam que um lançamento sob uma reserva assumida por outro pedido é desfeito, que uma falha devolve a chave sem lançamento e mantém a que tem, e que a varredura apaga só chaves concluídas vencidas, nunca uma reserva em andamento. Três casos passam pela API com um razão que segura o lançamento e depois segue normalmente. Um pedido lento, com prazo de 3 s e segurado por 6 s, mantém a chave, e a repetição vinda de outro processo recebe 409, não uma segunda execução. Um pedido ultrapassado por um processo cujo relógio já passou do prazo, e que volta depois de o outro responder e creditar a carteira de novo, responde com os bytes guardados de quem assumiu, não com o próprio saldo mais novo. E um crédito em carteira repetido com a chave fora da retenção, antes e depois da varredura, credita uma vez só com o mesmo corpo e recebe 409 `ledger.reference_reused` com outro valor. O cancelamento de depósito ficou fora da matriz, porque, pela API, um depósito só fica num estado que se pode cancelar quando o processo cai no meio da abertura.
- Em memória, `LedgerApiTests` prova que a repetição de uma captura depois da liquidação devolve os bytes da captura e que uma escrita recusada não guarda a chave. No Accounts, `MongoIdempotencyRetentionTests` confere o índice TTL, o `ExpiresAt` em data BSON e que a chave em andamento não tem expiração.
- O catálogo de tenants no razão é coberto por `LedgerTenantCatalogTests` (integração, 5 testes, 2 deles com dois casos), `TenantCatalogTests` (unitário, 4 testes, um com três casos) e `One_tenant_cannot_read_or_advance_another_tenants_payout` em `TenantBankTests`.
- A corrida entre captura e estorno do mesmo pagamento, com uma segunda autorização de 40 na mesma conta `hold`, está em `CardRaceTests`: 300 corridas no unitário e 300 no de integração, contra EventStoreDB e Postgres reais e com cada lado num processo próprio. Cada corrida confere que só um lado venceu, que a outra autorização continua com os 40 reservados e que carteira e `hold` batem com o que as partidas dizem. Antes da correção, o unitário encontrou o vazamento em 5 de 300 corridas e o de integração em 300 de 300; depois, em nenhuma. O mesmo arquivo prova a referência única, a adoção de um lançamento antigo sem evento e o replay dos streams já fechados.
- 4 regras de arquitetura: domínio puro, aplicação sem infraestrutura, contratos sem dependências nossas e nenhuma referência a outro serviço.
- As 46 operações da API passam pelo client TypeScript, e 15 delas são do Ledger.
- As células são cobertas por `LedgerCellTests` (integração, 13 testes contra o Postgres real, um banco por célula) e `CellPlacementTests` (unitário, 16 casos). O que cada um prova está em [MULTITENANCY.md](MULTITENANCY.md).
- O papel mínimo e a conferência são cobertos por `LeastPrivilegeTests` (integração, 54 casos contra o Postgres real, com banco e papel próprios em cada execução). São 25 comandos como `ledger_app` recusados com SQLSTATE 42501: `UPDATE` e `DELETE` em lançamentos e linhas, `TRUNCATE` nas três tabelas do livro, `DELETE` de saldo, troca da conta ou do tenant de um saldo, `DROP` e `DISABLE` de gatilho, `DROP` de constraint e de tabela, `CREATE TABLE`, `CREATE TEMP TABLE ledger_postings`, troca da função do gatilho, `SET session_replication_role`, `SET ROLE lab`, `DELETE` na fila de operações e na agenda de reservas, escrita na cerca de tenant e escrita em `ledger_accepted_journals`. Mesmo com `TEMPORARY` concedido de volta ao papel, um lançamento de uma linha só gravado ao lado de uma tabela temporária `ledger_postings` é recusado no commit com P0001. O `TRUNCATE` é recusado até para o dono, com P0001. O serviço inteiro roda como `ledger_app`: pela API (crédito e repetição com a mesma chave) e em cada armazenamento do razão. A migração roda duas vezes sobre um livro com dados e uma tabela alheia, mantém as linhas, converge um papel com `CREATEDB` e `GRANT ALL` para a lista exata, troca a senha (a antiga passa a falhar com 28P01, e o catálogo guarda só o verificador SCRAM) e recusa o dono e um superusuário existente. Ela também tira de um papel `NOINHERIT` a filiação em `lab`, que a checagem do catálogo apontava antes de rodar, devolve o `INHERIT`, e depois disso `SET ROLE lab` falha com 42501. Tira `TEMPORARY` de `PUBLIC` quando alguém o devolveu e recusa, em vez de ignorar, um `INSERT` e um `UPDATE` na cerca de tenant concedidos por outro papel, que o `REVOKE ALL` do dono não alcança. Uma subida como superusuário é recusada. Os testes de deriva editam o livro como superusuário: uma linha, um saldo, um saldo apagado, um lançamento sem linhas e um valor que estoura 64 bits. Cada edição aparece na conta e no lançamento certos, o item de operação abre uma vez só com prazo de 4 horas e o `verify` imprime a conta com a diferença e sai com 2. Um teste resolve o item depois de um lançamento de correção e o vê reabrir na conferência seguinte. Depois, o `repair-balances` corrige o saldo editado e recria uma linha de saldo apagada, sem tocar nas linhas, e o item resolvido não reabre mais. Outro mantém um lançamento a meio caminho numa transação aberta: a reconstrução espera, vê o lançamento quando ele confirma e não grava por cima do saldo que ele moveu. A reconstrução recusa dar saldo negativo a uma carteira e, nesse caso, não muda nada. Com uma linha de carteira editada em +7,00 e nada corrigido ainda, a reconstrução, e o `repair-balances` pelo comando, recusam com saída 1, e a carteira fica nos 100,00 que recebeu; ela também recusa uma conta cujas linhas perderam o lançamento e não cria linha de saldo para uma conta cujas linhas somam zero. O `correct-journal` é recusado ao `ledger_app` com 42501. Como dono, ele leva os +7,00 editados para a conta de suspense sem que o saldo guardado da carteira se mexa, não toca na conta `clearing`, aceita o lançamento, deixa o livro limpo, de modo que os itens resolvidos não reabrem, e recusa uma segunda execução. Quando o saldo foi editado junto com a linha em -3,00, ele devolve a carteira aos 100,00 e deixa -3,00 na conta de suspense. Ele recusa motivo vazio, lançamento inexistente, lançamento balanceado, conta que não está no lançamento, correção que deixaria uma carteira negativa e carteira com linha de outro lançamento editado, e nenhum desses casos muda nada. O `accept-journal` é recusado ao `ledger_app` com 42501, recusa motivo vazio, um lançamento que soma zero e uma referência que não existe, cala o lançamento aceito e o mostra de novo quando uma linha dele muda, mesmo quando as linhas novas formariam o mesmo texto das antigas sem o tamanho da conta na frente.
- O isolamento por tenant no Postgres é coberto por `RowLevelSecurityTests` (integração, 22 casos contra o Postgres real, com banco e papel próprios). Como `ledger_app` e sem tenant declarado, um `SELECT COUNT(*)` sem filtro devolve zero nas quatro tabelas, enquanto o dono vê as linhas. Com um tenant declarado, o mesmo `SELECT` sem filtro devolve só aquele tenant em lançamentos, linhas, saldos e fila, e na mesma conexão, depois do commit, volta a devolver zero. Seis escritas para outro tenant são recusadas pelo Postgres com 42501 e a mensagem da política, mesmo com o tenant alheio escrito no próprio comando: lançamento, saldo e item de operação do outro tenant, linha na conta do outro tenant, linha da própria conta no lançamento do outro tenant e item próprio passado para o outro tenant. Um `UPDATE` de saldo e de item mirando o outro tenant não alcança linha nenhuma. Cada armazenamento do serviço funciona para três tenants e enxerga só o tenant da chamada, a conferência encontra os três sem divergência, e a API credita e lê extrato como `ledger_app` em `uk` e em `us`. A migração liga tudo sobre um livro com dados e sem registro, preenche o registro com o tenant de um lançamento e o de um item de fila, e roda duas vezes sem mudar nada. Oito formas de enfraquecer a proteção aparecem na checagem do catálogo: desligar, tirar o `FORCE`, trocar o `USING` ou o `WITH CHECK` por `true`, inverter a comparação (`<>` e `IS DISTINCT FROM`), tirar do `WITH CHECK` das linhas o `EXISTS` no lançamento e acrescentar uma política aberta. A migração conserta as sete primeiras e recusa a última. Outro teste lê de volta as quatro políticas de um banco migrado e encontra exatamente o texto que a checagem espera, e `RowSecurityPolicyTests` (unidade, 14 casos) compara esse texto com dez versões enfraquecidas, do jeito que o Postgres as imprime. Um dono que não é superusuário, com `CREATEROLE` e dono do próprio banco, migra um banco novo, fica ele mesmo sem ver as linhas por causa do `FORCE` e, na segunda execução, preenche o registro com o tenant de um item de fila que ele gravou, o que só tirar o `FORCE` antes deixa enxergar. Os três comandos do dono se recusam a rodar com esse dono, com saída 1, antes de ler qualquer coisa. Em `ReconciliationTests`, o item de outro tenant some também na fila em memória.
- `BookIntegrityTests` (unitário, 38 casos) cobre a abertura dos itens por conta, por lançamento e por célula, a reabertura de um item resolvido, o horário da conferência, as recusas do `migrate`, do `repair-balances`, do `correct-journal` e do `accept-journal`, o texto do item, que diz que um lançamento feito pelo serviço não limpa a divergência e indica o `correct-journal` antes do `repair-balances`, o verificador SCRAM, idêntico ao que o próprio Postgres 16 guarda para a mesma senha e o mesmo sal, e a saída do `verify`, inclusive no singular e para um lançamento que ficou sem linhas. Cada garantia do papel e da conferência foi conferida quebrando o código de propósito (sem o gatilho de `TRUNCATE`, sem o `REVOKE ALL`, com `UPDATE` na tabela inteira de saldos, sem o limite de 64 bits, sem a trava da subida, sem o `search_path` fixo, sem a revogação de `TEMPORARY` e sem a checagem dela, sem a revogação das filiações e sem a checagem delas, sem o `INHERIT`, sem a comparação com a lista de permissões, com a conferência ignorando o aceite ou ignorando o hash das linhas, com a reconstrução sem `UPDATE`, sem a trava `SHARE` e sem a recusa do saldo negativo, com a reconstrução ignorando um lançamento editado sem correção, com a linha de saldo zero criada de novo, com a correção mantendo um saldo editado junto com a linha, com a correção movendo o saldo guardado pelo próprio valor, como faz um lançamento do serviço, sem a checagem de que a conta está no lançamento, sem a checagem de outros lançamentos editados, sem a recusa de um lançamento já aceito, com o hash das linhas sem o tamanho da conta, com o verificador trocado e com `INSERT` concedido na tabela de aceites, entre outras), e o teste correspondente falhou em cada caso.
- No CI, o job de contratos sobe o razão como `ledger_app`, roda contra ele o smoke do client tipado (crédito, depósito, cartão e repetição), roda a migração de novo sobre o livro com dados e exige um `make ledger-verify` limpo.
- O `PostgresJournalStore` e a agenda de reservas também rodam sob corrida em `LabPathsUnderConcurrencyTests` (integração, 8 testes, cada um num schema próprio). Foi ali que apareceu um defeito real: quando a mesma referência chegava muitas vezes ao mesmo tempo, cada chamada repetida segurava uma conexão e pedia outra para ler o lançamento que já existia, por isso 30 repetições com um pool de 20 esgotavam o pool e falhavam depois de 15 segundos. Agora a conexão é devolvida antes da leitura, e o teste confere que exatamente uma das 30 grava e as outras 29 voltam como duplicata. O porquê de cada trava está em [NIVEIS-DE-ISOLAMENTO.md](NIVEIS-DE-ISOLAMENTO.md).

## O que não está provado

- A divisão de papéis ainda não rodou na VPS. O deploy a aplica na próxima execução, e como a VPS não roda o razão, lá o job só prepara as tabelas, os gatilhos e o papel.
- A row level security do razão ainda não rodou na VPS, que nem roda o razão; o job de migração a aplica no próximo deploy, sobre o banco com dados. Ela vale só para as quatro tabelas de dinheiro e de fila: a agenda de reservas, as chaves de idempotência, as cercas de tenant e os lançamentos aceitos continuam isolados só pelo filtro da consulta. As células, o Kubernetes e o Bicep criam o schema na subida e não ligam a política, e a réplica de leitura nunca foi testada com ela. Os comandos do dono (`repair-balances`, `correct-journal` e `accept-journal`) precisam de um dono que passe por cima da política, como o superusuário dos contêineres: com um dono comum, o `FORCE` esconderia as linhas e a reconstrução não acharia nada a fazer, por isso eles se recusam com saída 1 quando o dono não é superusuário nem `BYPASSRLS`. As chamadas de mudança de célula (exportação, importação, ids dos lançamentos, cerca e as contagens do checksum) não declaram tenant, o que só funciona porque as células nunca ligam a política. Depois que a migração roda, um razão que não declara o tenant, como uma imagem antiga durante um deploy gradual, recebe 42501 em toda escrita e leituras vazias: ele falha fechado e não corrompe nada, mas só o `depends_on` do Compose põe a migração antes da imagem nova, e o Kubernetes e o Bicep nem rodam essa migração. A conferência como `ledger_app` só visita tenants do registro, então um tenant cujas linhas foram todas gravadas por fora do serviço só aparece quando o dono roda o `verify`. Pelo mesmo motivo, a conferência como `ledger_app` não vê a linha de um tenant que aponta para o lançamento de outro, que só uma escrita por fora do serviço consegue criar, já que a política a recusa ao serviço. Cada chamada agora gasta uma ida a mais ao banco para declarar o tenant, e esse custo não foi medido.
- Os outros serviços (transferências, a busca de extrato do Accounts e o checkout) continuam conectando como `lab`, superusuário, no mesmo banco `ledger`. Um superusuário passa por cima de qualquer permissão e pode desligar os gatilhos, e contra isso só existe a conferência diária, que detecta mas não impede.
- A migração revoga `TEMPORARY` no banco inteiro de `PUBLIC`. No banco `ledger`, todos os outros serviços conectam como `lab`, que é superusuário e não depende disso, mas um papel comum novo nesse banco que precise de tabela temporária vai precisar de um `GRANT TEMPORARY` explícito.
- O `repair-balances` trava as três tabelas do livro durante a reconstrução, e nenhuma escrita do razão anda nesse intervalo. Ele nunca rodou com volume grande. O `correct-journal` tira a diferença da conta que o dono indica. Ele recusa a conta errada quando a edição deixou rastro, ou seja, quando outra conta do lançamento diverge exatamente pela diferença, mas quando a linha e o saldo foram editados juntos não sobra divergência que aponte a conta, e aí ele confia no dono: se o dono indicar a linha errada, o dinheiro vai para a conta errada. O mesmo vale quando duas edições se sobrepõem na mesma conta. O `accept-journal` não confere nada sobre dinheiro, e o motivo dele é texto livre que só o dono grava. Ainda não existe regra para o destino de um valor que ficou numa conta de suspense.
- Uma edição coerente, que muda a linha e o saldo juntos e mantém o lançamento somando zero (trocar a conta de destino, por exemplo), não aparece na conferência. Uma edição que passa dinheiro de uma linha para outra do mesmo lançamento, mantendo a soma zero mas sem mexer nos saldos, aparece como divergência, e o `repair-balances` confiaria nas linhas; nesse caso o roteiro depende de o dono confirmar as linhas antes, e o mesmo vale para um lançamento apagado junto com todas as linhas. Isso fica para a fase 2 do item, com encadeamento por hash por tenant e auditoria encadeada da equipe.
- O Kubernetes, o Bicep e as células continuam criando o schema na subida, como dono, e o `migrate`, o `repair-balances`, o `correct-journal` e o `accept-journal` recusam células. Um aceite não viaja com o tenant numa migração de célula. A réplica de leitura (`Postgres:ReplicaConnectionString`) usa o usuário que for configurado.
- A conferência diária roda em toda réplica do serviço. O id do item evita duplicata, mas o trabalho se repete, e ela nunca foi medida com volume grande: lê todas as linhas numa transação só.
- No teste de propriedade, os eventos e as chaves de idempotência ficam em memória mesmo no perfil do Postgres, os comandos entram pela camada de aplicação e não pela API, e o reinício acontece entre passos, nunca no meio de um comando. O modelo não gera depósito a prazo, recompensa, células nem catálogo com moeda proibida. O encolhimento é guloso: o contraexemplo não tem passo sobrando, mas pode não ser o menor que existe. O agendamento noturno só passa a valer depois do merge; até aqui, o workflow rodou pelo pull request, um minuto por livro.
- Pode sobrar um lançamento órfão: se o processo cai depois de postar e antes do evento, e ninguém tenta de novo, fica um lançamento sem evento. Quem vai encontrá-lo é a conciliação da Fase 16.
- Com células, a tabela `ledger_idempotency` fica no banco de controle e o lançamento em outro banco, então a chave e o lançamento não estão na mesma transação. O `PostgresJournalStore` de cada célula não grava a referência na chave, e o que vale para elas é a referência do lançamento. A demo e os contêineres rodam sem células.
- A morte do processo nos testes de idempotência é simulada: o lançamento para num ponto escolhido e nunca volta, e o teste sobe outro processo. O dono ultrapassado também é simulado, por um segundo processo com o relógio além do prazo, e não por uma pausa real nem por uma conexão perdida. Nenhum teste repete um webhook do banco depois de um reinício: o webhook ainda passa pelo `IdempotentCommandHandler` em memória e se protege só pelo id do evento do banco e pela referência do lançamento, o que os testes de webhook cobrem num processo só. Nenhum teste mata um processo de verdade no meio da transação, e a varredura nunca rodou com volume grande nem por 30 dias de verdade (o teste muda o relógio).
- Há um servidor Postgres só, sem réplica, sem backup testado e sem teste de carga. As células foram testadas como bancos (e schemas) do mesmo servidor, e a demo e os contêineres rodam sem células.
- As células cobrem só os lançamentos. Os streams dos agregados, a fila de operações e a tabela de idempotência continuam compartilhados, e a migração congela o tenant durante a cópia inteira, sem medição com volume grande.
- A corrida entre captura e estorno do cartão roda 300 vezes em memória e 300 vezes contra EventStoreDB e Postgres reais, mas o caminho em que o perdedor grava o evento do vencedor antes dele depende do escalonamento e nenhum teste o força de forma determinística. A adoção de um lançamento na referência antiga foi testada só em memória.
- Na reserva de fundos, as duas instâncias do teste são dois contêineres de serviços no mesmo processo, não réplicas em máquinas diferentes. Os relógios de réplicas diferentes não foram medidos, e uma réplica atrasada pode aceitar uma captura depois do prazo, até o tamanho do atraso. Também não houve medição sob carga nem com muitas reservas vencendo ao mesmo tempo. Sem Postgres, a agenda fica em memória e não sobrevive a um reinício, e nada disso foi implantado na demo pública.
- Não há juros, IOF, câmbio nem tarifas. Um tenant pode ter mais de uma moeda permitida, mas não existe conversão entre elas, e a recompensa é um valor fixo definido na abertura.
- O comerciante é só um nome numa conta. Quem de fato paga a recompensa e quando o dinheiro chega fica por conta do banco simulado (Fase 15) e da rede de cartão (Fase 19).
