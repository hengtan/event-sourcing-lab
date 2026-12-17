# Entrega e operação

Esta página mostra como o código vira imagem, como uma imagem promovida chega ao servidor, como ele roda num cluster, como alguém fica sabendo quando algo quebra e como seria a implantação no Azure.

| Parte | Estado | Onde |
|---|---|---|
| Imagens dos serviços | construídas uma vez por commit no CI, testadas pelo digest nos pull requests e promovidas no `main`; a tag de versão e o deploy pelo digest estão escritos, mas ainda não rodaram | `docker-bake.hcl`, `.github/workflows/ci.yml`, [PIPELINE-DE-CI.md](PIPELINE-DE-CI.md) |
| Console e arquivos de deploy em imagem | o `console` e a imagem `release` saem do commit no CI e são buscados sem credencial nos pull requests; a promoção da imagem `release` rodou no `main` no run 49911782714, e a busca feita pelo próprio servidor ainda não rodou | `clients/web/Dockerfile`, `deploy/release/Dockerfile`, `scripts/vps/fetch-release.sh` |
| Deploy automático a cada `main` verde | pronto, não ligado: o workflow é testado contra um `ssh` falso e vigiado por uma guarda no CI, mas fica inerte até o dono ligar a variável `LAB_CD`, e o hook nunca foi instalado no servidor | `.github/workflows/deploy.yml`, `scripts/cd-deploy.sh`, [DEPLOY.md](DEPLOY.md) |
| Cluster local | provado num k3s em contêiner | `deploy/k8s/`, `make k8s-up` |
| Escala pelo atraso do Kafka | KEDA visto ao vivo num nó, manifestos validados no CI | `deploy/k8s/scaling/`, `make k8s-keda`, [ESCALA-KEDA.md](ESCALA-KEDA.md) |
| Alertmanager e SLOs | provado com testes de regra e com falha real | `infra/observability/`, [SLO.md](SLO.md) |
| Desenho para o Azure | compilado e verificado pelo linter no CI, **não implantado** | `deploy/azure/main.bicep`, `make bicep-check` |

## Imagens

O job `images` do CI constrói, a cada commit, as 16 imagens de serviço, o site público (`docs`), a edição de estudo (`study`) e o console (`console`) numa única execução do `docker buildx bake` e as publica em `ghcr.io/hengtan/event-sourcing-lab/<nome>:sha-<commit>`. Os jobs que sobem os serviços puxam esses digests em vez de construir, o que já rodou nos pull requests do próprio repositório. O deploy da VPS foi escrito para puxar os mesmos digests, mas ainda não rodou contra o servidor. O passo a passo, com os tempos medidos e o que ainda espera a primeira execução, está em [PIPELINE-DE-CI.md](PIPELINE-DE-CI.md).

- Antes de construir, o `images` espera pelo job `guardrails` (varredura de segredo, guarda do pipeline, lint dos workflows, arquivos do compose e impressões digitais dos docs), então nada é publicado a partir de um commit que falha numa dessas checagens.
- Num push no `main`, depois de todos os jobs passarem, o check agregado `ci-ok` incluído, o job `promote` põe a tag `main` em cada digest testado e grava o `release.json` (commit, run e o digest de cada imagem) como artefato do run. Ele já rodou no `main`, nos runs 49692027374, 49693799292 e 49712617424, e com o `ci-ok` e a conferência das assinaturas no run 49911782714.
- O console deixou de depender de uma estação de trabalho: o `clients/web/Dockerfile` o compila a partir do commit com o mesmo `scripts/vps/build-console.sh` do deploy, e a imagem só carrega os arquivos em `/dist`. A imagem `release`, construída logo depois que os digests existem, leva o `release.json`, o `deploy/vps` inteiro (compose e Caddyfile), o seed e o smoke daquele commit. Com as duas públicas, o `scripts/vps/fetch-release.sh <commit> <diretório>` obtém tudo o que um deploy usa a partir do commit e de um `docker pull` anônimo, e recusa um commit que o CI não promoveu. O `promote` põe na imagem `release` a tag `promoted-<commit>`, que é a única em que o script confia, e isso já rodou no run 49911782714. O hook de deploy do servidor usa o script para buscar a release, e o workflow `deploy` chama esse hook a cada `main` verde, mas nenhum dos dois rodou no servidor ainda ([DEPLOY.md](DEPLOY.md)).
- Uma tag `v*` não constrói nada: o `images.yml`, que também ainda não rodou, lê o `release.json` do run de CI bem-sucedido daquele commit no `main` e põe a tag da versão e `latest` nos mesmos digests. Para publicar uma versão, rode `git tag v0.1.0 && git push origin v0.1.0` num commit que já passou no CI do `main`.
- Todas as imagens de serviço saem de um Dockerfile só, `src/Services/Dockerfile`, que compila uma vez os 16 hosts listados em `src/Services/Services.slnf` e tem um alvo por serviço (`--target ledger`, `--target orders` e assim por diante). O `docker-bake.hcl`, o compose local, o da VPS e os scripts do k8s usam esse arquivo, então um serviço novo entra no `.slnf`, no laço de publish, ganha um alvo e entra na lista `SERVICES` do bake.
- Cada imagem leva os rótulos `org.opencontainers.image.source`, que liga o pacote ao repositório, e `org.opencontainers.image.revision`, com o commit.
- Um pull request vindo de fork não tem permissão de escrita em pacotes, então lá cada job de pilha constrói as próprias imagens, como antes. Esse caminho está escrito, mas nenhum fork o exercitou ainda.

## Cluster local

O `make k8s-up` sobe um k3s dentro de um contêiner Docker (`rancher/k3s`, versão fixa), constrói as três imagens, importa todas no cluster, cria o segredo a partir do seu `.env` e aplica os manifestos. Com as imagens em cache, isso leva cerca de 70 segundos, e o `make k8s-down` remove o cluster.

Lá dentro rodam o **ledger**, o **fakebank** e o **agenttools**, o suficiente para o fluxo do agente de ponta a ponta. O `make k8s-keda` acrescenta, no mesmo cluster, o KEDA, um Kafka, um Postgres e os consumidores `antifraud` e `invoices` com escala pelo atraso, como mostra o [ESCALA-KEDA.md](ESCALA-KEDA.md).

### O que os manifestos impõem

- O namespace usa Pod Security `restricted`, então um pod sem `allowPrivilegeEscalation: false` é recusado na hora. Os três serviços passam: usuário não root, sistema de arquivos somente leitura (só `/tmp` e o volume de auditoria escrevem), todas as capacidades removidas, perfil seccomp padrão e nenhum token de conta de serviço montado.
- A rede é fechada por padrão, com entrada negada para todos. O Ledger só aceita o agenttools e o fakebank, o fakebank só aceita o Ledger, e o agenttools aceita chamadas de fora.
- Há sondas de vida e de prontidão em `/health`, limites de memória e estratégia `Recreate`.
- O agenttools tem uma réplica só, de propósito, porque a cadeia de auditoria tem um único escritor e duas réplicas bifurcariam a cadeia.
- O segredo nunca fica no repositório: o script o cria a partir do `.env`, que está no `.gitignore`.

### O que foi provado no cluster

- Os três pods ficam `Running` e prontos.
- O agente emite um token, lê um saldo de 42,42 e o balancete (`balanced: true`) pelo MCP, passando pelo cluster.
- Um pod fora do namespace alcança o agenttools, mas é **recusado** pelo Ledger e pelo FakeBank.
- Um pod comum no namespace `lab` é recusado pelo Pod Security.

### O que não está provado

- O cluster é um k3s num contêiner privilegiado, não um Kubernetes de produção, e tem um nó só. Por isso nada se afirma sobre alta disponibilidade nem atualização gradual. A escala dos dois consumidores pelo atraso foi vista ao vivo, mas num nó só, então ela prova o comportamento do KEDA, não capacidade.
- O Ledger roda em memória lá dentro. Como não há EventStoreDB nem Postgres no cluster, o estado some quando o pod reinicia, e levar a persistência para o cluster é trabalho à parte.
- Só 5 dos 14 serviços foram para o cluster: os 3 da base e os 2 consumidores da escala.
- Não há Ingress nem TLS, e o acesso foi feito por `port-forward`. O único HPA é o que o KEDA cria para cada consumidor.
- O filtro de rede do k3s responde "conexão recusada", e não "tempo esgotado". O bloqueio é o mesmo, mas outros plugins de rede podem se comportar de outro jeito.

## Alertmanager e SLOs

Os detalhes estão em [SLO.md](SLO.md). Em resumo, existe hoje:

- O Alertmanager (o `make up-tracing` sobe a pilha, e o perfil é `observability`), com duas rotas, `page` para crítico e `ticket` para aviso, e duas regras de inibição.
- 5 alertas de queima de orçamento (disponibilidade e latência), em duas janelas cada, além das 7 regras que já existiam.
- Um **receptor de alertas** de teste (`Lab.AlertSink.Api`, porta 5093), que guarda o que o Alertmanager mandou e mostra tudo em `GET /alerts`.
- O `make slo-test`, que valida as regras, roda 10 cenários sintéticos (6 de SLO e 4 do alerta de atraso Kafka) e valida a configuração do Alertmanager. Ele também roda no CI.

A prova em tempo real foi parar o banco parceiro: 40% das conciliações do Ledger voltaram 503, os alertas chegaram ao receptor na rota `page` e as queimas mais lentas ficaram suprimidas.

## Azure

O `deploy/azure/main.bicep` descreve o que seria implantado: Container Apps (ledger e agenttools, ambos com entrada interna), Service Bus Standard com um tópico por fluxo, deduplicação de 10 minutos e 5 entregas antes da fila de mensagens mortas, PostgreSQL Flexível, Key Vault com RBAC, identidade gerenciada e Log Analytics. A autenticação local do Service Bus fica desligada, ou seja, só a identidade entra.

### Decisões que o desenho toma

- O Service Bus não usa chave de conexão. A identidade gerenciada recebe os papéis de remetente e de receptor.
- O segredo de assinatura é um parâmetro obrigatório e seguro, sem valor padrão. O Key Vault o guarda e o Container App o lê por referência.
- Não existe EventStoreDB gerenciado no Azure, e o desenho não tenta resolver isso. As saídas são rodá-lo num Container App com disco persistente, usar o serviço da Kurrent ou trocar o armazenamento de eventos por um sobre PostgreSQL. A decisão segue aberta, e o Bicep deixa o Ledger apontando para o Postgres.

### Compilado no CI

O `make bicep-check` (`scripts/bicep-check.sh`) roda `bicep build` e `bicep lint` em todo arquivo `.bicep` versionado. A cada push, no job `checks`, que roda em paralelo ao build .NET, o CI baixa a CLI 0.49.2 do Bicep, confere o SHA-256 do binário e roda esse alvo.

- Todas as regras do linter estão como erro em `deploy/azure/bicepconfig.json`, inclusive as que vêm desligadas por padrão (segredo em saída, parâmetro seguro com valor padrão, URL de ambiente fixa, `dependsOn` desnecessário, variável e parâmetro sem uso). O script também falha em qualquer aviso do compilador.
- A exceção é `use-recent-api-versions`, que só avisa. Essa regra mede a idade da versão de API contra a data de hoje, então o mesmo arquivo passaria hoje e quebraria daqui a alguns meses sem mudança nenhuma. Como uma versão antiga é manutenção, e não defeito, o aviso só aparece no log do CI.
- A primeira compilação achou um erro real. O recurso de assinatura do Service Bus se chamava `subscription`, o que escondia a função `subscription()` usada no `tenantId` do Key Vault (BCP265), e por isso o arquivo nunca teria compilado. Hoje o recurso se chama `ledgerSubscription`.
- As versões de API foram atualizadas para versões estáveis (sem `-preview`) com menos de dois anos, porque todas passavam disso e o Service Bus usava uma `preview`. A compilação confere as propriedades contra o esquema dessas versões: uma propriedade desconhecida ou de tipo errado gera aviso do compilador, e aviso derruba o CI.

### Não implantado

- Não há conta Azure aqui. Compilar prova sintaxe, tipos e esquema das propriedades, mas não prova que o ARM aceita a implantação. O `what-if` precisa de uma assinatura e de um grupo de recursos, então não roda, e quotas, nomes já ocupados, regiões sem o SKU e permissões só aparecem numa implantação real.
- Os identificadores dos papéis do Service Bus e do Key Vault foram escritos de memória, e o compilador não os confere, porque aceita qualquer GUID. Eles precisam ser conferidos contra a documentação antes do uso, e nenhuma atribuição foi criada de verdade.
- Não há rede privada: o Postgres e o Key Vault ficam com acesso público habilitado, o que um ambiente real não aceitaria.
- Não há estimativa de custo, já que o dimensionamento é de laboratório.
