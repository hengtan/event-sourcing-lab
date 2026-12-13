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

Seis serviços reagem aos eventos uns dos outros, sem que nenhum precise chamar outro para fechar um pedido. Cada serviço tem o próprio banco e grava a sua linha e a linha do outbox na mesma transação.

## Guia de implementação

O fluxo começa com um pedido. A partir daí, os consumidores processam cada mensagem uma única vez graças à caixa de entrada, mesmo quando o relay entrega a mesma mensagem duas vezes.

@operations

## Eventos

Os passos se dividem pelo que dá para desfazer. Criar o pedido e reservar o estoque são passos compensáveis. O pagamento é o pivô: depois que ele é aprovado, o fluxo só anda para a frente. Já a nota fiscal e a notificação podem ser repetidas até dar certo.

Quando um pagamento é recusado, o serviço publica `payment.declined` e o Estoque devolve as unidades reservadas.

## Erros e solução de problemas

Uma mensagem que continua falhando vai para uma fila de mensagens mortas, em vez de travar o tópico. Para investigar, um trace e um id de correlação acompanham o pedido pelos seis serviços.

## Escopo e limites

Seguir um pedido por seis bancos e seis tópicos é bem mais trabalhoso do que ler uma tabela de saga, e é por causa desse custo que Transferências usa orquestração. Pedidos e Checkout são isolados pelo dono do cliente, mas ainda não por tenant.
