# Glossary: English and Português

Use this page to look up any domain or pattern term from the repository documents. Each term appears in English and in Portuguese, with a one-line plain explanation in each language and the document where it's used. The paths in the last column point to Portuguese documents under `docs/` (they exist today), and the English versions, where there are any, live in `docs/en/`.

To use it, say the English term, and if the other person asks what it means, give the plain explanation as your one-line answer. The Portuguese columns are there for revising in Portuguese.

Every table has the same columns: English term, Termo em português, Plain explanation (EN), Explicação simples (PT) and Where in the repo.

## 1. Event sourcing and CQRS

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| Event sourcing | Event sourcing (fonte de eventos) | Store every change as an event and never overwrite; the current state is the sum of the events. | Guarda cada mudança como um evento e nunca sobrescreve; o estado atual é a soma dos eventos. | `docs/CONCEITOS.md`, `docs/ARQUITETURA.md` |
| Event | Evento | An immutable fact that already happened, such as "money deposited". | Um fato imutável que já aconteceu, como "dinheiro depositado". | `docs/CONCEITOS.md` |
| Event store | Event store (banco de eventos) | A database built to append events in order and read them back; here EventStoreDB. | Um banco feito para acrescentar eventos em ordem e lê-los de volta; aqui, o EventStoreDB. | `docs/CONCEITOS.md`, `docs/ARQUITETURA.md` |
| Stream | Stream (fluxo de eventos) | The ordered list of events of one entity, named like `account-123`. | A lista ordenada dos eventos de uma entidade, com nome como `account-123`. | `docs/CONCEITOS.md` |
| Aggregate | Agregado | The group of data and rules that is changed as one unit; one aggregate has one stream. | O conjunto de dados e regras que muda como uma unidade; cada agregado tem um stream. | `docs/ARQUITETURA.md`, `docs/CONCEITOS.md` |
| Command | Comando | A request to do something, such as "withdraw 10"; it may be refused. | Um pedido para fazer algo, como "sacar 10"; pode ser recusado. | `docs/ARQUITETURA.md` |
| CQRS | CQRS (separação de comando e consulta) | Use one model to write and a different one to read. | Usa um modelo para escrever e outro, diferente, para ler. | `docs/CONCEITOS.md`, `docs/ARQUITETURA.md` |
| Projection | Projeção | A consumer that listens to events and builds a view that is easy to read. | Um consumidor que escuta os eventos e monta uma visão fácil de ler. | `docs/CONCEITOS.md`, `docs/DUAL-WRITE.md` |
| Read model | Modelo de leitura | The database the screens read from, filled by projections; it can be deleted and rebuilt. | O banco de onde as telas leem, preenchido por projeções; pode ser apagado e reconstruído. | `docs/CONCEITOS.md`, `docs/ARQUITETURA.md` |
| Snapshot | Snapshot (retrato do estado) | A saved picture of the state at event N so loading starts there; it is a cache, not the truth. | Um retrato salvo do estado no evento N, para carregar a partir dele; é cache, não a verdade. | `docs/CONCEITOS.md` |
| Upcasting | Upcasting (atualização de versão do evento) | Upgrade an old event to the current version when it is read, without rewriting history. | Sobe um evento antigo para a versão atual na leitura, sem reescrever o histórico. | `docs/HARDENING.md` |
| Replay | Replay (reprocessamento) | Read the events again from the start to rebuild a view or fix a rule. | Ler os eventos de novo desde o início para reconstruir uma visão ou corrigir uma regra. | `docs/CONCEITOS.md`, `docs/HARDENING.md` |
| Time travel | Consulta no tempo | Ask what the state was at a past moment, answered from the events (`balance-at`). | Perguntar qual era o estado em um momento passado, respondido pelos eventos (`balance-at`). | `docs/DEPLOY.md` |
| Optimistic concurrency (expected revision) | Concorrência otimista (revisão esperada) | When writing, say which version you expect; if someone else wrote first, the write fails and you retry. | Ao gravar, informa-se a versão esperada; se alguém gravou antes, a escrita falha e tenta-se de novo. | `docs/ARQUITETURA.md`, `docs/CONCEITOS.md` |
| Checkpoint | Checkpoint (ponto de retomada) | The position a consumer has already processed, saved so it can resume after a restart. | A posição que um consumidor já processou, salva para retomar depois de um reinício. | `docs/DUAL-WRITE.md`, `docs/CONCEITOS.md` |
| Subscription | Assinatura (subscription) | A live feed of new events from the event store to a consumer. | Um fluxo ao vivo de eventos novos do event store para um consumidor. | `docs/DUAL-WRITE.md` |
| Eventual consistency | Consistência eventual | Different stores may disagree for a short time, and they converge. | Bancos diferentes podem discordar por pouco tempo e depois convergem. | `docs/CONCEITOS.md` |
| Tolerant reader | Leitor tolerante | A reader that still understands old events that lack a newer field. | Um leitor que ainda entende eventos antigos que não têm um campo mais novo. | `docs/MULTITENANCY.md` |
| Crypto-shredding | Crypto-shredding (apagar destruindo a chave) | Encrypt personal data with a per-person key; deleting the key makes the data unreadable everywhere. | Cifra o dado pessoal com uma chave por pessoa; apagar a chave deixa o dado ilegível em todo lugar. | `docs/HARDENING.md` |

## 2. Messaging and reliability

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| Idempotency key | Chave de idempotência | A unique id sent with a write so repeating it does not repeat the effect. | Um id único enviado com a escrita para que repeti-la não repita o efeito. | `docs/ARQUITETURA.md`, `docs/LIMITES-E-DEGRADACAO.md` |
| Idempotent consumer | Consumidor idempotente | A consumer that can see the same message twice and still produce the effect once. | Um consumidor que pode receber a mesma mensagem duas vezes e produzir o efeito uma só vez. | `docs/DUAL-WRITE.md` |
| Outbox | Outbox (caixa de saída) | A table written in the same transaction as the business data, from which messages are sent later. | Uma tabela gravada na mesma transação do dado de negócio, da qual as mensagens saem depois. | `docs/DUAL-WRITE.md`, `docs/SAGA-CHECKOUT.md` |
| Inbox | Inbox (caixa de entrada) | A record of message ids already processed, used to ignore duplicates. | Um registro dos ids de mensagem já processados, usado para ignorar duplicatas. | `docs/DUAL-WRITE.md` |
| Dual write | Escrita dupla (dual write) | Writing to two places with no shared transaction, so a crash can leave them different. | Gravar em dois lugares sem transação em comum; uma queda pode deixá-los diferentes. | `docs/DUAL-WRITE.md` |
| At-least-once delivery | Entrega ao menos uma vez | A message is never lost but may arrive more than once. | A mensagem nunca se perde, mas pode chegar mais de uma vez. | `docs/DUAL-WRITE.md`, `docs/MENSAGERIA.md` |
| Relay | Relay (retransmissor do outbox) | A small worker that reads the outbox and publishes to the broker. | Um processo pequeno que lê o outbox e publica no broker. | `docs/DUAL-WRITE.md` |
| CDC (change data capture) | CDC (captura de mudanças) | A tool, here Debezium, that reads the database log and publishes each change. | Uma ferramenta, aqui o Debezium, que lê o log do banco e publica cada mudança. | `docs/DUAL-WRITE.md` |
| Dead letter queue (DLQ) | Fila de mensagens mortas | Where a message goes after it failed all its attempts, so the next one can proceed. | Para onde a mensagem vai depois de falhar em todas as tentativas, para a próxima seguir. | `docs/MENSAGERIA.md`, `docs/HARDENING.md` |
| Poison message | Mensagem envenenada | A message that always fails when processed. | Uma mensagem que falha sempre que é processada. | `docs/DUAL-WRITE.md`, `docs/MENSAGERIA.md` |
| Message broker | Broker de mensagens | The system that carries messages between services, such as Kafka. | O sistema que leva mensagens entre serviços, como o Kafka. | `docs/MENSAGERIA.md` |
| Partition | Partição | A slice of a Kafka topic; order is kept inside one partition. | Uma fatia de um tópico do Kafka; a ordem se mantém dentro de uma partição. | `docs/MENSAGERIA.md` |
| Consumer group | Grupo de consumidores | Instances of one service that share a topic's partitions; each group gets its own copy. | Instâncias de um serviço que dividem as partições de um tópico; cada grupo recebe a sua cópia. | `docs/MENSAGERIA.md` |
| Offset commit | Confirmação de offset | Telling Kafka how far a consumer has read; here done only after the work succeeded. | Avisar o Kafka até onde o consumidor leu; aqui só depois de o trabalho dar certo. | `docs/MENSAGERIA.md` |
| Consumer lag | Atraso de consumidor (lag) | How many messages a consumer group has not yet confirmed. | Quantas mensagens um grupo de consumidores ainda não confirmou. | `docs/LAG-KAFKA.md` |
| Peek-lock | Peek-lock (bloqueio na leitura) | A Service Bus style read: the message is locked, then completed or given back. | Uma leitura no estilo Service Bus: a mensagem é trancada e depois concluída ou devolvida. | `docs/MENSAGERIA.md` |
| Correlation id | Id de correlação | One id carried across services and messages to follow a single request. | Um id que atravessa serviços e mensagens para seguir um único pedido. | `docs/OBSERVABILIDADE.md`, `docs/SAGA-CHECKOUT.md` |
| Hot read cache | Cache de leitura quente | A short-lived cache of recent reads, here in Redis, in front of the read model. | Um cache de curta duração das leituras recentes, aqui no Redis, na frente do modelo de leitura. | `docs/CACHE-QUENTE.md` |
| TTL (time to live) | TTL (tempo de vida) | How long an entry is kept before it is deleted automatically. | Quanto tempo um registro é mantido antes de ser apagado sozinho. | `docs/CACHE-QUENTE.md`, `docs/SEGURANCA-IDENTIDADE.md` |

## 3. Sagas and workflow

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| Saga | Saga | A business process made of several local steps across services, with undo steps if one fails. | Um processo de negócio feito de vários passos locais entre serviços, com passos de desfazer se um falha. | `docs/CONCEITOS.md`, `docs/SAGA-CHECKOUT.md` |
| Orchestration | Orquestração | One coordinator tells each service what to do next. | Um coordenador diz a cada serviço o que fazer em seguida. | `docs/ORQUESTRACAO-VS-COREOGRAFIA.md` |
| Choreography | Coreografia | No coordinator: each service reacts to events and knows its own part. | Sem coordenador: cada serviço reage a eventos e conhece o seu papel. | `docs/ORQUESTRACAO-VS-COREOGRAFIA.md`, `docs/SAGA-CHECKOUT.md` |
| Compensation | Compensação | A new action that cancels the effect of an earlier one, because events cannot be undone. | Uma ação nova que anula o efeito de uma anterior, porque evento não se desfaz. | `docs/CONCEITOS.md`, `docs/DEMO.md` |
| Compensable step | Passo compensável | A saga step that can still be undone; it sits before the pivot. | Um passo da saga que ainda pode ser desfeito; fica antes do pivô. | `docs/CONCEITOS.md` |
| Pivot | Pivô (ponto sem volta) | The step after which the saga no longer goes back, such as the payment. | O passo depois do qual a saga não volta mais, como o pagamento. | `docs/CONCEITOS.md` |
| Retryable step | Passo repetível | A step after the pivot: it is retried or escalated to a person, never undone. | Um passo depois do pivô: é repetido ou passado a uma pessoa, nunca desfeito. | `docs/CONCEITOS.md` |
| State machine | Máquina de estados | A set of states and the only allowed moves between them. | Um conjunto de estados e as únicas passagens permitidas entre eles. | `docs/PROVEDORES.md`, `docs/LEDGER.md` |
| Single point of failure (SPOF) | Ponto único de falha | One part whose failure stops the whole system, a known risk of an orchestrator. | Uma parte cuja falha para o sistema todo, um risco conhecido do orquestrador. | `docs/CONCEITOS.md` |
| Backpressure and admission control | Contrapressão e controle de admissão | Refuse new work quickly when the system is already too busy, instead of queuing forever. | Recusar trabalho novo logo quando o sistema já está sobrecarregado, em vez de enfileirar sem fim. | `docs/CARGA.md` |

## 4. Money, ledger and operations

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| Minor units | Unidade menor (centavos, pence) | Money stored as a whole number of the smallest coin unit, never as a decimal. | Dinheiro guardado como número inteiro da menor unidade da moeda, nunca como decimal. | `docs/LEDGER.md`, `AGENTS.md` |
| Money (value object) | Money (objeto de valor) | An amount in minor units together with its currency; two currencies never add up. | Um valor em unidade menor junto com a sua moeda; duas moedas nunca se somam. | `docs/DINHEIRO.md`, `src/BuildingBlocks/Lab.SharedKernel/Money.cs` |
| Currency exponent | Expoente da moeda | How many decimal places the minor unit has: 2 for BRL, 0 for JPY, 3 for KWD (ISO 4217). | Quantas casas decimais a unidade menor tem: 2 no BRL, 0 no JPY, 3 no KWD (ISO 4217). | `docs/DINHEIRO.md` |
| Allocation | Rateio | Splitting an amount into parts or by ratios so the parts add up exactly to the total. | Dividir um valor em partes ou por proporções de modo que as partes somem exatamente o total. | `docs/DINHEIRO.md` |
| Double-entry ledger | Razão em partidas dobradas | A book where every movement is recorded twice, as a debit and a credit that cancel out. | Um livro em que todo movimento é lançado duas vezes, um débito e um crédito que se anulam. | `docs/RAZAO.md`, `docs/LEDGER.md` |
| Journal (journal entry) | Lançamento | One group of ledger lines that sums to zero. | Um grupo de linhas do razão cuja soma é zero. | `docs/LEDGER.md`, `docs/RAZAO.md` |
| Chart of accounts | Plano de contas | The list of ledger accounts and what each one means. | A lista das contas do razão e o que cada uma significa. | `docs/RAZAO.md` |
| Trial balance | Balancete | A check that total debits equal total credits, so the books close. | Uma conferência de que o total de débitos é igual ao total de créditos, ou seja, os livros fecham. | `docs/RAZAO.md`, `docs/LEDGER.md` |
| Reconciliation | Conciliação | Comparing our books with the bank's statement and flagging every difference. | Comparar os nossos livros com o extrato do banco e apontar cada diferença. | `docs/OPERACOES.md`, `docs/RAZAO.md` |
| Ops item | Item de operação | A tracked case with an owner and a deadline, opened when something does not match. | Um caso acompanhado, com dono e prazo, aberto quando algo não bate. | `docs/OPERACOES.md` |
| Clearing account | Conta de compensação (clearing) | A holding account for money that is between two parties, such as the bank and us. | Uma conta de passagem para dinheiro que está entre duas partes, como o banco e nós. | `docs/LEDGER.md`, `docs/OPERACOES.md` |
| Hold (card hold) | Retenção (reserva do cartão) | An amount set aside for a card purchase without spending it yet. | Um valor separado para uma compra no cartão sem gastá-lo ainda. | `docs/LEDGER.md`, `docs/CARTOES-REDE.md` |
| Authorization, capture, settlement | Autorização, captura e liquidação | The three card steps: reserve the amount, take the final amount, then move the money. | Os três passos do cartão: reservar o valor, cobrar o valor final e então mover o dinheiro. | `docs/LEDGER.md`, `docs/CARTOES-REDE.md` |
| Term deposit | Depósito a prazo | Money locked for a fixed time; here it also pays a merchant-funded reward upfront. | Dinheiro travado por um prazo; aqui também paga uma recompensa à vista, financiada pelo comerciante. | `docs/LEDGER.md` |
| Payout | Repasse (payout) | A transfer of money out to an external bank. | Uma transferência de dinheiro para um banco externo. | `docs/LEDGER.md`, `docs/BANCO-SIMULADO.md` |
| Append-only | Somente acréscimo (append-only) | Data can be added but never edited or deleted; a fix is a new compensating entry. | Dados podem ser acrescentados, nunca editados nem apagados; a correção é um lançamento novo. | `docs/LEDGER.md`, `AGENTS.md` |

## 5. Multi-tenancy, limits and resilience

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| Tenant | Tenant (inquilino, banco parceiro) | One customer organization of the platform, such as one partner bank, with its own data. | Uma organização cliente da plataforma, como um banco parceiro, com os seus próprios dados. | `docs/MULTITENANCY.md` |
| Multi-tenancy | Multi-tenancy (multilocação) | One platform serving many tenants while keeping their data apart. | Uma plataforma que atende vários tenants mantendo os dados separados. | `docs/MULTITENANCY.md` |
| Noisy neighbor | Vizinho barulhento | One tenant using so much capacity that others slow down. | Um tenant que usa tanta capacidade que os outros ficam lentos. | `docs/LIMITES-E-DEGRADACAO.md` |
| Bulkhead | Antepara (bulkhead) | A cap on how much of one resource can be used at once, so one overload does not sink everything. | Um teto de quanto de um recurso pode ser usado ao mesmo tempo, para uma sobrecarga não afundar tudo. | `docs/LIMITES-E-DEGRADACAO.md`, `docs/ORGANIZACAO-DO-CODIGO.md` |
| Circuit breaker | Disjuntor (circuit breaker) | After several failures, stop calling a dependency for a short time instead of waiting on it. | Depois de várias falhas, para de chamar uma dependência por um tempo em vez de esperar por ela. | `docs/BANCO-SIMULADO.md`, `docs/CACHE-QUENTE.md` |
| Rate limit | Limite de taxa | A cap on how many requests one caller may make in a time window; over it, HTTP 429. | Um teto de quantas requisições um chamador pode fazer numa janela de tempo; acima dele, HTTP 429. | `docs/LIMITES-E-DEGRADACAO.md`, `docs/SEGURANCA-IDENTIDADE.md` |
| Graceful degradation | Degradação graciosa | When a dependency fails, keep serving what still works instead of failing everything. | Quando uma dependência falha, continuar atendendo o que ainda funciona em vez de falhar tudo. | `docs/LIMITES-E-DEGRADACAO.md` |
| Fail closed | Falha fechada | When a safety check cannot run, refuse the request instead of letting it pass. | Quando uma checagem de segurança não consegue rodar, recusar o pedido em vez de deixá-lo passar. | `docs/SEGURANCA-IDENTIDADE.md`, `docs/BFF.md` |
| Retry-After | Retry-After (espere para tentar de novo) | An HTTP header telling the caller how many seconds to wait before trying again. | Um cabeçalho HTTP que diz ao chamador quantos segundos esperar antes de tentar de novo. | `docs/LIMITES-E-DEGRADACAO.md` |

## 6. Identity, web and security

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| BFF (backend for frontend) | BFF (backend para o front) | A server on the same origin as the web app that holds the tokens, so the browser never sees them. | Um servidor na mesma origem do app web que guarda os tokens, para que o navegador nunca os veja. | `docs/BFF.md` |
| CSRF (cross-site request forgery) | CSRF (falsificação de requisição entre sites) | An attack where another site makes your browser send a request with your cookie. | Um ataque em que outro site faz o seu navegador enviar uma requisição com o seu cookie. | `docs/BFF.md`, `docs/SEGURANCA-WEB.md` |
| HttpOnly cookie | Cookie HttpOnly | A cookie that page JavaScript cannot read, so an injected script cannot steal it. | Um cookie que o JavaScript da página não consegue ler, então um script injetado não o rouba. | `docs/BFF.md`, `docs/SEGURANCA-WEB.md` |
| SameSite=Strict | SameSite=Strict | A cookie setting that stops the browser from sending the cookie on requests started by other sites. | Uma configuração que impede o navegador de enviar o cookie em requisições iniciadas por outros sites. | `docs/BFF.md` |
| XSS (cross-site scripting) | XSS (injeção de script) | An attack that runs the attacker's script inside your page. | Um ataque que executa o script do atacante dentro da sua página. | `docs/SEGURANCA-WEB.md`, `docs/BFF.md` |
| CSP (content security policy) | CSP (política de segurança de conteúdo) | A header that tells the browser which sources of scripts and styles are allowed. | Um cabeçalho que diz ao navegador de quais origens scripts e estilos são permitidos. | `docs/SEGURANCA-WEB.md` |
| JWT (JSON Web Token) | JWT (token web em JSON) | A signed token that carries claims such as who the user is and their role. | Um token assinado que leva informações como quem é o usuário e o seu papel. | `docs/AUTENTICACAO.md` |
| Access token | Token de acesso | A short-lived token (5 minutes here) that proves who is calling. | Um token de vida curta (5 minutos aqui) que prova quem está chamando. | `docs/AUTENTICACAO.md` |
| Rotating refresh token | Refresh token rotativo | A longer-lived, one-time-use token that is swapped for a new pair; a reused one revokes the family. | Um token de vida mais longa e de uso único, trocado por um par novo; um token reusado revoga a família. | `docs/SEGURANCA-IDENTIDADE.md` |
| Token revocation | Revogação de token | Marking a token as no longer valid before it expires, for example at logout. | Marcar um token como inválido antes de ele expirar, por exemplo no logout. | `docs/SEGURANCA-IDENTIDADE.md` |
| Silent refresh | Renovação silenciosa | Renewing the access token in the background so the user is not interrupted. | Renovar o token de acesso em segundo plano para o usuário não ser interrompido. | `docs/BFF.md` |
| Session fixation | Fixação de sessão | An attack that makes you use a session id the attacker already knows; avoided by changing the id at login. | Um ataque que faz você usar um id de sessão que o atacante já conhece; evitado trocando o id no login. | `docs/BFF.md` |
| TOTP (time-based one-time password) | TOTP (senha de uso único por tempo) | The 6-digit code of an authenticator app, valid for about 30 seconds. | O código de 6 dígitos de um app autenticador, válido por cerca de 30 segundos. | `docs/AUTENTICACAO.md` |
| PBKDF2 | PBKDF2 (derivação de chave por senha) | A slow hashing method used to store passwords safely. | Um método lento de hash usado para guardar senhas com segurança. | `docs/AUTENTICACAO.md` |
| Account enumeration | Enumeração de contas | Finding out which e-mails have an account from the differences in the answers. | Descobrir quais e-mails têm conta pelas diferenças nas respostas. | `docs/SEGURANCA-IDENTIDADE.md` |
| RBAC (role-based access control) | RBAC (controle de acesso por papéis) | Permissions given by role, such as customer, operator or admin. | Permissões dadas por papel, como cliente, operador ou administrador. | `docs/MULTITENANCY.md`, `docs/AUTENTICACAO.md` |
| Keycloak | Keycloak | An open-source identity server that issues tokens; here a second accepted token issuer. | Um servidor de identidade de código aberto que emite tokens; aqui, um segundo emissor aceito. | `docs/MULTITENANCY.md` |
| JWKS | JWKS (conjunto de chaves públicas) | A published list of public keys used to check a token's signature. | Uma lista publicada de chaves públicas usadas para conferir a assinatura de um token. | `docs/MULTITENANCY.md`, `docs/AUTENTICACAO.md` |
| HMAC signature | Assinatura HMAC | A code computed from a secret and the message, to prove the message is genuine and unchanged. | Um código calculado a partir de um segredo e da mensagem, para provar que ela é genuína e não mudou. | `docs/BANCO-SIMULADO.md`, `docs/PROVEDORES.md` |
| Webhook | Webhook | A call that another system makes to us to tell us something happened. | Uma chamada que outro sistema faz para nós para avisar que algo aconteceu. | `docs/BANCO-SIMULADO.md`, `docs/PROVEDORES.md` |
| Hash-chained audit log | Registro de auditoria encadeado por hash | A log where each entry stores the hash of the previous one, so editing or reordering breaks the chain. | Um registro em que cada entrada guarda o hash da anterior, então editar ou reordenar quebra a cadeia. | `docs/AGENTES.md` |
| Secret scan | Varredura de segredos | A check that looks for passwords and keys committed by mistake. | Uma checagem que procura senhas e chaves enviadas por engano ao repositório. | `docs/AGENTES.md`, `AGENTS.md` |

## 7. Real time

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| SSE (Server-Sent Events) | SSE (eventos enviados pelo servidor) | One long HTTP response where the server pushes small text events to the browser. | Uma resposta HTTP longa em que o servidor empurra pequenos eventos de texto para o navegador. | `docs/TEMPO-REAL.md` |
| Heartbeat | Heartbeat (sinal de vida) | A small periodic message that shows the connection is still alive. | Uma pequena mensagem periódica que mostra que a conexão ainda está viva. | `docs/TEMPO-REAL.md` |
| Last-Event-ID | Last-Event-ID | A header the client sends on reconnect so the server resumes from the last event seen. | Um cabeçalho que o cliente envia ao reconectar para o servidor retomar do último evento visto. | `docs/TEMPO-REAL.md` |
| Polling | Polling (consulta repetida) | Asking the server again and again for news; kept here as the plan B. | Perguntar ao servidor de novo e de novo se há novidade; mantido aqui como plano B. | `docs/TEMPO-REAL.md` |
| Pub/Sub | Pub/Sub (publicação e assinatura) | A way to send a message to every subscriber, here through Redis. | Um jeito de enviar uma mensagem a todos os assinantes, aqui pelo Redis. | `docs/TEMPO-REAL.md`, `docs/CACHE-QUENTE.md` |

## 8. Fintech and providers

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| KYC (know your customer) | KYC (conheça seu cliente) | Checking who a person is before opening an account. | Verificar quem a pessoa é antes de abrir uma conta. | `docs/PROVEDORES.md` |
| KYB (know your business) | KYB (conheça sua empresa) | The same check for a company, including who owns it. | A mesma verificação para uma empresa, inclusive quem são os donos. | `docs/PROVEDORES.md` |
| BaaS (banking as a service) | BaaS (banco como serviço) | A provider that offers bank accounts and payments through an API. | Um provedor que oferece contas bancárias e pagamentos por API. | `docs/BANCO-SIMULADO.md` |
| Core banking | Core banking (sistema central do banco) | The system that holds accounts and balances at a bank. | O sistema que guarda contas e saldos em um banco. | `docs/BANCO-SIMULADO.md` |
| Open banking | Open banking (sistema financeiro aberto) | Reading a customer's accounts at other banks with their permission, through an API. | Ler as contas de um cliente em outros bancos, com a permissão dele, por meio de uma API. | `docs/PROVEDORES.md` |
| PSP (payment service provider) | PSP (provedor de serviços de pagamento) | A company that processes payments, such as card charges. | Uma empresa que processa pagamentos, como cobranças de cartão. | `docs/PROVEDORES.md` |
| Card network | Rede de cartão | The company between merchant and issuer that sends authorization, clearing and settlement messages. | A empresa entre o comerciante e o emissor que envia as mensagens de autorização, compensação e liquidação. | `docs/CARTOES-REDE.md` |
| Port and adapter | Porta e adaptador | An interface the code depends on (port) and a replaceable piece that implements it (adapter). | Uma interface da qual o código depende (porta) e uma peça trocável que a implementa (adaptador). | `docs/ARQUITETURA.md`, `docs/PROVEDORES.md` |
| Contract test | Teste de contrato | One test suite that every adapter must pass, so fake and real behave the same. | Uma suíte de testes que todo adaptador precisa passar, para o falso e o real se comportarem igual. | `docs/PROVEDORES.md`, `docs/MENSAGERIA.md` |
| Fake provider (simulator) | Provedor falso (simulador) | A stand-in for a real provider that can also simulate failures. | Um substituto de um provedor real que também pode simular falhas. | `docs/PROVEDORES.md`, `docs/BANCO-SIMULADO.md` |
| Sandbox | Sandbox (ambiente de testes do provedor) | A test environment offered by a provider, with fake money and test keys. | Um ambiente de testes oferecido pelo provedor, com dinheiro de mentira e chaves de teste. | `docs/PROVEDORES.md` |
| Mutation test (by hand) | Teste de mutação (manual) | Break a rule on purpose and check that a test fails. | Quebrar uma regra de propósito e conferir que um teste falha. | `docs/PROVEDORES.md`, `docs/AGENTES.md` |

## 9. Reliability, operations and delivery

| English term | Termo em português | Plain explanation (EN) | Explicação simples (PT) | Where in the repo |
|---|---|---|---|---|
| SLO (service level objective) | SLO (meta de nível de serviço) | A target, such as 99.5% of requests succeed in 30 days. | Uma meta, como 99,5% das requisições com sucesso em 30 dias. | `docs/SLO.md` |
| Error budget | Orçamento de erro | The amount of failure the SLO allows before action is needed. | A quantidade de falha que o SLO permite antes de ser preciso agir. | `docs/SLO.md` |
| Burn rate | Velocidade de queima (burn rate) | How fast the error budget is being used compared with the allowed pace. | Quão rápido o orçamento de erro está sendo gasto em comparação com o ritmo permitido. | `docs/SLO.md` |
| Observability (trace, metric, log) | Observabilidade (trace, métrica, log) | The ability to see what the system is doing from its traces, metrics and logs. | A capacidade de ver o que o sistema está fazendo pelos seus traces, métricas e logs. | `docs/OBSERVABILIDADE.md` |
| MCP (Model Context Protocol) | MCP (protocolo de contexto de modelo) | A protocol that lets an AI agent call tools; here a read-only server with scoped tokens. | Um protocolo que permite a um agente de IA chamar ferramentas; aqui, um servidor somente leitura com tokens de escopo. | `docs/AGENTES.md` |
| Scope (token scope) | Escopo (do token) | One named permission inside a token, such as `ledger:balance:read`. | Uma permissão nomeada dentro de um token, como `ledger:balance:read`. | `docs/AGENTES.md` |
| Architecture test | Teste de arquitetura | A test that fails the build if a layer depends on something it must not. | Um teste que quebra o build se uma camada depender do que não deveria. | `docs/ARQUITETURA.md`, `AGENTS.md` |
| Smoke test | Smoke test (teste de fumaça) | A quick end-to-end check that the running stack basically works. | Uma checagem rápida ponta a ponta de que a pilha no ar funciona no básico. | `docs/DEMO.md`, `docs/BFF.md` |
| k3s | k3s | A small, lightweight Kubernetes; here one node in a container for local proof. | Um Kubernetes pequeno e leve; aqui, um nó dentro de um contêiner para prova local. | `docs/ENTREGA.md` |
| IaC (infrastructure as code) | IaC (infraestrutura como código) | Describing servers and cloud resources in files instead of clicking in a console. | Descrever servidores e recursos de nuvem em arquivos em vez de clicar em um console. | `docs/ENTREGA.md` |
| Bicep | Bicep | Microsoft's language for Azure infrastructure as code; here compiled and linted in CI but never deployed. | A linguagem da Microsoft para infraestrutura como código no Azure; aqui, compilada e verificada pelo linter no CI, mas nunca implantada. | `docs/ENTREGA.md` |
| Docker Compose profile | Perfil do Docker Compose | A named group of containers started together, to save memory. | Um grupo nomeado de contêineres que sobem juntos, para economizar memória. | `docs/ROADMAP-PRODUTO.md` |
| Source of truth | Fonte da verdade | The one place whose data wins when two copies disagree. | O único lugar cujo dado vale quando duas cópias discordam. | `docs/CONCEITOS.md`, `docs/LEDGER.md` |

## Terms that sound alike (quick reminders)

- **Orchestration vs choreography:** either one conductor tells everyone what to do, or each musician listens and reacts. See `docs/ORQUESTRACAO-VS-COREOGRAFIA.md`.
- **Outbox vs inbox:** the outbox sits on the sending side (write the message with the data), while the inbox sits on the receiving side (remember which ids were already handled).
- **Idempotency key vs correlation id:** the first stops a repeated write from repeating its effect; the second only lets you follow one request across services.
- **Rate limit vs bulkhead:** the first limits how often one caller may ask (429); the second limits how much work the service takes at once (503).
- **Access token vs refresh token:** the first proves who you are for 5 minutes, and the second exists only to get a new pair and works once.
- **Compensation vs rollback:** a rollback erases a transaction that was never committed; a compensation is a new, visible action that cancels an earlier committed one.
