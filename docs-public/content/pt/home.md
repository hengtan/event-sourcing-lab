---
title: Uma plataforma de dinheiro que você acompanha **evento a evento**
lead: Event Sourcing, razão em partidas dobradas, sagas e ferramentas seguras para agentes, tudo em .NET 9. O que fica fora da plataforma é simulado, e cada página deixa claro onde.
sources:
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
  - docs/ARQUITETURA.md
  - docs/imagens/console
---
## Toda mudança é um evento

O saldo de uma conta é a soma dos eventos guardados, e não uma coluna que alguém edita. Por isso você consegue reproduzir qualquer saldo e entender exatamente por que ele mudou.

## A falha faz parte do desenho

Uma transferência que dá errado se estorna sozinha, e repetir um pedido não repete o efeito. Para provar isso, um banco simulado dá timeout, responde duas vezes e manda aviso fora de ordem de propósito.

## Honesto sobre o escopo

Cada página separa o que um teste ou uma execução real prova, o que é simulado e o que ainda não está provado. Assim você sabe em que pode confiar.
