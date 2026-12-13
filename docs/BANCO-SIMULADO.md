# Banco simulado, webhooks e resiliência (Fase 15)

Este documento explica como o dinheiro sai do lab sem um banco de verdade e o que isso prova sobre o nosso lado. Como nenhum banco real está disponível, os saques passam por um **banco falso** que se comporta como um provedor real nos dias ruins: cai, demora, responde duas vezes e avisa fora de ordem. O objetivo não é imitar um banco, e sim provar que o nosso lado aguenta.

## A porta

O `IBankingProvider` (em `Lab.Banking`) tem duas operações: criar uma transferência e consultá-la pela **referência**, que é nossa e serve de chave de idempotência no provedor. Criar duas vezes com a mesma referência devolve a mesma transferência. Como o núcleo não conhece nenhum tipo de provedor, trocar o banco falso por um real é só escrever um adaptador.

Dois erros separam o que importa. O `BankRejectedException` indica que o banco recusou de vez e que tentar de novo não ajuda, enquanto o `BankUnavailableException` cobre 5xx, tempo esgotado ou conexão caída, casos em que o pedido pode até ter sido processado.

## O saque (Payout)

No Ledger, o saque é uma máquina de estados: `Requested → Submitted → Settled | Failed`.

1. O pedido **segura o dinheiro na hora** (`wallet → hold`) e só então fala com o banco.
2. Se o banco está fora do ar, o saque fica em `Requested` com o dinheiro seguro. O `POST /payouts/{id}/advance` tenta de novo, e o banco não cria uma segunda transferência porque a referência é a mesma.
3. O banco avisa por webhook. `Settled` leva o dinheiro para a conta do banco (`hold → clearing`), e `Failed` devolve ao cliente (`hold → wallet`).
4. Um webhook que chega antes de registrarmos o envio, duas vezes ou fora de ordem é aplicado sem efeito duplicado. Já um relato que **contradiz** o estado final (liquidado e depois falhou) é recusado, não move dinheiro e fica para a conciliação decidir.
5. Valor ou moeda diferentes do que enviamos são recusados com `payout.amount_mismatch`.

## Webhook assinado

O cabeçalho é `Bank-Signature: t=<unix>,v1=<hmac>`, em que o HMAC-SHA256 cobre `{t}.{corpo}`. Como o tempo entra na assinatura, um webhook capturado não pode ser reenviado depois de 5 minutos. Durante a rotação do segredo, o cabeçalho aceita vários `v1`, e o Ledger lê `Bank:WebhookSecret` e `Bank:WebhookSecretPrevious`. Sem segredo configurado, a rota responde 503, ou seja, falha fechada, nunca aberta. O endpoint é anônimo de propósito, porque a credencial é a assinatura.

A resposta ao provedor decide se ele reenvia. Um erro transitório (concorrência) recebe 503, e o provedor tenta de novo. Um evento desconhecido ou contraditório recebe 200 com `applied: false`, para que o provedor pare, e fica para a conciliação.

## Retry e circuit breaker

O `Lab.Resilience` traz um retry com recuo exponencial e jitter (o atraso e o dado são injetados, então o teste não espera) e um breaker que abre depois de N falhas seguidas, recusa na hora e, passado o tempo de pausa, deixa passar uma sonda por vez. O retry fica por fora e o breaker por dentro, de modo que cada tentativa conta e um breaker aberto encerra as tentativas imediatamente.

## O caos do banco falso

O caos é configurável em `POST /_chaos`, com semente fixa para repetir uma falha. As opções são `FailBeforeRate` (503 sem fazer nada), `TimeoutAfterRate` (faz o trabalho e responde 504, o pior caso), `RejectRate` (a transferência termina como falha), `DuplicateWebhookRate`, `ReorderRate`, `WebhookFailRate` e `SettleDelayMs`. A entrega de webhook é pelo menos uma vez, então o que falha fica na fila para a próxima rodada.

Um destino que começa com `closed` é recusado de vez (422), e é assim que se testa a recusa definitiva.

## O que está provado

- Com o caos ligado (4 sementes) e 30 saques em cada, mesmo com falha antes, timeout depois, recusa, webhook duplicado, fora de ordem e entrega que falha, todos os saques chegam a um desfecho. O banco tem exatamente uma transferência por saque, cada saque liquidado bate com uma transferência liquidada do banco, o saldo de cada cliente fica em 900 ou 1.000, nada fica retido e o balanço do razão fecha em zero.
- No teste de mutação, com o banco falso tornado não idempotente de propósito, essas verificações falham (5 de 5). Voltei o código depois.
- No timeout depois do trabalho, o banco criou a transferência, o Ledger não ficou sabendo e a nova tentativa não cria outra.
- No breaker de ponta a ponta, com o banco fora, o Ledger para de chamar depois de 3 falhas (3 chamadas, de 6 saques) e o dinheiro fica retido. Quando o banco volta, os 6 liquidam.
- No webhook, assinatura ausente, errada, velha ou com corpo alterado dá 401, e sem segredo dá 503. Um evento de saque desconhecido é reconhecido e ignorado, e um corpo que não é evento dá 400.
- Em contêiner, um saque pelo Ledger passou pelo banco falso, e o webhook assinado voltou e liquidou. As 49 operações da API passam pelo client tipado.

## O que não está provado

- Não há nenhum banco real. Os prazos de liquidação, as janelas de corte, o formato dos arquivos de conciliação e os limites de taxa são inventados.
- A idempotência fica em memória, então a chave de idempotência do Ledger some se ele reinicia. A referência do lançamento e o estado do agregado seguram o dinheiro mesmo assim, mas o `Idempotency-Replayed` não.
- Não há varredor para saque preso. Um saque que ficou em `Requested` espera um `advance` (do cliente ou da equipe) ou a conciliação da Fase 16 (ver [OPERACOES](OPERACOES.md)), que já mostra o que o banco liquidou e o razão não sabe.
- Não há métricas nem alerta para o breaker aberto ou para webhooks recusados.
- O banco por tenant existe, mas só nos testes. O Ledger já escolhe o provedor pelo tenant (`Bank:Providers` e `Bank:Tenants`, ver [PROVEDORES](PROVEDORES.md)), e o FakeBank fala um segundo protocolo (`/v2/payments`), mas o `docker-compose` e o k8s continuam com um banco só.
