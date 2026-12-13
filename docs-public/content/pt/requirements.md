---
title: Requisitos
lead: O que a plataforma faz, com que qualidade e o que fica de fora. Todo número tem fonte no repositório ou está marcado como meta.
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
Esta é a página com que um desenho de sistema começa. O documento completo lista 21 requisitos funcionais e 22 não funcionais, cada um com o arquivo que o prova, e o backlog que os move. Aqui vai a versão curta.

## Requisitos funcionais

- **Clientes** se cadastram com confirmação de e-mail, entram com refresh token rotativo e TOTP, abrem contas na moeda do seu tenant, depositam, sacam, transferem e acompanham o saldo em tempo real.
- **Transferências** rodam como saga: saldo insuficiente para no primeiro passo, destino inexistente devolve o débito, e reiniciar no meio nunca debita duas vezes.
- **O razão** guarda lançamentos em partidas dobradas para carteiras, depósitos a prazo, pagamentos com cartão e payouts. O balancete sempre soma zero.
- **Operadores** conciliam com o banco e trabalham uma fila de itens com dono e prazo.
- **Agentes de IA** leem saldos e conciliação por MCP com um token de escopo, nunca escrevem, e toda chamada fica numa trilha de auditoria com cadeia de hash.

## Requisitos não funcionais

:::note Hoje é medido, meta é alvo
Os números medidos vêm de uma execução de carga numa máquina local, um nó, Docker. Não são uma afirmação de capacidade.
:::

- **Volume.** Hoje o `POST /transfers` aceita cerca de 750 requisições por segundo, enquanto a saga concluía cerca de 30 por segundo; depois da correção, cerca de 130 por segundo num degrau pequeno. Meta: vazão da saga pelo menos igual à taxa de aceite sustentada.
- **Latência.** Hoje o objetivo do lab é 95% das requisições abaixo de 500 ms em 30 dias. Meta: p95 abaixo de 300 ms para leitura e de 500 ms para escrita, por rota.
- **Disponibilidade.** Hoje um objetivo do lab de 99,5%, com alertas de queima testados sobre séries sintéticas. Meta: 99,9% no caminho do dinheiro.
- **Consistência.** ACID dentro de um stream e dentro de um lançamento, eventual entre serviços. Ler o que acabou de escrever, sob pedido, é meta.
- **Sobrecarga.** 429 com `Retry-After` e 503 rápido quando acabam as vagas de escrita ou de transferências em andamento. Uma sala de espera virtual para picos previstos é só desenho.
- **Tenants e região.** O isolamento vale na aplicação e no modelo de leitura, com teto por tenant de transferências em andamento e cota de escrita por tenant no Redis, compartilhada entre réplicas e provada com duas instâncias sobre um mesmo Redis. Residência de dados e regras de região são só desenho.

## Escopo

Dentro: contas, transferências, razão, conciliação, checkout, identidade, multi-tenancy e ferramentas de agente somente leitura. Fora: banco real, rede de cartão real, aprovação regulatória, alta disponibilidade e mais de uma região. Tudo o que é externo é simulado atrás de portas.

## Backlog

O backlog tem ordem e cada item está marcado como construído, em parte ou só desenho. Primeiro vêm o objeto de valor `Money` (construído nas bordas dos serviços, com o formato de fio ainda em `decimal`), cota por tenant no Redis (construída para escritas), provedor de banco por tenant (em parte: construído e testado, fora da demo) e um razão que segue o catálogo de tenants (em parte: tenant e moeda são exigidos, limite por operação e KYC não). As reservas de saldo com expiração durável estão em parte: no razão e nos testes, fora da demo.
