# Decisão: distribuído aqui, monolito modular para começar um produto

Esta página registra por que o lab é um conjunto de serviços distribuídos e por que um time pequeno que começasse este mesmo produto do zero deveria partir de um monolito modular, com um schema por módulo e critérios explícitos para extrair um serviço. Assim, quem lê o código entende que a distribuição é o objeto de estudo, e não uma recomendação.

Versão em inglês: [en/MODULAR-MONOLITH.md](en/MODULAR-MONOLITH.md).

O repositório não tinha um formato de ADR. Esta página usa as seções clássicas (estado, contexto, decisão, consequências) e a mesma lógica da página de decisões do site público: o problema, a escolha e o preço.

## Estado

Aceita em 2026-12-14. Nada no código muda por causa dela: ela explica uma escolha que já existe e descreve outra para um contexto diferente.

## Contexto

O lab existe para estudar as partes difíceis de um sistema que move dinheiro, e várias delas só aparecem quando há mais de um processo e mais de um banco: a escrita dupla entre banco e broker, a saga que compensa um débito quando o crédito falha, a idempotência em cada borda, a entrega pelo menos uma vez, o consumidor que repete mensagem, a projeção que atrasa e a escala por atraso do Kafka. Num processo só, com uma transação só, a maior parte desses problemas simplesmente não acontece, e não daria para provar a solução.

Por isso o lab tem serviços separados (Accounts, Transfers, Ledger, Identity, BFF, AgentTools, FakeBank e os seis do checkout), cada um com o próprio banco, falando por HTTP com token de serviço ou por Kafka com outbox e inbox. O checkout ainda guarda os seis bancos no mesmo Postgres por conveniência, sem que nenhum consulte o banco de outro ([SAGA-CHECKOUT.md](SAGA-CHECKOUT.md)).

Um produto real começando com um time de cerca de dez pessoas tem outro problema: entender o domínio rápido e mudar de ideia barato. Microsserviço escala time e implantação, não código, e cobra adiantado em rede, observabilidade, versionamento de contrato e consistência eventual.

## Decisão

O lab continua distribuído, porque é isso que ele estuda. Já um produto novo com um time pequeno começaria como um monolito modular:

1. Um processo, um repositório, uma implantação.
2. Um módulo por contexto delimitado (contas, transferências, razão, identidade, checkout), cada um com domínio, aplicação e infraestrutura próprios, do jeito que cada serviço do lab já é organizado.
3. Um schema por módulo no mesmo Postgres. Nenhum módulo lê a tabela de outro: ele chama a porta pública do outro módulo ou reage a um evento dele.
4. As fronteiras travadas por teste de arquitetura, como o lab já faz em `tests/Architecture` (`A_service_never_references_another_service`, `Transfers_application_talks_to_accounts_only_through_a_port`), mais uma regra que proíbe consulta entre schemas.
5. Eventos entre módulos saindo por um outbox no mesmo banco, para que extrair um módulo depois troque só o transporte, não o modelo.

A troca de uma transferência por saga, nesse cenário, vira uma transação local entre dois schemas. O razão em partidas dobradas, a idempotência por referência e o event sourcing das contas continuam, porque resolvem problemas de dinheiro, não de distribuição.

## Critérios de extração

Um módulo sai do monolito quando pelo menos um destes sinais aparece e é medido, nunca por antecipação:

| Sinal | Como se mede | Exemplo no domínio |
|---|---|---|
| Escala diferente | O módulo precisa de muito mais réplicas, ou de outro perfil de máquina, do que o resto | Consumidores de antifraude, que no lab já escalam por atraso do Kafka ([ESCALA-KEDA.md](ESCALA-KEDA.md)) |
| Ritmo de implantação diferente | Um time quer implantar várias vezes ao dia e as implantações do monolito viram fila | O checkout, se as regras de venda passassem a mudar toda semana |
| Isolamento de falha | Uma falha do módulo derruba ou atrasa o caminho do dinheiro | Um provedor de banco lento segurando threads do razão |
| Fronteira de segurança ou regulação | O módulo guarda dado com outra exigência de acesso, auditoria ou certificação | Identidade e os dados pessoais cifrados por `Lab.Privacy` |
| Dono claro | Existe um time inteiro dedicado ao módulo e o acoplamento de código atrapalha esse time | Um time de pagamentos com plantão próprio, quando existir |

Antes de extrair, três condições precisam estar de pé: o módulo já não lê nenhuma tabela de outro schema, já publica os seus eventos pelo outbox e já tem um contrato versionado na porta pública. Com isso, a extração é mudar o transporte e a implantação.

## Consequências

- Quem lê o lab precisa saber que a distribuição é deliberada. Esta página e a de requisitos dizem isso, e o custo está à vista: mais processos para subir, mais contratos para manter e mais pontos de falha para observar.
- O monolito modular descrito aqui não foi construído nem medido. Ele é o caminho recomendado para outro contexto, com o lab servindo de referência para cada módulo.
- O que o lab prova vale para os dois desenhos: a separação em camadas, as portas e os testes de arquitetura são os mesmos, e é isso que torna a extração barata quando um critério aparecer.
