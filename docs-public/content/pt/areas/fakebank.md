---
title: FakeBank
lead: Um banco simulado que falha de propósito, para testar o nosso lado nos seus dias ruins.
sources:
  - docs/BANCO-SIMULADO.md
  - docs/en/PROVIDERS.md
  - src/Services/FakeBank
---
## Fundamentos

O FakeBank fica atrás da porta `IBankingProvider`, que tem duas operações: criar uma transferência e consultá-la pela nossa referência. Criar duas vezes com a mesma referência devolve a mesma transferência. O objetivo não é imitar um banco, é provar que o nosso lado sobrevive a um.

## Guia de implementação

As falhas são ligadas com `POST /_chaos` e uma semente fixa, então uma falha pode ser repetida: `FailBeforeRate`, `TimeoutAfterRate`, `RejectRate`, `DuplicateWebhookRate`, `ReorderRate` e `WebhookFailRate`, mais um atraso de liquidação. O pior caso é o timeout depois de o trabalho já ter sido feito.

## Eventos

O banco avisa por webhook. O cabeçalho `Bank-Signature: t=<unix>,v1=<hmac>` leva um HMAC-SHA256 sobre o tempo e o corpo, então um webhook capturado não pode ser reenviado depois de 5 minutos. Durante a rotação do segredo o cabeçalho pode levar vários valores `v1`.

## Erros e solução de problemas

Uma assinatura ausente, errada, velha ou alterada responde 401. Sem segredo configurado, a resposta é 503. Um corpo que não é um evento responde 400. Um evento desconhecido é reconhecido com `applied: false` para o banco parar de reenviar. Um destino que começa com `closed` é recusado de vez com 422.

## Escopo e limites

Nenhum banco real participou. Prazos de liquidação, janelas de corte, formatos de arquivo de conciliação e limites de taxa são inventados. Há um único provedor para todo o razão, não um por tenant. Não há métricas nem alertas para um disjuntor aberto.
