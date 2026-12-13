---
title: FakeBank
lead: Um banco simulado que falha de propósito, para você testar como o nosso lado se comporta nos dias ruins do banco.
sources:
  - docs/BANCO-SIMULADO.md
  - docs/en/PROVIDERS.md
  - src/Services/FakeBank
---
## Fundamentos

O FakeBank fica atrás da porta `IBankingProvider`, que tem duas operações: criar uma transferência e consultá-la pela nossa referência. Criar duas vezes com a mesma referência devolve a mesma transferência. A ideia não é imitar um banco, e sim provar que o nosso lado sobrevive a um.

O FakeBank fala dois protocolos sobre o mesmo motor e as mesmas falhas: `/transfers` com `X-Api-Key`, e `/v2/payments` com chave bearer, valor como objeto e nomes de estado próprios. Cada protocolo tem o seu adaptador, o que permite ao razão rotear cada tenant para um banco diferente.

## Guia de implementação

Você liga as falhas com `POST /_chaos` e uma semente fixa, e assim qualquer falha pode ser reproduzida: `FailBeforeRate`, `TimeoutAfterRate`, `RejectRate`, `DuplicateWebhookRate`, `ReorderRate` e `WebhookFailRate`, além de um atraso de liquidação. O pior caso é o timeout que chega depois de o trabalho já ter sido feito.

## Eventos

O banco avisa por webhook. O cabeçalho `Bank-Signature: t=<unix>,v1=<hmac>` leva um HMAC-SHA256 sobre o tempo e o corpo, por isso um webhook capturado não pode ser reenviado depois de 5 minutos. Durante a rotação do segredo, o cabeçalho pode levar vários valores `v1`. Quando cada tenant tem o seu banco, cada banco envia para `/webhooks/bank/{provider}` com o próprio segredo, e um evento só move o saque de um tenant roteado para aquele banco.

## Erros e solução de problemas

Uma assinatura ausente, errada, velha ou alterada recebe 401, e sem segredo configurado a resposta é 503. Um corpo que não é um evento recebe 400. Um evento desconhecido é confirmado com `applied: false`, para que o banco pare de reenviar. Por fim, um destino que começa com `closed` é recusado de vez com 422.

## Escopo e limites

Nenhum banco real participou disso, e prazos de liquidação, janelas de corte, formatos de arquivo de conciliação e limites de taxa são todos inventados. O banco por tenant roda nos testes, mas não na demo, que mantém um provedor só. Os dois protocolos também são inventados, então um banco com outro formato de webhook precisaria de um tradutor que ainda não existe. Por fim, não há métricas nem alertas para um disjuntor aberto ou um bulkhead cheio.
