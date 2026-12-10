# Entrega e operação

Como o código vira imagem, como roda num cluster, como alguém fica sabendo quando quebra, e como seria no Azure.

| Parte | Estado | Onde |
|---|---|---|
| Imagens dos serviços | workflow escrito, build conferido, publicação só por tag | `.github/workflows/images.yml` |
| Cluster local | provado num k3s em contêiner | `deploy/k8s/`, `make k8s-up` |
| Alertmanager e SLOs | provado com testes de regra e com falha real | `infra/observability/`, [SLO.md](SLO.md) |
| Desenho para o Azure | escrito, **não compilado, não implantado** | `deploy/azure/main.bicep` |

## Imagens

`images.yml` constrói 8 imagens (accounts, ledger, agenttools, alertsink, fakebank, fakeservicebus, identity, transfers) e as publica em `ghcr.io/hengtan/event-sourcing-lab/<serviço>`.

- **Só publica quando você manda.** O gatilho é uma tag `v*` ou um disparo manual com `push` ligado. Um disparo manual sem `push` apenas constrói, o que serve para conferir que os Dockerfiles ainda funcionam sem publicar nada.
- Para publicar: `git tag v0.1.0 && git push origin v0.1.0`.
- A imagem do checkout (6 serviços num Dockerfile só, escolhidos por argumento) fica fora da lista por enquanto.
- Cada imagem leva o rótulo `org.opencontainers.image.source`, que liga o pacote ao repositório.

## Cluster local

`make k8s-up` sobe um k3s dentro de um contêiner Docker (`rancher/k3s`, versão fixa), constrói as três imagens, importa no cluster, cria o segredo a partir do seu `.env` e aplica os manifestos. Em cerca de 70 segundos, com as imagens em cache. `make k8s-down` remove o cluster.

O que roda lá: **ledger**, **fakebank** e **agenttools**, o suficiente para o fluxo do agente de ponta a ponta.

### O que os manifestos impõem

- **Namespace com Pod Security `restricted`.** Um pod sem `allowPrivilegeEscalation: false` é recusado na hora. Os três serviços passam: usuário não root, sistema de arquivos somente leitura (só `/tmp` e o volume de auditoria escrevem), todas as capacidades removidas, perfil seccomp padrão, sem token de conta de serviço montado.
- **Rede fechada por padrão.** Entrada negada para todos. O Ledger só aceita o agenttools e o fakebank, o fakebank só aceita o Ledger, e o agenttools aceita chamadas de fora.
- **Sondas de vida e de prontidão** em `/health`, limites de memória, estratégia `Recreate`.
- **O agenttools tem uma réplica, de propósito.** A cadeia de auditoria tem um único escritor. Duas réplicas bifurcariam a cadeia.
- **O segredo nunca fica no repositório.** O script o cria a partir do `.env`, que está no `.gitignore`.

### O que foi provado no cluster

- Os três pods ficam `Running` e prontos.
- O agente emite um token, lê um saldo de 42,42 e o balancete (`balanced: true`) pelo MCP, passando pelo cluster.
- Um pod fora do namespace alcança o agenttools e é **recusado** pelo Ledger e pelo FakeBank.
- Um pod comum no namespace `lab` é recusado pelo Pod Security.

### O que não está provado

- **O cluster é um k3s num contêiner privilegiado**, não um Kubernetes de produção, e tem um nó só. Nada foi dito sobre alta disponibilidade, atualização gradual ou escala.
- **O Ledger roda em memória lá dentro.** Sem EventStoreDB nem Postgres no cluster, o estado some quando o pod reinicia. Levar a persistência para o cluster é trabalho à parte.
- **Só 3 dos 14 serviços** foram para o cluster.
- **Sem Ingress, sem TLS, sem HPA.** O acesso foi por `port-forward`.
- **O filtro de rede do k3s responde "conexão recusada"**, e não "tempo esgotado". É bloqueio igual, mas o comportamento de outros plugins de rede pode diferir.

## Alertmanager e SLOs

Detalhes em [SLO.md](SLO.md). Resumo do que existe:

- Alertmanager (`make up-tracing` sobe a pilha; o perfil é `observability`) com duas rotas, `page` para crítico e `ticket` para aviso, e duas regras de inibição.
- 5 alertas de queima de orçamento (disponibilidade e latência) em duas janelas cada, mais as 7 regras que já existiam.
- Um **receptor de alertas** de teste (`Lab.AlertSink.Api`, porta 5093) que guarda o que o Alertmanager mandou e o mostra em `GET /alerts`.
- `make slo-test`: valida as regras, roda 10 cenários sintéticos (6 de SLO e 4 do alerta de atraso Kafka) e valida a configuração do Alertmanager. Roda também no CI.

**Prova em tempo real:** com o banco parceiro parado, 40% das conciliações do Ledger voltaram 503. Os alertas chegaram ao receptor na rota `page`, e as queimas mais lentas ficaram suprimidas.

## Azure

`deploy/azure/main.bicep` descreve o que seria implantado: Container Apps (ledger e agenttools, ambos com entrada interna), Service Bus Standard com um tópico por fluxo, deduplicação de 10 minutos, 5 entregas antes da fila de mensagens mortas, PostgreSQL Flexível, Key Vault com RBAC, identidade gerenciada e Log Analytics. Autenticação local do Service Bus desligada, só identidade.

### Decisões que o desenho toma

- **Sem chave de conexão do Service Bus.** A identidade gerenciada recebe os papéis de remetente e de receptor.
- **O segredo de assinatura é um parâmetro obrigatório e seguro**, sem valor padrão. O Key Vault o guarda e o Container App o lê por referência.
- **Sem EventStoreDB gerenciado no Azure.** O desenho não tenta resolver isso. As saídas são rodá-lo num Container App com disco persistente, usar o serviço da Kurrent, ou trocar o armazenamento de eventos por um sobre PostgreSQL. É uma decisão aberta, e o Bicep deixa o Ledger apontando para o Postgres.

### Não compilado, não implantado

- **Não há a CLI do Bicep nem uma conta Azure aqui.** O arquivo nunca passou por `az bicep build`, e é provável que precise de ajustes de sintaxe ou de versão de API.
- **Os identificadores dos papéis do Service Bus foram escritos de memória** e precisam ser conferidos contra a documentação antes do uso.
- **Sem rede privada.** O Postgres e o Key Vault ficam com acesso público habilitado, o que um ambiente real não aceitaria.
- **Sem estimativa de custo.** O dimensionamento é de laboratório.
