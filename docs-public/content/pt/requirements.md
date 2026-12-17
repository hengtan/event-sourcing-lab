---
title: Requisitos
lead: O que a plataforma faz, com que qualidade e o que fica de fora, em cinco etapas que vão do problema ao roadmap. Todo número tem fonte no repositório ou está marcado como meta.
sources:
  - docs/REQUISITOS.md
  - docs-site/translations/en/requisitos.md
  - docs/CARGA.md
  - docs/SLO.md
  - docs/LIMITES-E-DEGRADACAO.md
  - README.md
  - docs/en/PROOF-MATRIX.md
  - docs/MATRIZ-DE-PROVA.md
  - docs/diagramas/fontes/requirements-high-level.json
  - docs/diagramas/fontes/requirements-consistency.json
  - docs/diagramas/fontes/requirements-tenancy.json
  - docs/diagramas/fontes/requirements-roadmap.json
links:
  - Documento completo em inglês | repo:docs-site/translations/en/requisitos.md
  - Documento completo em português | repo:docs/REQUISITOS.md
  - Escopo e limites | step:9
  - Decisões | decisions
---
Aqui você vê, numa página só, o que a plataforma faz, com que qualidade e o que ficou de fora. A página segue a ordem de uma conversa de desenho de sistema, e o documento completo detalha 22 requisitos funcionais e 22 não funcionais, cada um apontando o arquivo que o prova e o item do backlog que o faz avançar.

## Como as afirmações são rotuladas {#evidence}

Cada um dos 44 requisitos do documento completo traz um de quatro rótulos, que dizem que tipo de evidência sustenta o que existe hoje. O rótulo sempre segue a parte mais fraca do que o requisito pede, por isso dá para ver de relance quanto está construído e provado e quanto ainda é meta.

- **Provado**: um teste nomeado no repositório confere a afirmação e roda no CI.
- **Simulado**: um teste confere, mas contra um simulador no papel da parte externa, como o FakeBank, a rede de cartão, o gateway de pagamento do checkout ou o provedor de KYC.
- **Medido**: o número vem de uma execução registrada, como o teste de carga, a demo pública ou um ensaio ao vivo, e o CI não a repete.
- **Não provado**: não existe hoje, existe só como desenho, ou falta uma parte que o próprio requisito pede, como o backup.

| Parte | Requisitos | Provado | Simulado | Medido | Não provado |
|---|---|---|---|---|---|
| Funcionais | 22 | 16 | 5 | 1 | 0 |
| Não funcionais | 22 | 7 | 0 | 8 | 7 |
| Total | 44 | 23 | 5 | 9 | 7 |

### A execução de referência

Os números de teste vêm de uma execução nomeada, a [execução 49742338893 do CI](https://github.com/hengtan/event-sourcing-lab/actions/runs/49742338893), de 16 de dezembro de 2026, no commit `5e6f895`, e envelhecem conforme a `main` avança. A tabela conta as execuções de teste de todas as etapas do workflow de CI que relatam testes um a um, então um teste que precisa de infraestrutura aparece como pulado na etapa sem ela e como aprovado no seu job de integração.

| Etapa do CI | Passaram | Pularam | Falharam |
|---|---|---|---|
| Replay do corpus gravado | 21 | 1 | 0 |
| Solução inteira sem infraestrutura | 2.197 | 311 | 0 |
| Paridade de tempo, sozinha no runner | 3 | 0 | 0 |
| Integração: contas, razão, identidade e event store | 1.194 | 6 | 0 |
| Integração: checkout no Kafka e no Service Bus simulado | 22 | 2 | 0 |
| Integração: mensageria, transferências e BFF | 181 | 3 | 0 |
| Front: testes unitários | 470 | 9 | 0 |
| Cliente TypeScript tipado | 9 | 0 | 0 |
| Navegador ponta a ponta com axe, em três partes | 153 | 2 | 0 |
| Navegador ponta a ponta com sessão curta | 2 | 0 | 0 |
| Checagens do repositório: testes dos diagramas e do site de guias | 29 | 0 | 0 |
| Imagem publicada do site de guias, no navegador com axe | 15 | 0 | 0 |
| Portal de docs contra os serviços: contrato, exemplos e Try it | 6 | 0 | 0 |
| Total | 4.302 | 334 | 0 |

Nenhum teste contado falhou. O Schemathesis do portal de docs fica fora da tabela, porque compara as classes de achado com uma linha de base em vez de relatar testes: o log dele mostra dezenas de "failures", e a etapa passou porque todas as classes eram conhecidas. Pelo mesmo motivo ficam de fora os testes de regra do Prometheus e as checagens que não são testes, como a varredura de segredos. Mesmo assim, 20 testes .NET não rodaram em lugar nenhum dessa execução: 10 de contrato contra sandboxes de provedores, que pedem chaves, 6 de alertas e logs e 3 do outbox com Debezium, cuja infraestrutura o runner não sobe, e o gravador do corpus, que só roda à mão. A [matriz de falhas](failures) mostra qual falha cada teste provado cobre.

## Etapa 1: entenda o problema e estabeleça os requisitos

O lab é um núcleo bancário orientado a eventos e multi-tenant. Ele existe para mostrar, com testes, as partes difíceis de mover dinheiro: escrita concorrente sem perder evento, transferência sem débito duplo, contabilidade que sempre fecha, conciliação com um banco que falha e isolamento entre bancos parceiros.

:::box Requisitos funcionais
1. **Cadastro e login:** O cliente confirma o e-mail antes de entrar, usa refresh token rotativo e pode ligar o TOTP.
2. **Contas na moeda do tenant:** O cliente abre contas, deposita, saca e acompanha o saldo em tempo real.
3. **Transferência entre contas:** A transferência roda como saga, saldo insuficiente para no primeiro passo, reiniciar no meio nunca debita duas vezes, e o comprovante traz um código curto que só o dono consegue consultar.
4. **Razão em partidas dobradas:** Carteiras, depósitos a prazo, pagamentos com cartão e payouts geram lançamentos balanceados, e o balancete sempre soma zero. Quando captura e estorno do mesmo cartão disputam, os dois lançam na mesma referência de fechamento, então só um vence e o outro recebe 409 `card.already_closed`. O serviço grava por um papel do Postgres que só consegue acrescentar ao livro, e uma conferência diária abre um item de operação para todo saldo que não bate mais com as linhas.
5. **Conciliação:** O operador concilia com o banco e trabalha uma fila de itens com dono e prazo.
6. **Agentes de IA só leem:** O agente lê saldos e conciliação por MCP com um token de escopo, e toda chamada fica numa trilha de auditoria com cadeia de hash.
:::

:::box Requisitos não funcionais
1. O sistema deve servir leituras em volume: hoje medimos **cerca de 5.250 leituras/s com cache** numa máquina local, e a meta é **cerca de 700 req/s** com p95 abaixo de 300 ms.
2. A saga precisa concluir transferências no ritmo em que elas são aceitas (**VAZÃO**): cerca de 30 por segundo antes da correção, **129,6 por segundo** depois, num degrau pequeno, contra cerca de 750 aceites por segundo.
3. O caminho do dinheiro deve ficar de pé: o objetivo do lab é 99,5% em 30 dias, e a meta é **99,9% por mês**, cerca de 43 minutos de orçamento.
4. Dinheiro nunca anda duas vezes (**CONSISTÊNCIA**): ACID dentro de um stream e de um lançamento, eventual entre serviços, e **toda escrita de dinheiro exige `Idempotency-Key`**.
5. Um tenant não pode atrasar os outros (**VIZINHO BARULHENTO**): **cota de escrita por tenant no Redis**, compartilhada entre réplicas, e teto por tenant de transferências em andamento.
6. Sob sobrecarga, o sistema recusa rápido: **429 com `Retry-After`** e 503 rápido, e acima do teto de transferências uma **sala de espera virtual** entrega um token assinado e a posição, depois libera em lotes justos entre tenants. Por padrão a fila mora num processo só e, com uma conexão de Redis configurada, passa para o Redis, de modo que várias réplicas de Transferências dividem uma fila justa só e, se o Redis cair, a admissão volta ao teto simples.
:::

:::note Hoje é medido, meta é alvo
Os números medidos vêm de uma execução de carga numa máquina local, um nó, Docker. Não são uma afirmação de capacidade.
:::

### Dentro do escopo

- Contas, transferências, razão, conciliação, checkout, identidade, multi-tenancy e ferramentas de agente somente leitura.

### Fora do escopo

- Banco real, rede de cartão real, aprovação regulatória, alta disponibilidade e mais de uma região. Tudo o que é externo é simulado atrás de portas.

## Etapa 2: estimativas de guardanapo

As metas partem de uma conta de ordem de grandeza para um banco parceiro pequeno. Nenhuma dessas premissas foi medida.

```text
Leituras
  100.000 clientes x 20 leituras/dia
  ≈ 23 req/s de média
  pico de 10x ≈ 230 req/s
  meta, 3x o pico ≈ 700 req/s

Escritas
  100.000 clientes x 3 escritas/dia
  ≈ 3,5 escritas/s de média
  dia de folha, 50x ≈ 175 escritas/s
  meta: 500 escritas/s sustentadas

Disponibilidade
  99,9% de 43.200 min por mês
  ≈ 43 min de orçamento de erro
```

## Etapa 3: desenho de alto nível

Clientes e operadores entram pelo BFF com sessão por cookie, integradores usam token Bearer e agentes de IA usam um servidor MCP somente leitura. Cada serviço é dono dos seus dados, e o banco fica atrás de uma porta, simulado pelo FakeBank.

@figure requirements-high-level

## Etapa 4: aprofundando nos pontos críticos

### Consistência e concorrência

Uma transferência mexe em duas contas, por isso a garantia vem de três peças que se completam: a chave de idempotência impede que uma repetição faça algo duas vezes, a revisão esperada impede que dois escritores ganhem juntos, e a saga compensa uma falha com um evento novo em vez de editar a história.

As bordas falham fechado. Quando um banco, um provedor ou Contas responde algo que não é resultado definitivo, como um timeout depois do envio, um corpo que não é JSON ou um status que ninguém conhece, o dinheiro fica onde estava e o caso vai para uma pessoa pela fila de operações ou pelo `NeedsAttention` da saga. Isso nunca conta como sucesso nem como recusa. Um lançamento que levaria um saldo além de 64 bits é recusado antes de gravar.

@figure requirements-consistency

### Tenants e vizinho barulhento

O tenant vem do token, e toda barreira depois dele é por tenant: a cota de escrita, o teto de sagas em andamento, a célula do razão e o adaptador de banco. Quase tudo está construído e testado, mas não ligado na demo.

@figure requirements-tenancy

## Etapa 5: gargalos e evolução

O primeiro gargalo real foi o executor da saga, que concluía bem menos transferências do que a API aceitava até passar a rodar em paralelo atrás de um teto de admissão. O backlog tem ordem e cada item está marcado como construído, em parte ou só desenho: o objeto de valor `Money` está construído nas bordas dos serviços, com o formato de fio ainda em `decimal`, a cota por tenant está construída para escritas, e o banco por tenant, o razão que segue o catálogo de tenants e as reservas de saldo com expiração durável estão em parte, testados mas fora da demo. A escala dos consumidores pelo atraso do Kafka também está em parte: no k3s local, o KEDA levou o consumidor do antifraude de 1 a 6 réplicas, o número de partições do tópico, sob um backlog de 150.000 mensagens, e o trouxe de volta a 1 quando a fila esvaziou, mas num nó só e fora da demo. A ordem por conta está construída: um teste de mensageria mantém os eventos de cada conta na ordem, do outbox até um tópico de 6 partições, enquanto um consumidor entra, outro sai e um terceiro é morto com SIGKILL, e o inbox garante que cada efeito seja aplicado uma vez só. O caminho do dinheiro também resiste à queda do próprio broker: com o Kafka morto por 60 segundos enquanto os pedidos chegam, ou com uma instância de Payments congelada no meio de uma cobrança até virar zumbi, todo pedido termina num estado final só, cobrado exatamente uma vez, e todo outbox esvazia. Um cluster de três brokers com replicação continua fora do escopo, porque não cabe na máquina de 8 GB junto com o resto.

@figure requirements-roadmap
