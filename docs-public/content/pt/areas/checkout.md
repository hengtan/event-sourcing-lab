---
title: Checkout
lead: Pedidos, estoque, pagamento, nota fiscal, notificação e antifraude, coordenados por eventos no Kafka.
sources:
  - docs/en/SAGA-CHECKOUT.md
  - docs/MENSAGERIA.md
  - docs/en/MULTITENANCY.md
  - src/Services/Checkout
---
## Fundamentos

Seis serviços reagem aos eventos uns dos outros. Nenhum serviço chama outro para terminar um pedido. Cada um tem o seu banco e grava a sua linha e a linha do outbox na mesma transação.

## Guia de implementação

Um pedido inicia o fluxo. Os consumidores processam cada mensagem uma única vez pela caixa de entrada, mesmo quando o relay entrega duas vezes.

@operations

## Eventos

Os passos são classificados pelo que pode ser desfeito. Criar o pedido e reservar o estoque são compensáveis. O pagamento é o pivô: depois de aprovado, o fluxo só segue para a frente. A nota fiscal e a notificação podem ser repetidas até dar certo.

Um pagamento recusado publica `payment.declined`, e o Estoque devolve as unidades reservadas.

## Erros e solução de problemas

Mensagens que continuam falhando vão para uma fila de mensagens mortas em vez de travar o tópico. Um trace e um id de correlação acompanham um pedido pelos seis serviços.

## Escopo e limites

Acompanhar um pedido por seis bancos e seis tópicos é mais difícil do que ler uma tabela de saga. Esse custo é o motivo de Transferências usar orquestração. Pedidos e Checkout são isolados pelo dono do cliente, ainda não por tenant.
