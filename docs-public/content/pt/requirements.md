---
title: Requisitos
lead: O que a plataforma faz, com que qualidade e o que fica de fora. Todo número tem fonte no repositório ou aparece marcado como meta.
sources:
  - docs/REQUISITOS.md
  - docs-site/translations/en/requisitos.md
  - docs/CARGA.md
  - docs/SLO.md
  - docs/LIMITES-E-DEGRADACAO.md
  - README.md
links:
  - Documento completo em inglês | repo:docs-site/translations/en/requisitos.md
  - Documento completo em português | repo:docs/REQUISITOS.md
  - Escopo e limites | step:9
  - Decisões | decisions
---
Aqui você vê, numa página só, o que a plataforma faz, com que qualidade e o que ficou de fora. O documento completo detalha 21 requisitos funcionais e 22 não funcionais, e cada um aponta o arquivo que o prova e o item do backlog que o faz avançar. Esta é a versão curta.

## Requisitos funcionais

- **Clientes** se cadastram com confirmação de e-mail, entram com refresh token rotativo e TOTP, abrem contas na moeda do seu tenant, depositam, sacam, transferem e acompanham o saldo em tempo real.
- **Transferências** rodam como saga: saldo insuficiente para no primeiro passo, destino inexistente devolve o débito, e reiniciar no meio nunca debita duas vezes.
- **O razão** guarda lançamentos em partidas dobradas para carteiras, depósitos a prazo, pagamentos com cartão e payouts, e o balancete sempre soma zero.
- **Operadores** conciliam com o banco e tratam uma fila de itens, cada um com dono e prazo.
- **Agentes de IA** leem saldos e conciliação por MCP com um token de escopo, nunca escrevem, e toda chamada fica numa trilha de auditoria com cadeia de hash.

## Requisitos não funcionais

:::note Hoje é medido, meta é alvo
Os números medidos vêm de uma execução de carga numa máquina local, com um nó e Docker, por isso não são uma afirmação de capacidade.
:::

- Em **volume**, o `POST /transfers` aceita hoje cerca de 750 requisições por segundo. A saga concluía só cerca de 30 por segundo e, depois da correção, passou a cerca de 130 por segundo num degrau pequeno. A meta é que a vazão da saga seja pelo menos igual à taxa de aceite sustentada.
- Em **latência**, o objetivo atual do lab é ter 95% das requisições abaixo de 500 ms em 30 dias. A meta é um p95 abaixo de 300 ms para leitura e de 500 ms para escrita, por rota.
- Em **disponibilidade**, o lab mira hoje 99,5%, com alertas de queima testados sobre séries sintéticas. A meta é 99,9% no caminho do dinheiro.
- Em **consistência**, vale ACID dentro de um stream e dentro de um lançamento, e consistência eventual entre serviços. Ler o que acabou de escrever, sob pedido, ainda é meta.
- Sob **sobrecarga**, a plataforma responde 429 com `Retry-After` e devolve 503 rápido quando acabam as vagas de escrita ou de transferências em andamento. Uma sala de espera virtual para picos previstos existe só no desenho.
- Em **tenants e região**, o isolamento vale na aplicação e no modelo de leitura, com teto por tenant de transferências em andamento e cota de escrita por tenant no Redis. Essa cota é compartilhada entre réplicas e foi provada com duas instâncias sobre um mesmo Redis. Residência de dados e regras de região existem só no desenho.

## Escopo

O escopo inclui contas, transferências, razão, conciliação, checkout, identidade, multi-tenancy e ferramentas de agente somente leitura. Ficam de fora banco real, rede de cartão real, aprovação regulatória, alta disponibilidade e mais de uma região, e tudo o que é externo é simulado atrás de portas.

## Backlog

O backlog é ordenado, e cada item aparece marcado como construído, em parte ou só desenho. No topo estão o objeto de valor `Money` (construído nas bordas dos serviços, com o formato de fio ainda em `decimal`), cota por tenant no Redis (construída para escritas), provedor de banco por tenant (em parte: construído e testado, fora da demo) e um razão que segue o catálogo de tenants (em parte: tenant e moeda são exigidos, limite por operação e KYC não). As reservas de saldo com expiração durável também estão em parte: existem no razão e nos testes, mas não na demo.
