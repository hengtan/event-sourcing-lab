# Pipeline de CI: construir uma vez e promover pelo digest

Com esta página você entende o que cada job do `.github/workflows/ci.yml` faz, por que ele existe, quanto o pipeline leva e como ele foi desenhado para que a imagem que passou nos testes seja exatamente a que chega à VPS. Ela também explica as checagens baratas que rodam antes de qualquer imagem ser publicada, o check único que resume cada workflow e que a regra do `main` deve exigir, como um servidor busca sozinho tudo o que uma release implanta, o caminho de pull request vindo de fork, o script que impede o CI de perder testes, as regras que valem para todo workflow (actions presas pelo commit, token fora do `.git/config`, tempo máximo por job e permissão de escrita só onde ela é usada), as perguntas que o CI faz ao sistema depois do tráfego, o workflow que entrega cada `main` verde ao servidor e o caminho de emergência que constrói na própria VPS.

Versão em inglês: [en/CI-PIPELINE.md](en/CI-PIPELINE.md).

## O que já rodou e o que só está escrito

Parte do pipeline só dispara num push no `main`, numa tag `v*`, num pull request de fork ou num deploy feito à mão, e nem todos esses eventos aconteceram depois que cada parte foi escrita. Por isso vale separar o que foi provado do que ainda espera a primeira execução:

| Parte | Estado |
|---|---|
| `images`, os jobs de pilha puxando pelo digest e o `docs-image` contra a imagem `study` | rodou em pull request do próprio repositório, com os digests conferidos no log |
| `guardrails` barrando o `images` | rodou: no run 49733812216, disparado à mão num branch de prova em que uma fonte de página pública mudou sem a página ser reconhecida, o `guardrails` falhou em 21 s, o `images` e os jobs de pilha foram pulados e nada foi construído nem publicado |
| `ci-ok` e `docs-ok` | rodaram verdes e vermelhos: verdes nos runs 49733699928 e 49733699927; `ci-ok` vermelho no run 49731809062, em que só o `checks` falhou, e no 49733812216, em que os jobs pulados e cancelados contaram como falha; `docs-ok` vermelho no run 49733816420 |
| Regra do `main` exigindo `ci-ok` e `docs-ok` | não existe: o ruleset `main` do repositório impede apagar o branch e forçar push e exige pull request, mas não exige nenhum check, então um pull request vermelho ainda pode ser mesclado |
| `promote` (tag `main` e `release.json`) | rodou no `main`, nos runs 49692027374, 49693799292 e 49712617424. Dependendo também do `ci-ok`, rodou no run 49911782714, do commit `e9e9841` |
| Imagens `console` e `release`, buscadas sem credencial e conferidas no `docs-image` | rodaram em pull request do próprio repositório, no run 49733239639: o `docs-image` buscou as duas sem credencial e os três passos novos passaram |
| `promote` conferindo a imagem `release`, marcando `promoted-<commit>` e buscando a release só pelo commit | rodou no `main`, no run 49911782714: os passos que conferem a imagem `release`, põem as tags `main` e `promoted-<commit>` e buscam a release de volta só pelo commit, sem credencial, terminaram com sucesso |
| Um servidor buscando a release com `scripts/vps/fetch-release.sh` | o hook de deploy do servidor já o usa ([DEPLOY.md](DEPLOY.md)), mas o hook não está instalado, então ele nunca rodou na VPS |
| Tag de versão pelo `images.yml` | escrito, ainda não rodou: só dispara numa tag `v*` |
| Caminho de pull request de fork | escrito, ainda não rodou: nenhum fork abriu pull request |
| Deploy da VPS pelo digest (`scripts/deploy-vps.sh`) | escrito, ainda não rodou contra o servidor |
| `supply-chain` (SBOM, assinatura keyless e atestação de cada digest) | rodou no pull request #42, no run 49870240253: o syft gerou um SBOM para cada uma das 19 imagens e para a `release`, o cosign assinou e atestou os 20 digests e o `scripts/verify-signatures.sh` conferiu os 20 contra `ci.yml@refs/pull/42/merge` e o commit do run. Contra um desses digests, a mesma checagem rodada à mão com o cosign 3.1.6 falhou quando o ref era `refs/heads/main` e quando o commit era outro, e falhou com `no signatures found` contra a `release` que estava na tag `main`, promovida antes desta mudança |
| `promote` conferindo assinatura e SBOM antes de gravar o `release.json` | rodou no `main`, no run 49911782714, com o `scripts/verify-signatures.sh` preso a `refs/heads/main` e ao commit do push |
| Workflow `deploy`, que entrega cada `main` verde pelo hook do servidor | escrito, inerte e nunca rodou: o job só segue com a variável `LAB_CD` ligada, e o environment `production` e os três secrets ainda não existem. O `scripts/cd-deploy.sh` passa em 38 cenários contra um `ssh` falso (`make cd-test`) e o `scripts/cd-guard.py` recusa o workflow afrouxado, regra por regra |
| Deploy da VPS conferindo as assinaturas | escrito e testado com um cosign falso (`make verify-signatures-test`), ainda não rodou contra o servidor |
| Dependabot (`.github/dependabot.yml`) | escrito; o GitHub só passa a ler o arquivo depois que ele chega ao `main`, então nenhum pull request de atualização foi aberto ainda |
| Actions presas pelo SHA, `persist-credentials: false`, `timeout-minutes` em todo job e escopos de escrita nomeados por job | rodou no pull request que trouxe a regra, com o `scripts/workflow-hygiene.py` verde no `guardrails`. O `deploy` do Pages, o `retag` do `images.yml` e o `ledger-model` noturno ainda não rodaram com os pins, porque só disparam no `main`, numa tag `v*` ou no agendamento |
| Invariantes depois do tráfego (`scripts/ci-invariants.py`) e logs completos em artefato | as invariantes rodaram verdes no `contracts-and-front` e nas três partes do `e2e` do run 49818224620, cada job lendo o trial balance de `br`, `default`, `uk` e `us`, seis tabelas de outbox (`antifraud`, `inventory`, `invoices`, `notifications`, `orders`, `payments`) e seis tópicos de dead letter. No mesmo run um teste de tempo do `integration` falhou por motivo alheio a esta mudança, e o caminho de falha gravou o artefato `compose-logs-integration-accounts`, com 186 KB e validade de sete dias |

Quando cada um rodar pela primeira vez, esta tabela muda junto com o número do run que o prova.

## O grafo de jobs

```text
guardrails ─> images ─┬─> supply-chain ────────┐
                      ├─> contracts-and-front ─┤
                      ├─> e2e (3 partes) ──────┤
                      ├─> docs-live ───────────┤
                      ├─> docs-image ──────────┤
                      └─> vps-boot ────────────┤
checks ────────────────────────────────────────┤
build-and-unit ────────────────────────────────┼─> ci-ok (sempre roda) ─> promote (só em push no main)
integration (4 grupos) ────────────────────────┘

deploy.yml: ci verde num push no main ─> Deploy to production (environment production, só com LAB_CD ligado)
```

| Job | Por que existe | Espera por |
|---|---|---|
| `guardrails` | As checagens que levam segundos e não sobem nada: varredura de segredo, o guarda do pipeline, lint e higiene dos workflows, os dois arquivos do compose, a política de endurecimento do compose da VPS e as impressões digitais dos docs públicos | nada |
| `images` | Constrói as 16 imagens de serviço, o site público (`docs`), a edição de estudo (`study`) e o console (`console`) numa única execução do `docker buildx bake`, empurra tudo para o GHCR com a tag `sha-<commit>` e publica o mapa nome para digest. Com o mapa pronto, constrói a imagem `release`, que leva o `release.json` e os arquivos de deploy do commit | `guardrails` |
| `supply-chain` | O único job com token OIDC (`id-token: write`). Gera um SBOM SPDX de cada digest que o `images` publicou e da imagem `release`, assina cada digest sem chave com o cosign, anexa o SBOM como atestação, confere as duas coisas e guarda os SBOMs no artefato `sbom` | `images` |
| `checks` | O seed da demo, docs visuais, regras de alerta e SLO, manifestos do Kubernetes e do KEDA, Bicep, o build do portal de docs, a checagem do roteiro de 12 minutos (`docs-public/tests/walkthrough.test.mjs`), os testes do script que busca uma release, os testes da checagem de assinatura e os testes dos próprios guardrails | nada |
| `build-and-unit` | Compila a solução com aviso tratado como erro, roda o replay contra os arquivos aprovados, os testes unitários e, sozinhos no runner, os de paridade de tempo | nada |
| `integration` | Quatro grupos de testes de integração contra a infraestrutura real (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO e, num grupo, Keycloak), sem imagem de serviço, a não ser o simulador de Service Bus (veja a exceção abaixo). O quarto grupo roda só os testes de caos no broker, que matam o contêiner do Kafka, por isso nunca dividem o broker com outra suíte, e o `scripts/ci-trx-ran.py` reprova a etapa se nenhum deles rodou ou se algum se pulou ([MENSAGERIA.md](MENSAGERIA.md)) | nada |
| `contracts-and-front` | Contratos OpenAPI em dia, client tipado, front, a gravação em vídeo da parte de console das cinco paradas do roteiro de 12 minutos, com o cliente de outro banco abrindo uma conta que não é dele (artefato `tour-video`) e o e2e de sessão curta contra os serviços rodando | `images` |
| `e2e` | O e2e de navegador com acessibilidade, dividido em três pilhas | `images` |
| `docs-live` | Portal de docs contra os serviços (Schemathesis, exemplos, snippets, Try it) | `images` |
| `docs-image` | Sobe a imagem `study` que a VPS roda, em `/estudo`, e passa nela os testes de navegação, troca de idioma, política de segurança e axe; sobe também a imagem `docs` e confere as rotas que o health check da VPS usa; por fim busca a imagem `release` e o console sem credencial, compara com o commit e serve o console atrás do Caddyfile da mesma release | `images` |
| `vps-boot` | Sobe o `deploy/vps/docker-compose.yml` no runner com a biblioteca do deploy, confere o endurecimento de cada contêiner com `docker inspect` e `docker top`, semeia e roda o smoke público atrás de um Caddy com CA local ([DEPLOY.md](DEPLOY.md)) | `images` |
| `ci-ok` | Roda sempre, mesmo depois de uma falha ou de um cancelamento, e só fica verde quando todos os jobs acima terminaram com sucesso. É o check que a regra do `main` deve exigir | todos, menos o `promote` |
| `promote` | Só num push no `main`, depois de todos os outros jobs passarem: confere a assinatura e o SBOM de cada digest, confere a imagem `release`, põe a tag `main` em cada digest testado, marca a `release` como `promoted-<commit>` e guarda o `release.json` | todos, o `ci-ok` incluído |

Só o `images` espera pelo `guardrails`, e só os jobs que precisam dos serviços esperam pelo `images`. Os que usam apenas infraestrutura (`checks`, `build-and-unit` e a matriz de integração) começam no primeiro segundo, então o tempo total é o do caminho `guardrails`, `images` e o job de pilha mais lento, mais os segundos do `ci-ok`.

## Guardrails antes de publicar

O `images` é o único job que escreve no registro num pull request, e ele começava no primeiro segundo, ao lado da varredura de segredo. Um commit com uma chave no código tinha as 18 imagens construídas e publicadas no GHCR, que é público, enquanto o `checks` ainda procurava a chave. Agora o `images` espera pelo `guardrails`, um job que não sobe nenhum container de serviço e termina em cerca de 20 s (18 s no run 49733699928, e 21 s quando falhou no run 49733812216), e os jobs que não publicam continuam sem esperar por ninguém.

O job roda seis passos, e o `make guardrails` roda os mesmos seis, na mesma ordem, na sua máquina:

| Passo | O que ele barra |
|---|---|
| `scripts/secret-scan.sh --all` | um segredo em qualquer arquivo versionado |
| `python3 scripts/ci-test-coverage.py` | um projeto de teste que nenhum job roda, ou uma das travas do grafo afrouxada (veja "O guarda do pipeline") |
| `scripts/actionlint.sh` | um workflow inválido ou um script de shell com erro, nos workflows e nas actions compostas |
| `python3 scripts/workflow-hygiene.py` | uma action presa por tag, um checkout que guarda o token, um job sem `timeout-minutes` uma permissão de escrita no nível do workflow ou um `write-all` no nível do job (veja "Regras de todo workflow") |
| `scripts/compose-check.sh` | um arquivo do compose que não resolve, o do laboratório (`infra/docker-compose.yml`) ou o da VPS (`deploy/vps/docker-compose.yml`) |
| `scripts/docs-check.sh` | uma fonte de página pública que mudou sem a página ter sido relida |

O que o `guardrails` garante é que nada é publicado a partir de um commit que falha numa dessas seis checagens. Ele não espera pelos testes: uma imagem `sha-<commit>` continua sendo publicada antes de os testes terminarem, e é por isso que só o `promote`, depois de tudo verde, põe a tag `main`.

Para caber antes do `images`, a varredura de segredo precisou ficar mais rápida. Ela abria um `grep` por padrão para cada arquivo, 14 processos para cada um dos cerca de 1.500 arquivos versionados, e levava 48 s no runner (run 49712617424) e 222 s num laptop. Agora um único `grep` com os 14 padrões decide se o arquivo tem alguma ocorrência, e só o arquivo suspeito passa pelos padrões um a um para achar a linha, o que dá 7 s no runner (run 49731809062) e 16 s no mesmo laptop. A reescrita também fechou um defeito que deixava passar um arquivo com milhares de ocorrências, descrito em [AGENTES.md](AGENTES.md).

O `scripts/compose-check.sh` roda `docker compose config --quiet` nos dois arquivos com todos os perfis ligados. Uma variável obrigatória (`${NOME:?}`) recebe um valor de enfeite só para a checagem, porque o que interessa é a forma do arquivo, e uma variável sem padrão que ninguém declarou reprova, porque ela subiria vazia. No arquivo do laboratório, declarar é estar no `.env.example`.

Os testes dos próprios guardrails ficam em `tests/Scripts/ci-guards.test.py`. São 49 testes, e a maioria quebra uma regra por vez numa cópia e espera a recusa. Eles rodam com `make guards-test` e, no CI, ficam no fim do `checks`, fora do caminho que leva ao `images`.

## Um check por workflow: `ci-ok` e `docs-ok`

Uma regra de branch exige checks pelo nome, e o `ci.yml` tem nove jobs antes do agregado, dois deles matrizes cujos nomes mudam quando um grupo entra ou sai. Exigir cada nome é frágil, e existe uma armadilha pior: o GitHub trata como aprovado um check exigido que foi pulado, então um job que deixa de rodar porque a dependência dele falhou não impede o merge. Por isso cada workflow termina num job agregado, `ci-ok` no `ci.yml` e `docs-ok` no `docs.yml`, e são esses dois nomes que a regra do `main` deve exigir.

O agregado depende de todos os jobs do workflow, menos o que publica (`promote` num, `deploy` no outro), e roda com `if: always()`, de modo que nunca é pulado. O único passo dele entrega o `toJSON(needs)` ao `scripts/ci-ok.py`, que imprime o resultado de cada job, grava a mesma tabela no resumo do run e só termina com zero quando todos os resultados são `success`. Os resultados `failure`, `cancelled` e `skipped` contam como vermelho, e uma lista vazia ou ilegível também, para que um erro de configuração não vire verde. Não existe lista de jobs que podem ser pulados, porque nenhum job desse grafo é pulado num run saudável: no pull request de fork o `images` termina com sucesso e com o mapa vazio, em vez de ser pulado.

O `promote` passou a depender também do `ci-ok`, e o `deploy` dos docs, do `docs-ok`. Como o `if:` deles continua sem função de status, um agregado vermelho impede a publicação.

Três runs mostram o comportamento. No 49731809062 só o `checks` falhou e o `ci-ok` terminou com `ci-ok: not green: checks`. O `promote` também foi pulado ali, mas isso não prova a trava, porque o run era de pull request, e num pull request o `promote` é pulado pela condição de evento mesmo quando tudo passa. No 49733812216 o `guardrails` falhou, o `images` e os jobs de pilha foram pulados, os outros foram cancelados à mão, e mesmo assim o `ci-ok` rodou e listou os nove jobs como não verdes. No 49733699928, com tudo verde, ele passou em 6 s.

A regra do `main` ainda não exige esses checks, e criá-la é uma decisão do dono do repositório. O ruleset `main` que existe hoje impede apagar o branch e forçar push e exige pull request. Falta acrescentar a ele a regra de status checks obrigatórios com os contextos `ci-ok` e `docs-ok`, vindos do GitHub Actions, sem exigir que o branch esteja atualizado com o `main`, para que pull requests paralelos não fiquem um na fila do outro. Nenhum check de workflow filtrado por caminho deve entrar nessa lista, porque um check exigido que nunca é reportado deixa o pull request esperando para sempre.

## Lint dos workflows

O `scripts/actionlint.sh` roda o actionlint 1.7.12 a partir da imagem `rhysd/actionlint`, fixada pelo digest, que já traz o shellcheck 0.11.0. O container roda sem rede, com o repositório montado só para leitura e com o usuário de quem chamou o script, porque o usuário padrão da imagem não consegue entrar num checkout com modo 0700 (foi assim que cinco testes do lint falharam no run 49731809062). O actionlint confere a sintaxe dos workflows e as expressões `${{ }}` e passa cada bloco `run:` pelo shellcheck.

Ele não olha o `run:` das actions compostas, e é lá que a `lab-stack` e a `lab-env` guardam boa parte do shell do pipeline. O `scripts/action-scripts.py` extrai cada script dessas actions para um arquivo cujas linhas coincidem com as do `action.yml`, de modo que o aviso do shellcheck aponta a linha certa, e recusa três coisas: uma expressão `${{ }}` dentro do script (o valor tem de chegar por `env:`, senão o texto de um input vira código), um `shell:` que não seja bash e um bloco dobrado (`>`), cujas linhas seriam unidas.

Na primeira execução o lint achou seis problemas, todos corrigidos junto com ele. No `ci.yml`, um `export VAR="$(...)"` escondia o código de saída do comando (SC2155). Na `lab-stack`, duas expressões eram interpoladas direto no script (SC2296, e o SC2193 que vinha junto na comparação do tipo de pilha) e hoje chegam por `env:`, e a lista de serviços e o comando do compose, que eram expandidos sem aspas (SC2086), viraram arrays.

## Impressões digitais dos docs no gancho

Cada página pública declara as fontes de que depende, e o `docs-public/sources.lock.json` guarda a impressão digital de cada uma. Essa conferência já rodava no job `public` do `docs.yml`, depois de instalar as dependências e antes dos testes e do build. O `scripts/docs-check.sh` roda só a conferência (`node docs-public/build/sources.mjs check`, que usa apenas módulos nativos do Node) em cerca de 1 s num laptop e 2 s no runner, e por isso ela entrou em mais dois lugares: no `guardrails` e, com `--staged`, no gancho de pré-commit.

Uma troca de versão de dependência não reprova essa checagem, e não é por exceção na impressão digital. O laboratório usa o gerenciamento central de pacotes do NuGet (`ManagePackageVersionsCentrally` no `Directory.Build.props`), então as versões moram só no `Directory.Packages.props` da raiz, e nenhuma página o cita. Os `*.csproj` das pastas de serviço não carregam versão: quando mudam, é estrutura, como uma referência de projeto, um pacote novo ou o framework, e isso deve, sim, sinalizar a página. Os `package-lock.json` ficam em `clients/`, `docs-site/` e `docs-public/`, e nenhuma dessas pastas é fonte de página. O `docs-public/tests/sync.test.mjs` fixa essa condição: ele falha se o gerenciamento central sair do `Directory.Build.props`, se um `.csproj` dentro de uma fonte ganhar `Version=` ou `VersionOverride=` num pacote, ou se uma fonte passar a conter o `Directory.Packages.props` ou um arquivo de lock. Se algum dia isso acontecer, a decisão de deixar esses arquivos fora da impressão digital volta à mesa com o caso real na frente.

As capturas do console na home da documentação seguem a mesma ideia, com uma impressão digital própria. O `make screenshots` roda o `clients/web/e2e-captures/console.capture.ts`, que abre o console com os dados fixos de demonstração do `clients/web/e2e/stubbed.ts` e um relógio travado, sem nenhum serviço por trás, e grava três telas (uma conta, uma transferência concluída e uma transferência que se desfez) em inglês e português, claro e escuro, em `docs/imagens/console`. Em seguida ele roda o `node docs-public/build/captures.mjs record`, que parte do `main.tsx`, do `App.tsx`, do shell, das telas capturadas e do script de captura e segue cada import até o fim, incluindo a barra de busca e o resto da topbar, e o código do `@lab/api-client` pelo mesmo alias que o Vite usa. Depois grava o hash de cada um desses arquivos e de cada imagem no `docs/imagens/console/captures.lock.json`. Três coisas ficam de fora: os imports só de tipo, que o TypeScript apaga antes de qualquer coisa rodar, os pacotes de terceiros, que o lockfile trava, e as telas das rotas que as capturas nunca abrem, que o `CAPTURE_ROOTS.offScreen` do `docs-public/build/captures.mjs` lista uma a uma. Um import novo é seguido sem ninguém precisar listá-lo, e um nome dessa lista que o `App.tsx` não importa mais faz a checagem falhar. A gravação se recusa a rodar quando uma fonte é mais nova que uma imagem, então o lock não sai sem uma captura antes. Essa trava compara datas de modificação, então prova a ordem dos arquivos no disco de quem gravou, não que uma captura rodou de verdade: dar `touch` nas imagens antes de gravar assinaria imagens velhas, e só o diff das imagens no pull request mostra isso. O `docs-public/tests/captures.test.mjs` roda no job `public` do `docs.yml` e falha, dizendo qual arquivo, quando uma tela capturada mudou depois da captura, quando uma imagem falta ou difere da que foi gravada, quando um import não pode ser seguido, ou quando uma tela deixada de fora não é mais importada. Uma tela que as capturas não mostram, como o checkout ou o analytics, fica fora da impressão digital. As imagens nunca são comparadas pixel a pixel, porque a renderização muda de uma máquina para outra, e também não são tiradas contra a pilha rodando, já que isso exigiria todos os serviços e um usuário semeado e desenharia datas e ids diferentes a cada execução. Por isso elas provam o que o console desenha com dados de demonstração, não o que os serviços de verdade respondem.

No gancho o que importa é o que vai entrar no commit, não o que está na árvore de trabalho. O `--staged` exporta o índice para uma pasta temporária com `git checkout-index` e roda a conferência lá, então um commit que leva a fonte sem o `sources.lock.json` reconhecido é recusado, e um que leva o lock sem a fonte também. O script segue o `GIT_INDEX_FILE` que o git entrega ao gancho, inclusive quando o caminho é relativo, num commit simples, ou aponta para um índice temporário, num `git commit -a` ou num commit com caminhos. O gancho só existe onde alguém rodou `make hooks`, e por isso o `guardrails` repete a checagem.

## Construir uma vez

Antes, cada job de pilha (`contracts-and-front`, as três partes do `e2e` e o `docs-live`) construía as 12 imagens de serviço por conta própria. No run 49672632812 do `main`, o passo da `lab-stack` que constrói as imagens, sobe a infraestrutura e espera cada serviço levou de 115 a 145 s em cada um desses jobs; no run 49679478785, já puxando pelo digest, o mesmo passo levou de 58 a 73 s. Eram cinco compilações iguais do mesmo commit, e a VPS ainda fazia a sexta.

Agora o `docker-bake.hcl` na raiz descreve todas as imagens. Os 16 alvos de serviço saem do mesmo `src/Services/Dockerfile`, cujo estágio de build compila uma vez os hosts do `Services.slnf`, então o bake compila uma vez só e cada alvo copia a própria saída. O `docs` sai do `docs-public/Dockerfile`, e o `study` sai do `docs-site/Dockerfile` com os mesmos argumentos da VPS (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). O `console` sai do `clients/web/Dockerfile`: um estágio Node roda o mesmo `scripts/vps/build-console.sh` que a estação de trabalho usa no deploy, então o console da imagem é o build da demo pública, sem as telas de comércio e com os links para a documentação e para o guia da demo. O estágio final é `scratch` com o resultado em `/dist`, então a imagem não roda nada, só carrega os arquivos do console. Cada imagem leva os rótulos OCI `org.opencontainers.image.source` e `org.opencontainers.image.revision`.

O cache fica no cache do GitHub Actions (`type=gha`). O estágio de compilação vai num escopo `services` gravado por um alvo só, para que os 16 alvos não disputem o mesmo índice, e cada site de docs tem o seu escopo. Um commit que não muda `src/` reaproveita a compilação inteira.

O job termina com o `images.json`, que mapeia cada nome para `ghcr.io/<dono>/<repo>/<nome>@sha256:<digest>`. Ele sai como output do job, como artefato `images` e no resumo do run, e o job confere que o mapa tem uma entrada para cada alvo do bake.

Só então o job constrói a imagem `release`, num segundo bake de um alvo só, porque ela precisa dos digests que o primeiro acabou de publicar. Ela também é `scratch` e leva em `/release` o `release.json` (commit, run e o digest de cada imagem), o diretório `deploy/vps` inteiro (o compose e o Caddyfile do edge) e os scripts `seed-demo.py`, `smoke-public.py` e `smoke-public.sh`, todos do mesmo commit. O digest dela sai no output `release` do job, separado do mapa, já que uma imagem não tem como listar o próprio digest.

Há uma exceção, e ela é consciente. O grupo de integração do checkout ainda constrói o `fakeservicebus` no próprio runner, enquanto o `images` também o constrói e publica. O GitHub Actions só aceita `needs` no job inteiro, não numa perna da matriz, então fazer esse grupo puxar o digest exigiria que os quatro grupos de integração esperassem o `images` e começassem uns dois minutos mais tarde. Como o simulador é só de teste e nunca vai para a VPS, a construção dupla fica, e é a única.

Sem o bake no laptop, nada muda: o `infra/docker-compose.yml` ganhou `image: ${LAB_IMAGE_<NOME>:-event-sourcing-lab-<serviço>}` em cada serviço construído, com o padrão igual ao nome que o compose já dava, e o `Makefile` usa `UP_BUILD ?= --build`. Os alvos `make up-*` continuam construindo localmente.

## Puxar pelo digest

A action `.github/actions/lab-stack` recebe o mapa no input `images` e a marca de fork no input `fork`, os dois vindos do `images`. Se o mapa chegar vazio num run que não é de fork, ela falha em vez de construir, porque um `images` quebrado não pode virar uma recompilação silenciosa que deixa tudo verde; o `docs-image` segue a mesma regra. Com o mapa, ela valida que cada referência é `ghcr.io/...@sha256:` com 64 dígitos hexadecimais, exporta `LAB_IMAGE_<NOME>` e `UP_BUILD=--no-build` para o resto do job, faz `docker compose pull` dos 12 serviços enquanto a infraestrutura sobe e confere, serviço por serviço, que a imagem resolvida pelo compose é a referência fixada e existe localmente. Depois disso, `make up-checkout up-transfers up-ledger` sobe tudo com `--no-build`, e até o `make web-e2e-refresh`, que recria o Identity e o BFF no fim, usa as mesmas imagens.

O log de cada job de pilha imprime linhas como `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, que você compara com o `images.json` do mesmo run para ver que o digest testado é o digest construído.

O `docs-image` faz o mesmo com o `study` e o `docs`. Antes ele construía o portal com a base `/docs/`, que não roda em lugar nenhum, porque na VPS o `/docs/` é o site público. Agora os testes de navegação e de acessibilidade aceitam `DOCS_PATH` (padrão `/docs`, como antes, para rodar local), e o CI os passa contra a imagem `study` servida em `/estudo`, a mesma que o deploy usa.

O `docs-image` também prova a imagem `release` e o `console` antes de qualquer promoção. Ele roda `scripts/vps/fetch-release.sh --image <digest>` com uma configuração do Docker vazia, ou seja, sem credencial nenhuma, como um servidor faria, e isso só passa se os dois pacotes forem públicos. Depois compara o que veio com o checkout (o `deploy/vps` e os três scripts byte a byte, e o `release.json` contra o mapa do `images`) e confere com `docker compose config`, com todos os perfis ligados, que os serviços que o lab constrói resolvem exatamente para os digests do `images.env` gerado. Por fim sobe um `caddy:2-alpine` com o Caddyfile e o console da própria release, montados como na VPS, e confere que o `index.html` não traz script nem estilo inline, que a política de segurança servida é a mesma que os testes do console fixam em `clients/web/deploy/Caddyfile`, que os assets saem com cache imutável, que o bundle foi compilado sem as telas de comércio e que ele traz os links do guia da demo que o `build-console.sh` embute. Trocar o `Dockerfile` do console por um build sem esse script fez essa última conferência falhar.

## Promover

O `promote` só roda num push no `main` e depende de todos os outros jobs, o `ci-ok` incluído. Como o `if:` dele não usa nenhuma função de status, vale o `success()` implícito, então uma falha, um cancelamento ou um pulo em qualquer job impede a promoção. Antes de mexer em qualquer tag, ele busca a imagem `release` pelo digest que o `images` publicou e confere que o `release.json` dela é deste commit, deste run e lista exatamente os digests testados; se algo divergir, nada é promovido. Aí, para cada imagem, ele roda `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, que só adiciona a tag ao mesmo manifesto, e confere com `imagetools inspect` que `main` aponta para o digest testado. A imagem `release` recebe do mesmo jeito as tags `main` e `promoted-<commit>`. Por fim ele busca a release de novo, agora só pelo commit e sem credencial, e compara com a primeira busca. O `release.json` que vira artefato é o que saiu de dentro da imagem:

```json
{
  "commit": "<sha do commit>",
  "images": { "accounts": "ghcr.io/hengtan/event-sourcing-lab/accounts@sha256:...", "...": "..." },
  "run_attempt": 1,
  "run_id": 123
}
```

O `run_attempt` é o da tentativa que construiu as imagens: num "Re-run failed jobs" o `images` não roda de novo, então os digests e o `release.json` continuam os da primeira tentativa.

O `release.json` fica como artefato `release` do run e no resumo do run. O artefato é guardado por 90 dias, que é o máximo que o GitHub permite para este repositório público (a API `actions/permissions/artifact-and-log-retention` responde `maximum_allowed_days: 90`), e depois disso some. Não virou release do GitHub de propósito: uma release cria uma tag git a cada commit no `main` e pediria `contents: write`, enquanto o artefato pede só leitura.

A tag `sha-<commit>` de cada imagem continua no GHCR depois que o artefato expira, mas ela não é um registro durável do que foi testado, porque pode mudar de lugar: um "Re-run all jobs" daquele run reconstrói as imagens e empurra a tag de novo, e qualquer job com `packages: write` pode sobrescrevê-la. Por isso o deploy não confia nela por padrão, como explica a seção do deploy.

No pacote `release`, cada tag diz uma coisa diferente. A `sha-<commit>` diz só que a imagem foi construída daquele commit, e existe também para pull requests e para um `main` que depois falhou. A `promoted-<commit>` só é escrita pelo `promote`, então é ela que diz que aquele commit passou em todos os jobs. A `main` aponta para a última promovida.

As permissões seguem o mínimo. O workflow inteiro tem `contents: read` e `packages: read`, e só o `images`, o `supply-chain` e o `promote` recebem `packages: write`, porque são os três que escrevem no registro (o `supply-chain` grava assinaturas e atestações ao lado das imagens). O guarda do pipeline recusa essa permissão no nível do workflow e em qualquer job que não espere pelo `guardrails`. O token OIDC (`id-token: write`) fica só com o `supply-chain`, já que é ele que assina, e o guarda recusa esse escopo em qualquer outro job e no nível do workflow.

## Cadeia de suprimentos: SBOM, assinatura e Dependabot

Esta seção mostra como o CI prova de onde veio cada imagem e o que tem dentro dela, e como um servidor confere essa prova antes de rodar a imagem.

O `supply-chain` espera pelo `images` e trabalha sobre os digests que ele publicou, mais a imagem `release`. Para cada um, o syft lê a imagem direto do registro e gera um SBOM no formato SPDX JSON, e o passo falha se o syft não gerar um documento SPDX ou gerar um sem nenhum pacote. É uma checagem fraca de propósito: pega uma varredura que voltou vazia, mas as duas imagens construídas `FROM scratch` passam com um único pacote, a própria imagem. Em seguida o `cosign sign --yes` assina o digest no modo keyless: o cosign troca o token OIDC do job por um certificado de curta duração do Fulcio, que leva no próprio certificado o workflow, o ref e o commit que assinaram, e registra a assinatura no log de transparência público do Rekor. Não existe chave privada guardada em lugar nenhum, então não há segredo para vazar nem para girar. O `cosign attest --type spdxjson` anexa o SBOM ao mesmo digest como atestação assinada da mesma forma. Por fim o job roda o `scripts/verify-signatures.sh` sobre tudo o que acabou de assinar, e os SBOMs ficam 90 dias no artefato `sbom` do run, para quem quiser baixá-los.

Uma assinatura só vale se bater com três coisas ao mesmo tempo, e é isso que o `scripts/verify-signatures.sh` confere com `cosign verify` e `cosign verify-attestation`:

- o emissor do certificado é o `https://token.actions.githubusercontent.com`, ou seja, ela foi feita dentro do GitHub Actions;
- a identidade é `https://github.com/<repo>/.github/workflows/ci.yml@<ref>`, então outro workflow, outro repositório ou outro branch não servem;
- a extensão de commit do certificado (`--certificate-github-workflow-sha`) é o commit da release, então uma assinatura legítima de outro commit também não serve.

O script recusa uma referência que não esteja presa pelo digest, porque uma tag pode mudar de lugar depois de conferida, e falha quando o cosign não está instalado. No `supply-chain` ele roda com o ref do próprio run (num pull request, `refs/pull/<n>/merge`); no `promote` ele roda preso a `refs/heads/main` e ao commit do push, antes do passo que grava o `release.json`. Se um único digest estiver sem assinatura ou sem atestação, nada recebe a tag `main` e nenhum `release.json` é guardado. O guarda do pipeline exige essa ordem, recusa a checagem com `--optional` no `promote` e exige que o `supply-chain` assine, ateste e confira. Por isso tanto o `ci-ok` quanto o `promote` esperam por ele.

Um pull request de fork não publica imagem nem recebe token OIDC, então ali o `supply-chain` só registra no resumo que não havia nada a assinar.

O `.github/dependabot.yml` pede atualizações semanais, às segundas, para NuGet (o `Directory.Packages.props` na raiz), npm (`clients/typescript`, `clients/web`, `docs-public` e `docs-site`), as imagens base dos Dockerfiles (`src/Services`, `clients/web`, `docs-public`, `docs-site` e `deploy/release`) e as actions (os workflows e as três actions compostas). Cada ecossistema vira um único pull request agrupado por semana, em vez de um por pacote. O Dependabot atualiza o SHA e o comentário de versão das actions, então a regra de pin continua valendo. O `scripts/workflow-hygiene.py` falha quando um ecossistema some do arquivo, quando o agendamento deixa de ser semanal, quando o agrupamento some ou quando aparece uma pasta com manifesto (`package.json`, `Dockerfile`, `Directory.Packages.props`, `action.yml`) que o arquivo não lista.

## A release que um servidor busca sozinho

O artefato `release` pede uma chamada autenticada à API do GitHub e some em 90 dias, então um servidor não tinha como descobrir sozinho o que implantar: a estação de trabalho lia o `release.json` com o `gh`, compilava o console e mandava tudo por `rsync`. A imagem `release` muda isso, porque ela e o `console` são pacotes públicos, lidos com um `docker pull` anônimo, e não expiram.

```bash
scripts/vps/fetch-release.sh <commit> <diretório>
```

O script recebe o commit completo e um diretório que ainda não existe. Ele puxa `release:promoted-<commit>`, copia o `/release` para fora com `docker create` e `docker cp`, valida o `release.json`, grava o `images.env` e só então puxa e extrai o console que o `release.json` fixa. No fim o diretório tem `release.json`, `images.env`, `deploy/vps`, `scripts` e `web`, que é tudo o que um deploy pelo digest usa além das imagens de serviço. Ele depende só de `docker` e `python3`, remove o contêiner e a imagem que usou e escreve num diretório provisório ao lado, que só ganha o nome final depois de tudo conferido, então uma busca que falha não deixa nada pela metade.

O que ele recusa é a parte que importa:

- Um commit que não tenha 40 dígitos hexadecimais, um argumento sobrando ou um diretório que já existe ou é um link simbólico, mesmo apontando para o nada, saem com 64 antes de qualquer chamada ao Docker.
- Se a tag `promoted-<commit>` não existe, ele sai com 66 e diz que o CI não promoveu aquele commit. A tag `sha-<commit>` nunca é lida.
- Um pull recusado sai com 1 e explica que o pacote não existe ou é privado, com o caminho na interface do GitHub para torná-lo público. Um registro fora do ar também sai com 1, sem ser confundido com um commit não promovido.
- Um `release.json` de outro commit, sem run ou sem imagens é recusado, assim como qualquer imagem que não seja `ghcr.io/hengtan/event-sourcing-lab/<nome>@sha256:` com 64 dígitos e o nome igual à chave. A regra é mais dura que a do `deploy-vps.sh`, que aceita qualquer repositório do `ghcr.io`.
- Uma release sem alguma imagem que o próprio compose lê em `${LAB_IMAGE_...}`, ou sem `console`, é recusada, porque sem a variável o compose cairia em `lab/<nome>:local`.
- Um arquivo esperado que falte, um link simbólico na imagem `release` ou no console, ou um console sem `index.html` também são recusados.

O `images.env` sai com uma linha para cada variável `LAB_IMAGE_` que o compose daquela release lê, mais `LAB_IMAGE_CONSOLE`. A lista vem do compose que veio na imagem, não de uma lista dentro do script, então uma release que passe a rodar mais um serviço não depende de o servidor ter o script mais novo.

Com `--image <referência pelo digest>`, o script desempacota uma imagem que foi construída mas não promovida e avisa que não conferiu a promoção. É assim que o `docs-image` e o `promote` conferem a candidata do próprio run.

Os cenários de `tests/Scripts/fetch-release.test.sh` (`make fetch-release-test`, no job `checks`) rodam o script de verdade contra um `docker` falso que faz o papel do registro. Os nomes das imagens saem do compose do repositório, então um serviço a mais na VPS não quebra os cenários. Cada recusa também foi conferida ao contrário: o script foi alterado de propósito 29 vezes, uma regra de cada vez, e os cenários rodaram contra cada alteração. Em 28 delas pelo menos um cenário falhou. A que não derrubou nenhum tira a conferência de que a referência do `--image` começa com o prefixo do repositório, e não muda nada, porque o padrão de 64 dígitos hexadecimais aplicado ao que sobra já recusa as mesmas referências. Depois de cada alteração o script voltou ao original byte a byte.

Contra o registro de verdade, o script também já rodou fora do CI: numa máquina sem credencial nenhuma, ele buscou do GHCR a candidata do run 49733239639 pelo digest, com as 19 imagens fixadas, e recusou com 66 o mesmo commit pedido sem `--image`, porque um pull request não promove nada.

O hook de deploy do servidor (`scripts/vps/deploy-hook`, em [DEPLOY.md](DEPLOY.md)) usa este script para obter a release que vai implantar, com os digests e o console dela, mas ainda não foi instalado na VPS, então o `fetch-release.sh` nunca rodou lá. Além disso, a garantia da tag `promoted-<commit>` vale o que vale o acesso de escrita ao repositório, porque qualquer execução com `packages: write` consegue reescrever uma tag.

## Tags de versão

O `images.yml` não constrói mais nada. Numa tag `v*`, ele procura o run de CI bem-sucedido no `main` para o commit da tag, baixa o `release.json` desse run e põe a tag da versão e `latest` nos mesmos digests, conferindo cada um. Se o commit não passou no CI do `main`, ou se o `release.json` já expirou, o workflow para e diz isso, então uma versão nunca aponta para uma imagem que não foi testada. O arquivo continua separado do `ci.yml` porque reage a outro evento e precisa de `actions: read` para ler o artefato. O `console` está no mapa do `release.json` e recebe a tag de versão com as outras imagens; a imagem `release` fica de fora do mapa e não recebe.

## Pull request de fork

Um pull request vindo de um fork recebe um token sem escrita em pacotes, então o `images` não teria como empurrar. O primeiro passo do job compara `github.event.pull_request.head.repo.full_name` com `github.repository` e, quando são diferentes, encerra sem construir, com o mapa vazio e o output `fork` igual a `true`. Só com essa marca a `lab-stack` aceita o mapa vazio e volta ao comportamento antigo, com o build paralelo no próprio runner, e o `docs-image` constrói `study`, `docs` e `console` com o mesmo `docker-bake.hcl`. Sem digests não há o que a imagem `release` descrever, então nesse caminho o checkout faz o papel dela nas conferências do edge. A intenção é que o run de um fork fique mais lento sem falhar por falta de permissão, mas esse caminho ainda não rodou, já que nenhum fork abriu pull request.

## O guarda do pipeline

O `scripts/ci-test-coverage.py` roda no `guardrails` e falha o run quando uma destas travas deixa de valer:

- um projeto de teste que precisa de infraestrutura não é rodado por nenhum passo de integração;
- um job que sobe a pilha completa não espera pelo `images` ou não passa à `lab-stack` os digests e a marca de fork, e por isso voltaria a compilar escondido;
- o job `guardrails` some ou deixa de rodar a varredura de segredo;
- `packages: write` aparece no nível do workflow, ou num job que não espera pelo `guardrails`, direto ou por meio de outro job;
- o `ci-ok` (ou o `docs-ok`) não espera por algum job que não seja o que publica, espera pelo próprio job que publica, tem um `if:` diferente de `always()`, não recebe o `toJSON(needs)` ou roda outra coisa além do `scripts/ci-ok.py`;
- qualquer outro job usa `always()`, `failure()`, `cancelled()` ou `success()` no próprio `if:`;
- o `promote` (ou o `deploy` dos docs) não espera por todos os outros jobs, o agregado incluído, o `if:` do `promote` não é exatamente `github.event_name == 'push' && github.ref == 'refs/heads/main'`, ou o `promote` deixa de marcar a imagem `release` como `promoted-<commit>` ou de buscá-la de volta pelo commit;
- algum job ou passo usa `continue-on-error`;
- o grupo de `concurrency` do `ci.yml` não inclui `${{ github.event_name }}`;
- aparece debaixo de `jobs:` uma chave que o guarda não sabe ler como job, ou o `if:` ou o `needs:` de um job ocupa mais de uma linha simples.

A regra das funções de status existe porque um `always()`, `failure()` ou `!cancelled()` no `if:` faria o `promote` rodar depois de um job vermelho e pôr a tag `main` numa imagem que não passou. O `ci-ok` é a única exceção, e ele não publica nada. Já o `continue-on-error` deixaria um job vermelho chegar ao `ci-ok` como `success`.

Cada trava tem um teste em `tests/Scripts/ci-guards.test.py` que a quebra numa cópia do workflow e espera a mensagem certa, e outro teste afrouxa o `ci.yml` e o `docs.yml` reais, uma trava por vez, e espera a recusa. O guarda lê o YAML com expressões regulares, por isso recusa tudo o que não sabe ler em vez de adivinhar. Um id de job com maiúscula, sublinhado ou comentário depois dos dois pontos (`web_bundle:`, `Licenses:`, `extra: # nota`) não abriria um job próprio para o guarda: as linhas dele seriam lidas como parte do job de cima, e nenhuma regra veria que o `ci-ok` e o `promote` não esperam por ele. Do mesmo jeito, um `if: >-` ou um `if:` que continua na linha seguinte esconderia um `always()` da linha que a regra lê, e um `needs:` em várias linhas esconderia a dependência. Por isso a chave de cada job tem de ser só letras minúsculas, dígitos e hífens, e o `if:` e o `needs:` de cada job ficam numa linha só, que é como os dois workflows já são escritos. A permissão de escrita em pacotes é procurada com qualquer espaçamento ou aspas, e um `write-all` conta como ela, porque concede todos os escopos.

## Regras de todo workflow

O `scripts/workflow-hygiene.py` lê todos os workflows de `.github/workflows` e o `action.yml` de cada pasta de `.github/actions`, com a extensão `.yml` ou `.yaml`, que o GitHub executa do mesmo jeito, e recusa quatro coisas, porque cada uma delas entrega mais do que o job precisa a um código que ninguém revisou:

- Uma action de outro repositório presa por tag. A tag `v4` pode passar a apontar para outro código depois da revisão, e esse código rodaria com o token do job, inclusive o `packages: write` do `images` e do `promote`. Por isso toda action fica presa ao SHA completo do commit, com a versão num comentário ao lado (`actions/checkout@<40 hex> # v4.4.0`), e o guarda recusa SHA curto e pin sem comentário. Os SHAs são os das versões maiores que o `main` já usava, não uma atualização: subir de versão é outra mudança. Uma action local (`./.github/actions/...`) faz parte do commit e não precisa de pin, e uma action de contêiner precisa do digest da imagem.
- Um `actions/checkout` sem `persist-credentials: false`. Sem isso o token do job fica gravado no `.git/config` e qualquer passo seguinte o lê, inclusive os scripts de instalação do `npm ci` e o código dos testes. Nenhum job do laboratório faz push com git, então nenhum precisa dele.
- Um job sem `timeout-minutes`. O padrão do GitHub é de seis horas, e um contêiner travado prenderia um runner esse tempo todo. Os valores ficam perto de três vezes a pior duração medida em runs verdes recentes, para que um pull de imagem lento não vire vermelho: `guardrails` 10 (pior 22 s), `images` 20 (347 s), `checks` 15 (208 s), `build-and-unit` 15 (228 s), `integration` 25 (416 s), `contracts-and-front` 20 (376 s), `e2e` 25 (407 s), `docs-live` 20 (341 s), `docs-image` 10 (145 s), `promote` 10 (98 s), no `docs.yml` `study` 10 (104 s), `public` 20 (313 s) e `deploy` 5 (11 s), o `api-contracts` 5 (8 s), o `production` do `deploy.yml` 45, que nunca rodou e cobre os até 20 minutos que o hook espera pela trava mais o deploy em si, e o `retag` do `images.yml` 10, que nunca rodou e ganhou o mesmo valor do `promote`, que faz o mesmo trabalho. O tempo conta a partir do momento em que o job pega um runner, então a fila não entra nele.
- Uma permissão de escrita no bloco `permissions:` do workflow. Ela chegaria a todos os jobs, e o guarda só aceita `read` ou `none` ali. O `docs.yml` dava `pages: write` e `id-token: write` ao workflow inteiro, e com isso os jobs de pull request que rodam `npm ci` e Playwright também os recebiam; agora só o `deploy` do Pages os pede. O `images.yml` passou a pedir `packages: write` e `actions: read` no próprio job `retag`. O `ci.yml` já seguia a regra, e o `ci-test-coverage.py` continua recusando `packages: write` em job que não espera pelo `guardrails`. Um `permissions: write-all` no nível do job também é recusado, porque entregaria ao job todos os escopos de escrita, inclusive os que ele não usa: cada job nomeia os escopos que escreve. O guarda não julga se aquele job merece o escopo que nomeou. Um job de teste que pedisse `packages: write` pelo nome passaria por esta regra e só seria pego pelo guarda do pipeline se não esperasse pelo `guardrails`, ou então na revisão.

O guarda lê o YAML linha a linha, como o `ci-test-coverage.py`, então não depende de biblioteca nem de rede, e cada regra tem um teste em `tests/Scripts/ci-guards.test.py` que a quebra numa cópia do workflow real e espera a mensagem certa. Os pins não andam sozinhos: enquanto o laboratório não tiver uma atualização automática de dependências, uma correção de segurança numa action só chega quando alguém troca o SHA à mão.

## Depois do tráfego, o sistema responde

Os testes de navegador e o smoke do client tipado conferem o que cada requisição respondeu, mas não perguntam ao sistema, no fim, se ele continua são. Por isso o último passo do `contracts-and-front` e de cada parte do `e2e` roda o `scripts/ci-invariants.py`, depois de todo o tráfego do job:

| Pergunta | Como ele pergunta |
|---|---|
| O razão fecha? | lê `GET /ledger/trial-balance` com um token de operador para cada tenant do catálogo de demonstração (`default`, `uk`, `us`, `br`) e exige `balanced` verdadeiro e `sumMinor` zero. Um teste confere os lançamentos que ele mesmo fez; este passo vê os de todos os testes |
| Sobrou linha presa no outbox? | procura a tabela `outbox` em cada banco do Postgres e espera até 90 s que nenhuma linha fique sem `published_at`. Como o tráfego já parou, uma linha que continua lá é um evento gravado que nunca foi entregue. Não achar nenhuma tabela `outbox` também reprova, porque a pilha sempre tem várias e não achar nenhuma quer dizer que a busca deixou de enxergá-las |
| Alguma mensagem morreu? | lista os tópicos do Kafka que terminam em `.dlq` e soma o offset final de cada partição. Qualquer mensagem ali é um handler que esgotou as tentativas, mesmo que a requisição que a causou tenha recebido 202. Não achar nenhum tópico `.dlq` também reprova, pelo mesmo motivo |

O token é assinado com a `AUTH_SIGNING_KEY` do `.env`, como no `scripts/demo-product.sh`, vale cinco minutos e nunca é impresso. Um trial balance que não responde também reprova, para que um 403 ou um serviço fora do ar não passe por verde. Nenhuma suíte desses jobs envenena mensagem de propósito e cada job sobe uma pilha nova, então uma mensagem morta ali é um defeito. As suítes que injetam falha de propósito rodam no `integration`, que não passa por este passo.

Quando um job de pilha falha, a action `.github/actions/lab-logs` grava o `docker compose ps` e o log inteiro de cada contêiner, com horário, um arquivo gzip por serviço, e sobe tudo como artefato por sete dias, com o nome do job e da parte (`compose-logs-e2e-2`, `compose-logs-integration-checkout` e assim por diante). O `vps-boot` usa a mesma action e passa, em `compose-args`, o arquivo, o env e o projeto da stack da VPS. Antes o job imprimia as últimas 80 linhas de cada serviço no log, o que muitas vezes cortava o começo da falha. O log do job agora mostra só o estado dos contêineres, e o resto fica no artefato.

## Downloads do Docker Hub: um token só de leitura, e um espelho sem ele

Os runners do GitHub dividem endereços, então o download anônimo do Docker Hub esbarra no limite de taxa sempre que muitas execuções começam juntas. Foi o que aconteceu em 16 de dezembro, quando uma leva de pull requests do Dependabot abriu umas vinte execuções em poucos minutos: o endpoint de token respondeu `429 Too Many Requests`, que o Docker mostra como `authentication required - incorrect username or password`, e todo job que baixava imagem falhou em dois commits do `main` sem nenhuma mudança de código por trás. Agora cada job que baixa imagem roda `.github/actions/docker-mirror` logo depois do checkout, com a variável `DOCKERHUB_USERNAME` e o segredo `DOCKERHUB_TOKEN` do repositório. O nome do usuário é variável de propósito: o GitHub mascara todo valor de segredo numa execução, o nome faz parte de toda referência de imagem no `ghcr.io`, e como segredo ele fez o GitHub descartar a saída do job que lista as imagens, deixando os jobs depois do build sem nada para baixar. Quando os dois existem, a action entra no Docker Hub com esse token pessoal só de leitura, então os downloads contam no limite da própria conta em vez do limite anônimo compartilhado, e o Buildx do job `images` lê as mesmas credenciais. O token não consegue publicar nada. Um fork ou uma execução do Dependabot não recebe os segredos do repositório, e aí a action cai no espelho: ela acrescenta `https://mirror.gcr.io` aos `registry-mirrors` do runner, reinicia o daemon e confere que o espelho ficou configurado. O daemon pergunta primeiro ao espelho e volta sozinho para o Docker Hub, então uma imagem que o espelho não tem continua chegando, e uma referência fixada por digest é conferida contra o mesmo digest nos dois caminhos. O Buildx do job `images` não passa pelo daemon, então o BuildKit dele recebe o mesmo espelho para `docker.io` em `buildkitd-config-inline`. No job de guardrails o passo roda depois da varredura de segredos, que não baixa nada.

## Modelo de pull request

O `.github/pull_request_template.md` abre cada pull request com duas seções, o que mudou e por quê e como foi verificado, e uma lista que repete os portões do `AGENTS.md`: build com `-warnaserror`, `make test` com cada teste pulado nomeado, um teste que falha quando o código de produção é quebrado de propósito, `make guardrails` e a varredura de segredo, contratos e client regenerados, as duas edições dos docs com o `make docs-public-ack`, as regras de dinheiro e a escrita sem travessão longo nem linha de coautoria. Quando uma regra do `AGENTS.md` muda, o modelo muda junto.

## O portão de quebra dos contratos

O `api-contracts.yml` é um workflow à parte, com um job só, que roda em todo pull request e falha quando a mudança quebra um contrato publicado em `contracts/openapi/`. Ele compara cada contrato do merge commit com o do primeiro pai, que é o branch em que o pull request vai entrar, e julga cada diferença pelo sentido do dado: no pedido, quebra o que faz um pedido antigo deixar de ser aceito, como campo removido ou enum estreitado; na resposta, quebra o que faz um leitor antigo deixar de entender, como campo removido ou enum que ganhou valor. A quebra só passa com o rótulo `api-breaking-change` e uma entrada nova em `docs/en/API-CHANGELOG.md` que cite cada contrato quebrado. A checagem não é obrigatória no `main`, já que o ruleset exige pull request mas nenhum check aprovado, então o portão vermelho avisa quem revisa e não impede o merge sozinho. A regra completa, a política de depreciação e o que o portão não cobre estão em [API-CHANGELOG.md](API-CHANGELOG.md).

Ele fica fora do `ci.yml` porque escuta também `labeled` e `unlabeled`, e pôr o rótulo não deve rodar a pilha inteira de novo. Por isso o `promote` não espera por ele. O mesmo job roda os testes do próprio portão (`tests/scripts/test_openapi_breaking.py`), que montam um repositório descartável com um commit base e um de pull request e rodam o script de verdade. Rodado sobre o histórico de `contracts/openapi/`, o portão acusou quatro commits que teriam precisado de entrada e nenhum falso positivo nos outros, e os quatro estão no changelog.

## Deploy na VPS

O `scripts/deploy-vps.sh` puxa pelo digest por padrão. Esse caminho está escrito e conferido localmente, mas ainda não rodou contra o servidor. Por padrão, ele agora só descobre o commit promovido e o entrega ao hook do servidor, que busca a imagem `release` e a imagem `console` com o `fetch-release.sh` da seção anterior e roda o deploy no próprio servidor ([DEPLOY.md](DEPLOY.md)). Os modos conduzidos da estação de trabalho continuam lendo o artefato com o `gh` e compilando o console localmente.

1. Resolve a release. Sem `LAB_RELEASE`, ele usa o último run de CI bem-sucedido de push no `main`, com `gh run list`. Com `LAB_RELEASE=<sha>`, usa o run bem-sucedido daquele commit, e para se não houver um.
2. Baixa o `release.json` desse run com `gh run download`. Se não conseguir ler o arquivo (expirou, o run é anterior ao `promote` ou o download falhou), ele para, porque não sabe mais quais digests foram testados. Só com `LAB_ALLOW_TAG_FALLBACK=1` ele lê os digests para onde as tags `sha-<commit>` apontam naquele momento, avisando que uma tag movida não seria percebida.
3. Confere as assinaturas. Com o cosign instalado na sua máquina, o `scripts/verify-signatures.sh --optional` exige que cada digest da release tenha sido assinado pelo `ci.yml` no `main` para aquele commit e tenha o SBOM atestado, e o deploy para se algum falhar. Sem o cosign, ele imprime `SIGNATURE CHECK SKIPPED`, diz quantas imagens ficaram sem conferência e segue, já que o `promote` conferiu as mesmas assinaturas antes de gravar o `release.json`; com `LAB_REQUIRE_SIGNATURES=1`, a falta do cosign vira erro. Uma release promovida antes desta mudança não tem assinatura, então para voltar a ela com o cosign instalado é preciso `LAB_SKIP_SIGNATURE_CHECK=1`, que também avisa que a checagem foi pulada. O caminho de emergência (`LAB_BUILD_ON_VPS=1`) constrói no servidor e não tem assinatura para conferir. A conferência roda antes do checkout e da trava, então uma release reprovada não mexe nem no clone nem no servidor. O `make verify-signatures-test` exercita o `verify_release_signatures` do deploy com um cosign falso (uma release assinada segue, uma imagem sem assinatura ou uma assinatura de outro commit para o deploy, e o pulo sempre aparece na saída) e falha se o `deploy-vps.sh` deixar de chamá-lo nesse ponto ou mascarar a falha dele.
4. Faz um checkout limpo do commit da release num diretório temporário, com `git worktree add` (e um `git fetch` antes, se o commit ainda não estiver no clone). O console é compilado a partir dele, e o `rsync` manda para o servidor os arquivos dele, não os da sua árvore de trabalho, então o compose, o Caddyfile e o seed saem do mesmo commit das imagens, e nenhum arquivo fora de commit chega à VPS. O diretório é removido na saída, com sucesso ou com erro. Os próprios scripts de deploy rodam a partir do seu checkout.
5. Pega a trava de deploy no servidor (`$LAB_DIR/.deploy.lock`), a mesma que o `scripts/deploy-docs-vps.sh` usa, esperando até `LAB_WAIT_MINUTES` (padrão 20) se outro deploy estiver com ela. A trava guarda quem a pegou e é solta na saída; se um deploy morrer sem soltar, o script mostra o comando que a remove.
6. Grava `LAB_IMAGE_ACCOUNTS`, `LAB_IMAGE_IDENTITY`, `LAB_IMAGE_TRANSFERS`, `LAB_IMAGE_BFF`, `LAB_IMAGE_DOCS` e `LAB_IMAGE_STUDY`, todos no formato `nome@sha256:`, em `$LAB_DIR/images.env.new` no servidor, nunca no git, e faz `docker compose pull` com esse arquivo. Só depois de o pull dar certo o arquivo vira `$LAB_DIR/images.env`, então um pull que falha deixa o `images.env` anterior intacto.
7. Roda `up -d --no-build`. O `deploy/vps/docker-compose.yml` lê essas variáveis e, sem elas, volta a `lab/<nome>:local`.

As esperas de saúde, o seed, o bloco do Caddy e o smoke continuam iguais. O helper `compose` do `scripts/vps/lib.sh` carrega o `images.env` antes de cada comando, então o `reset-vps.sh`, o seed e o rollback do deploy de docs usam os mesmos digests.

Se os pacotes do GHCR forem privados, o pull anônimo da VPS falha. O script reconhece a resposta (`denied`, `unauthorized` e afins) e para com as duas saídas possíveis, sem imprimir segredo nenhum: tornar os pacotes públicos nas configurações de pacote do GitHub ou fazer `docker login ghcr.io` na VPS com um token que tenha só `read:packages`. O script não cria token.

O caminho de emergência continua lá. Com `LAB_BUILD_ON_VPS=1`, o deploy usa o `HEAD` atual em vez de uma release, e só se a árvore de trabalho estiver limpa no sentido do `git status` (nada modificado e nada não rastreado); nesse caso ele também parte de um checkout limpo do `HEAD`. Com a árvore suja, ele lista o que mudou e se recusa, a menos que você passe `LAB_ALLOW_DIRTY=1`, que manda a árvore como ela está e diz isso na saída. Depois ele constrói na VPS como antes, uma imagem por vez com `nice` e `ionice`, e só apaga o `images.env` quando o build termina bem, então um build que falha não deixa a próxima subida caindo em imagens `lab/*:local` velhas.

O `scripts/deploy-docs-vps.sh`, que publica só as duas edições de docs construindo no servidor, pega a mesma trava, espera também por qualquer `docker build` ou `docker pull` em andamento no servidor e tira `LAB_IMAGE_DOCS` e `LAB_IMAGE_STUDY` do `images.env` para que a imagem recém-construída seja a que sobe. Antes disso ele guarda uma cópia do `images.env` junto com o Caddyfile e o compose, e o rollback a devolve e sobe `edge`, `docs` e `study` pelo helper `compose`, então desfazer um deploy de docs volta aos digests testados.

## Do `main` verde à produção

O CI não toca no servidor. Quem entrega é o `.github/workflows/deploy.yml`, que roda em `workflow_run` quando o `ci` termina no `main` e só segue quando aquele run passou, veio de um push e é deste repositório. Como o `promote` depende de todos os outros jobs, o `ci-ok` incluído, um run verde de push no `main` já é uma release promovida, e o workflow não precisa ler o `release.json`: ele manda ao servidor só o commit, e o hook busca sozinho a imagem `release:promoted-<commit>`. Também dá para dispará-lo à mão a partir do `main`, com um commit opcional.

O único job, "Deploy to production", roda no environment `production`, que só aceita o `main` e guarda os três secrets: `VPS_DEPLOY_KEY`, `VPS_KNOWN_HOSTS` e `VPS_TARGET`. Ele roda o `scripts/cd-deploy.sh`, que confere as entradas antes de conectar, usa só o host key fixado, manda `deploy <sha>`, transforma cada código de saída do hook numa anotação com nome e termina confirmando com `status` que o servidor roda aquele commit e o marcou como provado. O grupo `deploy-production` nunca cancela um deploy em andamento, e o `scripts/cd-guard.py`, no `guardrails`, falha o CI quando o portão, o environment, as permissões, a concorrência ou a regra de nenhuma expressão dentro do script são afrouxados.

O workflow fica inerte até o dono ligar a variável `LAB_CD` do repositório, então hoje ele existe no `main`, mas nunca implantou nada. O passo a passo da preparação única, a primeira execução e o modelo de segurança estão em [DEPLOY.md](DEPLOY.md), e a página pública "Do commit à produção" conta o caminho inteiro com as figuras `delivery-pipeline` e `delivery-deploy`.

## Lacunas conhecidas

- O deploy automático está pronto, não ligado: o workflow `deploy` nunca rodou, o hook não está instalado no servidor e o environment `production` não existe. Até a primeira execução de verdade, a demo pública só anda quando alguém roda o `scripts/deploy-vps.sh`.
- O Dependabot só propõe atualizações. Nenhum scanner de vulnerabilidade (Trivy, grype, `dotnet list package --vulnerable`, `npm audit`) nem o CodeQL roda no CI, e um pacote vulnerável não deixa nenhum job vermelho. Os SBOMs estão prontos para alimentar esse scanner, que ainda não existe.
- As imagens não têm atestação de provenance (SLSA). O `images` continua com `BUILDX_METADATA_PROVENANCE: disabled`, e o que o cosign prova é qual workflow, ref e commit assinaram o digest, não como ele foi construído.
- O `console` e a `release` partem de `FROM scratch` e só levam arquivos estáticos, então o SBOM deles lista um único pacote, a própria imagem. As bibliotecas JavaScript embutidas no bundle do console não aparecem ali; quem as lista é o `package-lock.json` de `clients/web`.
- O `supply-chain` levou 8 minutos no run 49870240253, quase 6 deles assinando e atestando um digest por vez. Ele roda em paralelo com os jobs de pilha, mas, se um dia passar do mais lento deles, vira o caminho crítico do `promote`.
- A assinatura keyless depende do Fulcio e do Rekor públicos do Sigstore. Se um deles estiver fora do ar, o `supply-chain` falha e nada é promovido, o que é uma falha fechada, mas ainda assim uma dependência externa no caminho de todo run.
- O deploy da VPS só confere assinaturas quando a estação de trabalho tem o cosign, e o `scripts/deploy-docs-vps.sh`, que constrói no servidor, não tem assinatura para conferir. Nenhuma admissão no servidor recusa uma imagem sem assinatura.
- As invariantes depois do tráfego cobrem o razão dos quatro tenants do catálogo de demonstração, os outboxes do Postgres e os tópicos de dead letter do Kafka. Não olham o simulador de Service Bus, que só sobe no `integration`, nem rodam no `docs-live`, que ficou de fora desta primeira versão. Os tenants são uma lista fixa que espelha o catálogo de demonstração, então um tenant novo no catálogo que não entrar no script fica sem conferência, e um tenant com o razão vazio passa, porque um razão vazio fecha. O outbox é achado com `to_regclass('outbox')`, ou seja, pelo search path do banco: um outbox movido para um esquema próprio seria pulado sem aviso, e o passo só reprova por isso se nenhum banco tiver mais um outbox no search path.
- Cada push num pull request do próprio repositório publica 19 imagens e a imagem `release` com a tag `sha-<commit de merge>` no GHCR, públicas, e nada as apaga. Falta uma limpeza periódica das versões que não viraram `main` nem tag de versão. As tags `promoted-<commit>` também se acumulam, uma por commit promovido.
- O console público é compilado sem as telas de comércio, e os jobs de navegador testam o build padrão. Da imagem `console` o CI confere arquivos, cabeçalhos e a ausência dessas telas no bundle, não o comportamento num navegador.
- O `images.yml` não põe a tag de versão na imagem `release`.
- O `fakeservicebus` é construído duas vezes por run, como explicado em "Construir uma vez".
- A regra do `main` não exige `ci-ok` nem `docs-ok`. Enquanto o dono do repositório não acrescentar os dois ao ruleset, os agregados informam, mas não impedem o merge de um pull request vermelho.
- O `guardrails` baixa a imagem do actionlint do Docker Hub a cada run. Ela é fixada pelo digest, então o conteúdo não muda, mas, se o Docker Hub recusar o pull, o job falha e nada é construído. A falha é fechada, e ainda assim é uma dependência externa no caminho de todo run.
- O shellcheck cobre o shell dos workflows e das actions compostas. Os arquivos de `scripts/*.sh` ainda não passam por ele.
- Um check exigido é casado pelo nome do contexto. Qualquer workflow do repositório com um job chamado `ci-ok` ou `docs-ok` satisfaria a regra, então um workflow novo não pode reusar esses nomes; nada além da revisão impede isso hoje.
- O GitHub guarda um só run pendente por grupo de `concurrency`. No `main`, quando chegam pushes mais rápido do que os runs terminam, o run de um commit intermediário que ainda espera é substituído pelo do commit mais novo, e esse commit intermediário nunca é promovido sozinho (o mais novo, que o contém, é). O evento faz parte do grupo para que um run manual nunca tome o lugar de um run de push.
- O caminho de `workflow_dispatch` do `ci.yml` só rodou no run de prova 49733812216, que terminou vermelho de propósito. Um run manual verde ainda não aconteceu.

## Tempos medidos

Todos os números desta seção saem do `gh run view` e usam um método só. O tempo de um run vai do `createdAt` ao `updatedAt` do run, e o tempo de um job vai do `startedAt` ao `completedAt` do job.

| Pipeline | Run | Tempo do run | Observação |
|---|---|---|---|
| Serial, um job depois do outro | 49561679006 no `main` | 2.634 s (cerca de 44 min) | o último run bem-sucedido do pipeline serial; o `integration` sozinho levou 2.294 s. O último run serial de todos, 49635181853, falhou aos 1.204 s |
| Paralelo, cada job de pilha construindo as suas imagens | 49672632812 no `main` | 468 s | o `contracts-and-front`, com 463 s, era o caminho mais longo |
| Construir uma vez e promover | 49677801736 no pull request | 505 s | `images` em 126 s, `contracts-and-front` em 355 s depois dele |
| Construir uma vez e promover | 49679478785 no pull request | 495 s | `images` em 155 s, `contracts-and-front` em 333 s depois dele |
| Construir uma vez e promover, último run do `main` antes dos guardrails | 49712617424 no `main` | 819 s | `images` em 363 s, num commit que mexia em `src/`, `docs-live` em 383 s depois dele e `promote` em 63 s |
| Com o console no bake e a imagem `release` | 49733239639 no pull request | 641 s | `images` em 250 s, `contracts-and-front` em 360 s depois dele |
| Guardrails antes do `images` e check agregado | 49733699928 no pull request | 560 s | `guardrails` em 18 s, `images` em 125 s a partir do segundo 24, `contracts-and-front` em 398 s depois dele e `ci-ok` em 6 s |
| O mesmo grafo, com o `checks` vermelho | 49731809062 no pull request | 755 s | `guardrails` em 24 s depois de esperar 42 s por um runner, `images` em 178 s a partir do segundo 107 e `ci-ok` vermelho em 6 s |

O tempo do run piorou um pouco, de 468 s para 495 a 505 s, e isso é esperado: o caminho mais longo agora é o `images` seguido do job de pilha mais lento, e a compilação que saiu dos jobs de pilha voltou, uma vez só, no `images`. O ganho está em outro lugar. Os jobs de pilha encurtaram (no run 49679478785, `contracts-and-front` de 463 s para 333 s, `docs-live` de 358 s para 259 s, as partes do `e2e` de 299 a 388 s para 245 a 263 s e o `docs-image` de 139 s para 85 s), a soma de todos os jobs caiu de 3.154 s para 2.965 s no run 49677801736 e 2.884 s no run 49679478785 e, principalmente, existe agora um único artefato por commit, testado pelo mesmo digest que o deploy vai puxar. Com o cache frio, no primeiro run deste pipeline (49676913767, cancelado depois que o passo seguinte falhou), o passo do bake levou 228 s, então um commit que muda `src/` paga cerca de 4 min no `images` antes de os jobs de pilha começarem.

O `guardrails` põe no caminho mais longo os seus cerca de 20 s e a espera por mais um runner, porque o `images` deixou de começar no primeiro segundo. Com runners livres isso custou 21 s: no run 49733699928 o `images` começou no segundo 24, contra o segundo 3 no run 49712617424. Com a fila cheia custa mais: no run 49731809062 o `guardrails` esperou 42 s por um runner e o `images` esperou outros 41 s depois dele. O `ci-ok` roda em 6 s e também precisa de um runner, e no run de docs 49733699927 o `docs-ok` ficou 128 s na fila antes de rodar os seus 6 s. Os 560 s do run 49733699928 não se comparam direto com os 819 s do 49712617424, porque nele o bake reaproveitou a compilação (o commit não mexia em `src/`) e não houve `promote`.

O run 49733239639 foi o primeiro com o console no bake e com a imagem `release`. O passo do bake levou 199 s, a imagem `release` levou 5 s, os três passos novos do `docs-image` somaram 6 s e os cenários do `fetch-release.sh` levaram 6 s no `checks`. Um run só não separa o custo do console da variação dos runners, então esses 641 s ainda não dizem quanto o pipeline ficou mais lento.
