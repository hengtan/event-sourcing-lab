---
title: O que é isto
short: O que é isto
lead: Uma plataforma de dinheiro multi-tenant em que toda mudança é um evento, feita em .NET 9, com razão em partidas dobradas, uma saga para transferências e um console em React.
icon: aggregate
image: live-console
sources:
  - README.md
  - docs/ARQUITETURA.md
  - docs-site/content/manifest.json
  - docs/imagens/live-console-light.png
  - docs/DEPLOY.md
links:
  - Visão geral da arquitetura | architecture
  - Escopo e limites | step:9
---
Clientes têm contas. Toda mudança numa conta é guardada como evento, e o saldo é a soma desses eventos, nunca uma coluna editada.

O dinheiro vive num razão em partidas dobradas no Postgres. Tudo o que é externo (banco central de contas, rede de cartão, KYC, barramento de mensagens) é simulado atrás de portas, e cada página diz onde a simulação deixa de ser verdade.

A plataforma tem 11 serviços com contratos OpenAPI. O console que você vê aqui é o mesmo app React que roda na demo ao vivo, e a referência da API permite entrar nela e chamar os endpoints dos serviços que a demo roda (Identity, Accounts e Transfers).
