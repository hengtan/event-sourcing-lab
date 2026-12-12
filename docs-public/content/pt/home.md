---
title: Uma plataforma de dinheiro que você acompanha **evento a evento**.
lead: Event Sourcing, razão em partidas dobradas, sagas e ferramentas seguras para agentes, em .NET 9. Tudo o que fica fora da plataforma é simulado, e cada página diz onde.
sources:
  - README.md
  - docs/ARQUITETURA.md
---
## Toda mudança é um evento

O saldo de uma conta é a soma de eventos guardados, nunca uma coluna editada. Dá para reproduzi-lo e ver por que ele mudou.

## A falha faz parte do desenho

Transferências se estornam sozinhas, repetições são idempotentes, e um banco simulado dá timeout, responde duas vezes e avisa fora de ordem de propósito.

## Honesto sobre o escopo

Cada página separa o que um teste ou uma execução real prova do que é simulado e do que não está provado.
