---
title: O que é isto
short: O que é isto
lead: Uma plataforma de dinheiro multi-tenant em .NET 9 em que toda mudança é um evento, com razão em partidas dobradas, uma saga para transferências e um console em React.
icon: aggregate
image: live-console
sources:
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
  - docs/ARQUITETURA.md
  - docs-site/content/manifest.json
  - docs/imagens/live-console-light.png
  - docs/DEPLOY.md
links:
  - Visão geral da arquitetura | architecture
  - Escopo e limites | step:9
---
Cada cliente tem contas, e toda mudança numa conta é guardada como evento. O saldo, portanto, é a soma desses eventos, e não uma coluna que alguém edita.

O dinheiro fica num razão em partidas dobradas no Postgres. Tudo o que é externo (core bancário, rede de cartão, KYC, barramento de mensagens) é simulado atrás de portas, e cada página mostra até onde a simulação vale.

São 11 serviços com contratos OpenAPI. O console que você vê aqui é o mesmo app React da demo ao vivo, e pela referência da API você entra na demo e chama os endpoints dos serviços que ela roda (Identity, Accounts e Transfers).
