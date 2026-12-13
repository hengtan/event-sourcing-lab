# Banco simulado, webhooks e resiliência (Fase 15)

Um banco de verdade não está disponível para este lab, então o dinheiro sai por um **banco falso** que se comporta como um provedor real se comporta nos dias ruins: cai, demora, responde duas vezes, avisa fora de ordem. O objetivo não é imitar um banco. É provar que o nosso lado aguenta.

## A porta

`IBankingProvider` (em `Lab.Banking`) tem duas operações: criar uma transferência e consultá-la pela **referência**, que é nossa e serve de chave de idempotência no provedor. Criar duas vezes com a mesma referência devolve a mesma transferência. O núcleo não conhece nenhum tipo de provedor, então trocar o banco falso por um real é escrever um adaptador.

Dois erros separam o que importa: `BankRejectedException` (o banco recusou de vez, tentar de novo não ajuda) e `BankUnavailableException` (5xx, tempo esgotado ou conexão caída; o pedido pode até ter sido processado).

## O saque (Payout)

Máquina de estados no Ledger: `Requested → Submitted → Settled | Failed`.

1. Pedir **segura o dinheiro na hora** (`wallet → hold`) e só então fala com o banco.
2. Se o banco está fora do ar, o saque fica `Requested` com o dinheiro seguro. `POST /payouts/{id}/advance` tenta de novo, e o banco não cria uma segunda transferência porque a referência é a mesma.
3. O banco avisa por webhook. `Settled` leva o dinheiro para a conta do banco (`hold → clearing`). `Failed` devolve ao cliente (`hold → wallet`).
4. Um webhook que chega antes de registrarmos o envio, ou duas vezes, ou fora de ordem, é aplicado sem efeito duplicado. Um relato que **contradiz** o estado final (liquidado e depois falhou) é recusado, não move dinheiro e fica para a conciliação decidir.
5. Valor ou moeda diferentes do que enviamos são recusados (`payout.amount_mismatch`).

## Webhook assinado

Cabeçalho `Bank-Signature: t=<unix>,v1=<hmac>`, onde o HMAC-SHA256 cobre `{t}.{corpo}`. O tempo entra na assinatura, então um webhook capturado não pode ser reenviado depois de 5 minutos. Durante a rotação do segredo o cabeçalho aceita vários `v1` e o Ledger lê `Bank:WebhookSecret` e `Bank:WebhookSecretPrevious`. Sem segredo configurado a rota responde 503: fechada, nunca aberta. O endpoint é anônimo de propósito, porque a assinatura é a credencial.

A resposta ao provedor decide se ele reenvia: transitório (concorrência) é 503 e ele tenta de novo; evento desconhecido ou contraditório é 200 com `applied: false`, para ele parar, e fica para a conciliação.

## Retry e circuit breaker

`Lab.Resilience`: retry com recuo exponencial e jitter (o atraso e o dado são injetados, então o teste não espera), e um breaker que abre depois de N falhas seguidas, recusa na hora, e deixa passar uma sonda por vez depois do tempo de pausa. O retry fica por fora e o breaker por dentro: cada tentativa conta, e um breaker aberto encerra as tentativas imediatamente.

## O caos do banco falso

Configurável em `POST /_chaos`, com semente fixa para repetir uma falha: `FailBeforeRate` (503 sem fazer nada), `TimeoutAfterRate` (faz o trabalho e responde 504, o pior caso), `RejectRate` (a transferência termina como falha), `DuplicateWebhookRate`, `ReorderRate`, `WebhookFailRate` e `SettleDelayMs`. Entrega de webhook é pelo menos uma vez: o que falha fica na fila para a próxima rodada.

Destino que começa com `closed` é recusado de vez (422), e é assim que se testa a recusa definitiva.

## O que está provado

- **Caos ligado (4 sementes), 30 saques cada:** com falha antes, timeout depois, recusa, webhook duplicado, fora de ordem e entrega que falha, todos chegam a um desfecho, o banco tem exatamente uma transferência por saque, cada saque liquidado bate com uma transferência liquidada do banco, o saldo de cada cliente fica em 900 ou 1.000, nada fica retido e o balanço do razão fecha em zero.
- **Teste de mutação:** com o banco falso tornado não idempotente de propósito, essas verificações falham (5 de 5). Voltei o código depois.
- **Timeout depois do trabalho:** o banco criou a transferência, o Ledger não soube, a nova tentativa não cria outra.
- **Breaker de ponta a ponta:** com o banco fora, depois de 3 falhas o Ledger para de chamar (3 chamadas, de 6 saques) e o dinheiro fica retido; quando o banco volta, os 6 liquidam.
- **Webhook:** assinatura ausente, errada, velha ou de corpo alterado dá 401; sem segredo dá 503; evento de saque desconhecido é reconhecido e ignorado; corpo que não é evento dá 400.
- Em contêiner: um saque pelo Ledger passou pelo banco falso e o webhook assinado voltou e liquidou. As 49 operações da API passam pelo client tipado.

## O que não está provado

- **Nenhum banco real.** Os prazos de liquidação, as janelas de corte, o formato dos arquivos de conciliação e os limites de taxa são inventados.
- **Idempotência em memória:** a chave de idempotência do Ledger some se ele reinicia. A referência do lançamento e o estado do agregado seguram o dinheiro mesmo assim, mas o `Idempotency-Replayed` não.
- **Saque preso:** não há varredor. Um saque que ficou `Requested` espera um `advance` (do cliente ou da equipe) ou a conciliação da Fase 16 (ver [OPERACOES](OPERACOES.md)), que já mostra o que o banco liquidou e o razão não sabe.
- **Sem métricas nem alerta** para o breaker aberto ou para webhooks recusados.
- **Banco por tenant existe, mas só nos testes:** o Ledger já escolhe o provedor pelo tenant (`Bank:Providers` e `Bank:Tenants`, ver [PROVEDORES](PROVEDORES.md)), e o FakeBank fala um segundo protocolo (`/v2/payments`). O `docker-compose` e o k8s continuam com um banco só.
