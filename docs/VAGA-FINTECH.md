# O que falta para virar a plataforma da vaga

Este documento compara o lab com uma vaga real de Senior .NET Backend Engineer numa fintech de Londres: plataforma multi-tenant, CQRS com event sourcing, razão em partidas dobradas, conciliação e integração com core banking. A ideia é saber o que já dá para contar na entrevista e o que ainda precisa ser construído para a história ficar completa.

Legenda: **Feito** existe e tem teste. **Parcial** existe a ideia, mas falta o que a vaga pede. **Falta** não existe.

## Mapa requisito por requisito

| A vaga pede | Estado | O que o lab tem hoje | O que falta |
|---|---|---|---|
| C# e .NET moderno em serviços distribuídos | Feito | .NET 9, 8 serviços, regras de arquitetura que quebram o build | nada |
| Event sourcing, CQRS, sagas, entrega at-least-once | Feito | EventStoreDB, projeções com checkpoint, saga orquestrada e coreografada, outbox, consumidor idempotente | nada |
| Azure Service Bus | Simulado | Kafka e um Service Bus simulado atrás de `IMessageBroker`, trocados por configuração | falar com um Service Bus real (adaptador sobre `Azure.Messaging.ServiceBus`), que exige conta Azure. Ver [MENSAGERIA.md](MENSAGERIA.md) |
| DDD em domínio financeiro | Feito | agregado `Account`, erros de domínio, eventos versionados | um segundo agregado com ciclo de vida longo (depósito a prazo) |
| Razão em partidas dobradas, append-only, fonte da verdade | Parcial | razão derivado dos eventos da conta, com reconciliador | hoje é projeção. A vaga fala em razão como fonte da verdade: serviço próprio, em Postgres, onde o lançamento é o fato |
| Máquinas de estado de depósito e de cartão | Parcial | a saga de transferência é uma máquina de estado | funding, autorização, captura, liquidação e estorno como estados explícitos e testados |
| Conciliação contra extrato de banco e de provedor | Simulado | `GET /statement` do banco simulado casado com o razão, divergência classificada em 4 tipos, fila de operações com dono e prazo, mensagens mortas roteadas para ela, tela no console (ver [OPERACOES](OPERACOES.md)) | o extrato real tem atraso, fuso, tarifas e outras naturezas de lançamento; só pagamentos têm contrapartida externa |
| Integração com core banking e BaaS | Falta | nada | porta neutra de provedor, adaptador simulado, chamadas com retry e circuit breaker |
| Webhooks e APIs com idempotência | Parcial | idempotência na entrada, replay sinalizado, dedupe no consumidor | receber webhook com assinatura, deduplicar por id do provedor e aceitar reentrega fora de ordem |
| Multi-tenant ponta a ponta | Falta | nada | tenant em comando, evento, stream, projeção e configuração hierárquica por tenant |
| Keycloak e RBAC | Parcial | JWT próprio, papéis `customer` e `service`, posse por agregado | Keycloak em container, validação por JWKS, papéis de operação e de administração, tenant no token |
| PostgreSQL e nuvem | Parcial | Postgres no razão, no outbox e nas sagas. Desenho em Bicep para Container Apps, Service Bus, PostgreSQL Flexível e Key Vault, **não compilado nem implantado**. Ver [ENTREGA.md](ENTREGA.md) | compilar o Bicep, implantar numa assinatura Azure, rede privada |
| CI/CD, testes, observabilidade | Feito no lab | CI com testes reais, varredura de segredos, testes de regra de alerta, traces, métricas, Grafana, Alertmanager com SLOs de queima de orçamento, imagens por tag e um cluster k3s local. Ver [ENTREGA.md](ENTREGA.md) e [SLO.md](SLO.md) | publicar as imagens de fato, notificar uma pessoa de verdade, cluster com persistência |
| KYC e KYB | Simulado | máquina de estado de onboarding com porta de verificação, provedor falso e webhook assinado | um provedor de KYC de verdade, e API e tela de revisão. Ver [PROVEDORES.md](PROVEDORES.md) |
| Open Banking e PSP (Stripe) | Simulado | portas com falsos no formato do Plaid e do Stripe, adaptadores reais escritos e testados contra respostas documentadas, a mesma suíte de contrato nos dois | rodar os adaptadores nos sandboxes (precisa das chaves do usuário). Ver [PROVEDORES.md](PROVEDORES.md) |
| Rede de cartão | Simulado | autorização, compensação, liquidação e estorno como mensagens separadas, com valor compensado diferente do autorizado e razão fechando. Ver [CARTOES-REDE.md](CARTOES-REDE.md) | entrada por HTTP ou fila, diretório de cartões durável, parcelas e disputa |
| Trilha de auditoria imutável | Parcial | o event store já é imutável | registro de auditoria explícito de quem fez o quê, inclusive para agentes |
| Práticas de código com IA e guardrails | Feito | `AGENTS.md`, regras de revisão, varredura de segredos no CI, gancho de pré-commit. Ver [AGENTES.md](AGENTES.md) | gitleaks no histórico, e medir se um agente de verdade segue as regras |
| APIs e ferramentas para agentes de IA com permissão restrita e auditoria | Feito | servidor MCP somente leitura com token de escopo, audiência própria, tenant vindo do token e auditoria encadeada por hash. Ver [AGENTES.md](AGENTES.md) | cliente MCP de verdade, revogação de token, âncora externa da cadeia |
| Inglês forte | Parcial | [INTERVIEW-EN.md](INTERVIEW-EN.md), [DEMO-EN.md](DEMO-EN.md) e o README em inglês | a documentação técnica ainda está em português |

## Um desenho que combina com a empresa da vaga

A empresa vende depósito a prazo com recompensa antecipada de comerciante em vez de juros. Isso vira o melhor exemplo para a entrevista, porque exige tudo ao mesmo tempo:

1. O cliente abre um depósito a prazo (estado: aberto, financiado, ativo, vencido, resgatado).
2. O financiamento move dinheiro da conta para o depósito (lançamentos no razão).
3. A recompensa do comerciante entra no começo, como um lançamento separado.
4. No vencimento, o principal volta para a conta.
5. Cada passo vive dentro de um tenant, o banco parceiro, com sua moeda e seu fuso.

Contar essa história com código rodando vale mais do que listar tecnologias.

## Ordem sugerida

1. **Multi-tenant mais Keycloak.** É o núcleo da vaga e muda tudo, então vem primeiro.
2. **Razão como fonte da verdade e depósito a prazo.** O domínio do negócio, com máquina de estado e partidas dobradas em Postgres.
3. **Provedor simulado, webhooks e conciliação externa** com fila de operações, dono e prazo.
4. **Service Bus** atrás da interface de mensageria que já existe.
5. **KYC, Open Banking e Stripe** como adaptadores simulados.
6. **Agentes de IA:** `AGENTS.md`, guardrails e o servidor MCP com permissão restrita.
7. **Console de operações no front** e **roteiro de entrevista em inglês.**

## O front também conta

A vaga cita mensagens mortas que chegam a filas de operações com dono e prazo. Isso pede uma tela real: a fila de divergências, o explorador do razão por conta e por tenant, e a troca de tenant. É o que faz a demonstração parecer um produto, e é onde o redesenho Apple entra com mais força.

## O que dizer na entrevista

- **O que o lab prova hoje:** consistência sem transação distribuída (outbox, saga, idempotência), reconstrução de leitura a partir de eventos, razão que fecha, autenticação com posse por agregado e observabilidade ponta a ponta.
- **O que o lab ainda não prova:** multi-tenancy, integração externa, conciliação contra extrato de verdade, entrega em nuvem. Dizer isso com clareza e mostrar o plano é melhor do que fingir.
