# Pipeline de CI: construir uma vez e promover pelo digest

Com esta página você entende o que cada job do `.github/workflows/ci.yml` faz, por que ele existe, quanto o pipeline leva e como ele foi desenhado para que a imagem que passou nos testes seja exatamente a que chega à VPS. Ela também explica o caminho de pull request vindo de fork, o script que impede o CI de perder testes e o caminho de emergência que constrói na própria VPS.

Versão em inglês: [en/CI-PIPELINE.md](en/CI-PIPELINE.md).

## O que já rodou e o que só está escrito

Parte do pipeline só dispara num push no `main`, numa tag `v*`, num pull request de fork ou num deploy feito à mão, e nenhum desses eventos aconteceu desde que ele foi escrito. Por isso vale separar o que foi provado do que ainda espera a primeira execução:

| Parte | Estado |
|---|---|
| `images`, os jobs de pilha puxando pelo digest e o `docs-image` contra a imagem `study` | rodou em pull request do próprio repositório, com os digests conferidos no log |
| `promote` (tag `main` e `release.json`) | escrito, ainda não rodou: só dispara num push no `main` |
| Tag de versão pelo `images.yml` | escrito, ainda não rodou: só dispara numa tag `v*` |
| Caminho de pull request de fork | escrito, ainda não rodou: nenhum fork abriu pull request |
| Deploy da VPS pelo digest (`scripts/deploy-vps.sh`) | escrito, ainda não rodou contra o servidor |

Quando cada um rodar pela primeira vez, esta tabela muda junto com o número do run que o prova.

## O grafo de jobs

```text
images ──────────────┬─> contracts-and-front ─┐
                     ├─> e2e (3 partes) ──────┤
                     ├─> onboarding ──────────┤
                     ├─> docs-live ───────────┤
                     └─> docs-image ──────────┤
checks ───────────────────────────────────────┤
build-and-unit ───────────────────────────────┼─> promote (só em push no main)
integration (3 grupos) ───────────────────────┘
```

| Job | Por que existe | Espera por |
|---|---|---|
| `images` | Constrói as 16 imagens de serviço, o site público (`docs`) e a edição de estudo (`study`) numa única execução do `docker buildx bake`, empurra tudo para o GHCR com a tag `sha-<commit>` e publica o mapa nome para digest | nada |
| `checks` | Varredura de segredo, o guarda de cobertura dos testes, o seed da demo, docs visuais, regras de alerta e SLO, manifestos do Kubernetes e do KEDA, Bicep e o build do portal de docs | nada |
| `build-and-unit` | Compila a solução com aviso tratado como erro, roda o replay contra os arquivos aprovados, os testes unitários e, sozinhos no runner, os de paridade de tempo | nada |
| `integration` | Três grupos de testes de integração contra a infraestrutura real (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO e, num grupo, Keycloak), sem imagem de serviço, a não ser o simulador de Service Bus (veja a exceção abaixo) | nada |
| `contracts-and-front` | Contratos OpenAPI em dia, client tipado, front e o e2e de sessão curta contra os serviços rodando | `images` |
| `e2e` | O e2e de navegador com acessibilidade, dividido em três pilhas | `images` |
| `onboarding` | Roda o `make lab` num checkout limpo, sem `.env`, sem `node_modules` e sem contêiner, até cada um dos três clientes semeados entrar pelo console; registra o tempo no resumo do run e roda de novo para mostrar que nada muda (veja "Onboarding em um comando") | `images` |
| `docs-live` | Portal de docs contra os serviços (Schemathesis, exemplos, snippets, Try it) | `images` |
| `docs-image` | Sobe a imagem `study` que a VPS roda, em `/estudo`, e passa nela os testes de navegação, troca de idioma, política de segurança e axe; sobe também a imagem `docs` e confere as rotas que o health check da VPS usa | `images` |
| `promote` | Só num push no `main`, depois de todos os outros jobs passarem: põe a tag `main` em cada digest testado e grava o `release.json` | todos |

Só os jobs que precisam dos serviços esperam pelo `images`. Os que usam apenas infraestrutura (`checks`, `build-and-unit` e a matriz de integração) começam no primeiro segundo, então o tempo total é o do caminho `images` mais o job de pilha mais lento.

## Construir uma vez

Antes, cada job de pilha (`contracts-and-front`, as três partes do `e2e` e o `docs-live`) construía as 12 imagens de serviço por conta própria. No run 49672632812 do `main`, o passo da `lab-stack` que constrói as imagens, sobe a infraestrutura e espera cada serviço levou de 115 a 145 s em cada um desses jobs; no run 49679478785, já puxando pelo digest, o mesmo passo levou de 58 a 73 s. Eram cinco compilações iguais do mesmo commit, e a VPS ainda fazia a sexta.

Agora o `docker-bake.hcl` na raiz descreve todas as imagens. Os 16 alvos de serviço saem do mesmo `src/Services/Dockerfile`, cujo estágio de build compila uma vez os hosts do `Services.slnf`, então o bake compila uma vez só e cada alvo copia a própria saída. O `docs` sai do `docs-public/Dockerfile`, e o `study` sai do `docs-site/Dockerfile` com os mesmos argumentos da VPS (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). Cada imagem leva os rótulos OCI `org.opencontainers.image.source` e `org.opencontainers.image.revision`.

O cache fica no cache do GitHub Actions (`type=gha`). O estágio de compilação vai num escopo `services` gravado por um alvo só, para que os 16 alvos não disputem o mesmo índice, e cada site de docs tem o seu escopo. Um commit que não muda `src/` reaproveita a compilação inteira.

O job termina com o `images.json`, que mapeia cada nome para `ghcr.io/<dono>/<repo>/<nome>@sha256:<digest>`. Ele sai como output do job, como artefato `images` e no resumo do run, e o job confere que o mapa tem uma entrada para cada alvo do bake.

Há uma exceção, e ela é consciente. O grupo de integração do checkout ainda constrói o `fakeservicebus` no próprio runner, enquanto o `images` também o constrói e publica. O GitHub Actions só aceita `needs` no job inteiro, não numa perna da matriz, então fazer esse grupo puxar o digest exigiria que os três grupos de integração esperassem o `images` e começassem uns dois minutos mais tarde. Como o simulador é só de teste e nunca vai para a VPS, a construção dupla fica, e é a única.

Sem o bake no laptop, nada muda: o `infra/docker-compose.yml` ganhou `image: ${LAB_IMAGE_<NOME>:-event-sourcing-lab-<serviço>}` em cada serviço construído, com o padrão igual ao nome que o compose já dava, e o `Makefile` usa `UP_BUILD ?= --build`. Os alvos `make up-*` continuam construindo localmente.

## Puxar pelo digest

A action `.github/actions/lab-stack` recebe o mapa no input `images` e a marca de fork no input `fork`, os dois vindos do `images`. Se o mapa chegar vazio num run que não é de fork, ela falha em vez de construir, porque um `images` quebrado não pode virar uma recompilação silenciosa que deixa tudo verde; o `docs-image` segue a mesma regra. Com o mapa, ela valida que cada referência é `ghcr.io/...@sha256:` com 64 dígitos hexadecimais, exporta `LAB_IMAGE_<NOME>` e `UP_BUILD=--no-build` para o resto do job, faz `docker compose pull` dos 12 serviços enquanto a infraestrutura sobe e confere, serviço por serviço, que a imagem resolvida pelo compose é a referência fixada e existe localmente. Depois disso, `make up-checkout up-transfers up-ledger` sobe tudo com `--no-build`, e até o `make web-e2e-refresh`, que recria o Identity e o BFF no fim, usa as mesmas imagens.

O log de cada job de pilha imprime linhas como `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, que você compara com o `images.json` do mesmo run para ver que o digest testado é o digest construído.

O `docs-image` faz o mesmo com o `study` e o `docs`. Antes ele construía o portal com a base `/docs/`, que não roda em lugar nenhum, porque na VPS o `/docs/` é o site público. Agora os testes de navegação e de acessibilidade aceitam `DOCS_PATH` (padrão `/docs`, como antes, para rodar local), e o CI os passa contra a imagem `study` servida em `/estudo`, a mesma que o deploy usa.

## Promover

O `promote` só roda num push no `main` e depende de todos os outros jobs. Como o `if:` dele não usa nenhuma função de status, vale o `success()` implícito, então uma falha, um cancelamento ou um pulo em qualquer job impede a promoção. Para cada imagem, ele roda `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, que só adiciona a tag ao mesmo manifesto, e confere com `imagetools inspect` que `main` aponta para o digest testado. Depois grava o `release.json`:

```json
{
  "commit": "<sha do commit>",
  "images": { "accounts": "ghcr.io/hengtan/event-sourcing-lab/accounts@sha256:...", "...": "..." },
  "run_attempt": 1,
  "run_id": 123
}
```

O `release.json` fica como artefato `release` do run e no resumo do run. O artefato é guardado por 90 dias, que é o máximo que o GitHub permite para este repositório público (a API `actions/permissions/artifact-and-log-retention` responde `maximum_allowed_days: 90`), e depois disso some. Não virou release do GitHub de propósito: uma release cria uma tag git a cada commit no `main` e pediria `contents: write`, enquanto o artefato pede só leitura.

A tag `sha-<commit>` de cada imagem continua no GHCR depois que o artefato expira, mas ela não é um registro durável do que foi testado, porque pode mudar de lugar: um "Re-run all jobs" daquele run reconstrói as imagens e empurra a tag de novo, e qualquer job com `packages: write` pode sobrescrevê-la. Por isso o deploy não confia nela por padrão, como explica a seção do deploy.

As permissões seguem o mínimo. O workflow inteiro tem `contents: read` e `packages: read`, e só o `images` e o `promote` recebem `packages: write`, porque são os dois que escrevem no registro.

## Tags de versão

O `images.yml` não constrói mais nada. Numa tag `v*`, ele procura o run de CI bem-sucedido no `main` para o commit da tag, baixa o `release.json` desse run e põe a tag da versão e `latest` nos mesmos digests, conferindo cada um. Se o commit não passou no CI do `main`, ou se o `release.json` já expirou, o workflow para e diz isso, então uma versão nunca aponta para uma imagem que não foi testada. O arquivo continua separado do `ci.yml` porque reage a outro evento e precisa de `actions: read` para ler o artefato.

## Pull request de fork

Um pull request vindo de um fork recebe um token sem escrita em pacotes, então o `images` não teria como empurrar. O primeiro passo do job compara `github.event.pull_request.head.repo.full_name` com `github.repository` e, quando são diferentes, encerra sem construir, com o mapa vazio e o output `fork` igual a `true`. Só com essa marca a `lab-stack` aceita o mapa vazio e volta ao comportamento antigo, com o build paralelo no próprio runner, e o `docs-image` constrói `study` e `docs` com o mesmo `docker-bake.hcl`. A intenção é que o run de um fork fique mais lento sem falhar por falta de permissão, mas esse caminho ainda não rodou, já que nenhum fork abriu pull request.

## Onboarding em um comando

Quem acabou de clonar o repositório roda `make lab` e recebe o lab de pé, com três bancos de demonstração e o console aberto em http://localhost:5173. O comando encadeia cinco coisas, e cada uma também existe sozinha:

1. `make bootstrap` (`scripts/onboarding.py bootstrap`) cria o `.env` a partir do `.env.example` e preenche os segredos que o compose exige com `${NOME:?}`: `PRIVACY_MASTER_KEY`, `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY` e `PASSWORD_PEPPER`. Um segredo que já tem valor nunca é trocado, e uma linha que falta num `.env` antigo é acrescentada no fim. Quando não falta nada, o arquivo nem é regravado, por isso rodar duas vezes deixa o `.env` byte a byte igual. Nenhum valor aparece na saída, e o arquivo nasce com modo 600.
2. `make doctor` confere curl, openssl, npm, Node 20 ou mais novo, o plugin `docker compose` v2 e o daemon do Docker, avisa quando o Docker tem menos de 6 GiB e cobra de cada segredo a mesma regra que o serviço aplica: a chave mestra decodifica para exatamente 32 bytes, o pepper para pelo menos 32, e a chave de assinatura e a de sessão do BFF têm pelo menos 32 bytes de texto. Quando algo falha, ele diz o que é e como resolver.
3. `scripts/lab.sh` sobe a infraestrutura e todos os serviços que o console chama (os mesmos alvos `up-checkout`, `up-transfers` e `up-ledger` que o CI usa), espera o `/health` de cada um e o Mailpit, instala o console e o client tipado se faltar `node_modules` e sobe o Vite em segundo plano, com o pid em `.lab/web.pid` e o log em `.lab/web.log`.
4. Em seguida ele roda o `scripts/seed-demo.sh`, que passa pelos três clientes de demonstração (`ana@uk.demo.test`, `bruno@us.demo.test` e `carla@br.demo.test`, listados uma vez só em `scripts/lib/demo-customers.sh`) um de cada vez. O cliente que já tem conta na sua moeda fica como está, e o script avisa `already seeded, nothing written`. Se não tem, ele cadastra o cliente, ou cadastra de novo quando uma execução anterior deixou o e-mail sem confirmar, o que faz o Identity revogar o link antigo e mandar outro; confirma com o link que o Identity aceita, abre a conta e lança cinco movimentos. Cada uma dessas escritas leva um `Idempotency-Key` derivado do e-mail do cliente e do passo, por isso uma nova execução que chega antes de a lista de contas mostrar a conta nova repete as mesmas chaves em vez de abrir uma segunda conta ou lançar duas vezes. Uma execução que morre no meio, digamos no bruno, é terminada pela seguinte sem mexer na ana. Um `DEMO_PASSWORD` errado para o seed antes de qualquer dinheiro se mover, com uma mensagem que cita a variável.
5. Por fim, ele faz login de cada um dos três clientes pelo próprio console, ou seja, pelo proxy do Vite até o BFF e o Identity, com a origem e o cabeçalho de CSRF que o navegador manda. O comando só termina quando os três recebem 200; qualquer outro status, inclusive `000` quando o console não responde, aparece com o e-mail do cliente e falha o comando. O Identity aceita dez logins por minuto vindos do mesmo endereço, e uma segunda execução logo em seguida passa disso, por isso um 429 faz o seed e essa checagem esperarem dez segundos e tentarem de novo, até oito vezes, em vez de falhar ou cadastrar o cliente outra vez. Aí ele grava o tempo em `.lab/ready-seconds`, abre o navegador (fora do CI) e mostra as credenciais. `make lab-stop` para o console, depois de conferir que o pid em `.lab/web.pid` ainda é do Vite, e `make down` para os contêineres.

Os testes em `tests/Scripts/test_onboarding.py` rodam no `checks` e cobrem o `bootstrap` e o `doctor`: o clone novo recebe todos os segredos válidos, a segunda execução não muda um byte, um valor do desenvolvedor sobrevive, a linha que faltava é acrescentada uma vez só, a saída nunca traz um segredo e cada regra de tamanho recusa o valor errado. O `.env` é lido como o compose lê, então valor entre aspas, prefixo `export ` e nome repetido, em que vale a última linha, são todos entendidos, e o arquivo já nasce com modo 600 em vez de ser fechado depois de os segredos estarem gravados. O `tests/Scripts/test_seed_demo.py` roda o `seed-demo.sh` de verdade contra um Identity, um Accounts e um Mailpit falsos servidos por HTTP e prova que a segunda execução não escreve nada, que continua sem escrever depois de as chaves de idempotência expirarem, que uma execução dentro do atraso da projeção repete as mesmas chaves, que uma execução que morreu no bruno é terminada pela seguinte sem mexer na ana, que um cliente deixado sem confirmar é confirmado com o link novo, que um login barrado pelo limite de taxa é tentado de novo e que uma senha errada não move dinheiro. O mesmo arquivo prova que o portão do console recusa a ana sozinha, que um console que não responde aparece como `000` em vez de encerrar o script em silêncio e que o `make lab-stop` não mata um processo que reaproveitou o pid. Um teste de deriva lê o `infra/docker-compose.yml` e falha se aparecer um `${NOME:?}` que o `bootstrap` não conhece, e assim o README não volta a esquecer uma chave nova. Cada um desses testes foi visto falhando com o código quebrado de propósito.

O job `onboarding` prova o comando inteiro a cada push. Ele começa de um checkout limpo, confere que não há `.env`, `node_modules` nem contêiner rodando, roda `make lab` e escreve o tempo no resumo do run. Depois roda `make bootstrap` e `make lab` de novo e confere que o hash do `.env` não mudou, que a saída diz `already seeded, nothing written` para cada um dos três clientes, que os três entram pelo console e que o console em execução foi reaproveitado. A primeira execução precisa mostrar três clientes semeados e três logins.

No run 49800806236, o primeiro em que o job passou, o `make lab` ficou pronto em 63 s a partir do checkout limpo: o `.env` e o `doctor` em menos de 1 s, a infraestrutura e os doze serviços respondendo ao `/health` aos 52 s (com as imagens puxadas nesse intervalo), o console instalado e de pé aos 59 s, e o seed e o login aos 63 s. A segunda execução terminou em 4 s, sem gerar segredo, sem semear e reaproveitando o console. O job inteiro, do início ao fim, levou 80 s.

O CI não prova tudo, e vale dizer o quê:

- No CI, as imagens dos serviços são puxadas pelo digest que o job `images` publicou (a `lab-stack` com `stack: images` só fixa os digests e não sobe nada). Num notebook, a primeira execução constrói essas imagens, então o tempo do CI não é o tempo de quem clona pela primeira vez.
- O runner do GitHub tem mais memória e rede melhor que uma máquina de 8 GB comum, e o tempo foi medido uma vez por run, sem repetição.
- Nenhum navegador abre no CI. O login pelo proxy do console prova a cadeia Vite, BFF, Identity e seed, mas não a tela; a tela é coberta pelos jobs `e2e`.
- As falhas parciais (uma execução que morre no bruno, um e-mail sem confirmar, uma nova execução dentro do atraso da projeção, chaves de idempotência expiradas) estão provadas contra os serviços falsos de `tests/Scripts`, não contra a pilha real: o job `onboarding` só vê uma primeira execução limpa e uma segunda.
- O comando pressupõe as portas padrão livres. Se outra coisa ocupa a 5173, ou o `.env` muda as portas, o `make lab` espera nas portas padrão e falha com a mensagem de qual serviço não respondeu.

## O guarda do pipeline

O `scripts/ci-test-coverage.py` roda no `checks` e falha o run em dois casos. O primeiro já existia: um projeto de teste que precisa de infraestrutura e não é rodado por nenhum passo de integração. O segundo veio com esta mudança: um job que sobe a pilha completa, ou só fixa as imagens com `stack: images`, sem esperar pelo `images` ou sem passar à `lab-stack` os digests e a marca de fork (ele voltaria a compilar escondido), um `promote` que não espera por todos os outros jobs e um `promote` cujo `if:` não é exatamente `github.event_name == 'push' && github.ref == 'refs/heads/main'`. Essa última regra existe porque um `always()`, `failure()` ou `!cancelled()` no `if:` faria o `promote` rodar depois de um job vermelho e pôr a tag `main` numa imagem que não passou. Numa cópia descartável do repositório, trocar o `if:` por `always() && ...` fez o guarda acusar o problema, e o arquivo real passa com zero problemas.

## O portão de quebra dos contratos

O `api-contracts.yml` é um workflow à parte, com um job só, que roda em todo pull request e falha quando a mudança quebra um contrato publicado em `contracts/openapi/`. Ele compara cada contrato do merge commit com o do primeiro pai, que é o branch em que o pull request vai entrar, e julga cada diferença pelo sentido do dado: no pedido, quebra o que faz um pedido antigo deixar de ser aceito, como campo removido ou enum estreitado; na resposta, quebra o que faz um leitor antigo deixar de entender, como campo removido ou enum que ganhou valor. A quebra só passa com o rótulo `api-breaking-change` e uma entrada nova em `docs/en/API-CHANGELOG.md` que cite cada contrato quebrado. A checagem não é obrigatória no `main`, já que o ruleset exige pull request mas nenhum check aprovado, então o portão vermelho avisa quem revisa e não impede o merge sozinho. A regra completa, a política de depreciação e o que o portão não cobre estão em [API-CHANGELOG.md](API-CHANGELOG.md).

Ele fica fora do `ci.yml` porque escuta também `labeled` e `unlabeled`, e pôr o rótulo não deve rodar a pilha inteira de novo. Por isso o `promote` não espera por ele. O mesmo job roda os testes do próprio portão (`tests/scripts/test_openapi_breaking.py`), que montam um repositório descartável com um commit base e um de pull request e rodam o script de verdade. Rodado sobre o histórico de `contracts/openapi/`, o portão acusou quatro commits que teriam precisado de entrada e nenhum falso positivo nos outros, e os quatro estão no changelog.

## Deploy na VPS

O `scripts/deploy-vps.sh` puxa pelo digest por padrão. Esse caminho está escrito e conferido localmente, mas ainda não rodou contra o servidor.

1. Resolve a release. Sem `LAB_RELEASE`, ele usa o último run de CI bem-sucedido de push no `main`, com `gh run list`. Com `LAB_RELEASE=<sha>`, usa o run bem-sucedido daquele commit, e para se não houver um.
2. Baixa o `release.json` desse run com `gh run download`. Se não conseguir ler o arquivo (expirou, o run é anterior ao `promote` ou o download falhou), ele para, porque não sabe mais quais digests foram testados. Só com `LAB_ALLOW_TAG_FALLBACK=1` ele lê os digests para onde as tags `sha-<commit>` apontam naquele momento, avisando que uma tag movida não seria percebida.
3. Faz um checkout limpo do commit da release num diretório temporário, com `git worktree add` (e um `git fetch` antes, se o commit ainda não estiver no clone). O console é compilado a partir dele, e o `rsync` manda para o servidor os arquivos dele, não os da sua árvore de trabalho, então o compose, o Caddyfile e o seed saem do mesmo commit das imagens, e nenhum arquivo fora de commit chega à VPS. O diretório é removido na saída, com sucesso ou com erro. Os próprios scripts de deploy rodam a partir do seu checkout.
4. Pega a trava de deploy no servidor (`$LAB_DIR/.deploy.lock`), a mesma que o `scripts/deploy-docs-vps.sh` usa, esperando até `LAB_WAIT_MINUTES` (padrão 20) se outro deploy estiver com ela. A trava guarda quem a pegou e é solta na saída; se um deploy morrer sem soltar, o script mostra o comando que a remove.
5. Grava `LAB_IMAGE_ACCOUNTS`, `LAB_IMAGE_IDENTITY`, `LAB_IMAGE_TRANSFERS`, `LAB_IMAGE_BFF`, `LAB_IMAGE_DOCS` e `LAB_IMAGE_STUDY`, todos no formato `nome@sha256:`, em `$LAB_DIR/images.env.new` no servidor, nunca no git, e faz `docker compose pull` com esse arquivo. Só depois de o pull dar certo o arquivo vira `$LAB_DIR/images.env`, então um pull que falha deixa o `images.env` anterior intacto.
6. Roda `up -d --no-build`. O `deploy/vps/docker-compose.yml` lê essas variáveis e, sem elas, volta a `lab/<nome>:local`.

As esperas de saúde, o seed, o bloco do Caddy e o smoke continuam iguais. O helper `compose` do `scripts/vps/lib.sh` carrega o `images.env` antes de cada comando, então o `reset-vps.sh`, o seed e o rollback do deploy de docs usam os mesmos digests.

Se os pacotes do GHCR forem privados, o pull anônimo da VPS falha. O script reconhece a resposta (`denied`, `unauthorized` e afins) e para com as duas saídas possíveis, sem imprimir segredo nenhum: tornar os pacotes públicos nas configurações de pacote do GitHub ou fazer `docker login ghcr.io` na VPS com um token que tenha só `read:packages`. O script não cria token.

O caminho de emergência continua lá. Com `LAB_BUILD_ON_VPS=1`, o deploy usa o `HEAD` atual em vez de uma release, e só se a árvore de trabalho estiver limpa no sentido do `git status` (nada modificado e nada não rastreado); nesse caso ele também parte de um checkout limpo do `HEAD`. Com a árvore suja, ele lista o que mudou e se recusa, a menos que você passe `LAB_ALLOW_DIRTY=1`, que manda a árvore como ela está e diz isso na saída. Depois ele constrói na VPS como antes, uma imagem por vez com `nice` e `ionice`, e só apaga o `images.env` quando o build termina bem, então um build que falha não deixa a próxima subida caindo em imagens `lab/*:local` velhas.

O `scripts/deploy-docs-vps.sh`, que publica só as duas edições de docs construindo no servidor, pega a mesma trava, espera também por qualquer `docker build` ou `docker pull` em andamento no servidor e tira `LAB_IMAGE_DOCS` e `LAB_IMAGE_STUDY` do `images.env` para que a imagem recém-construída seja a que sobe. Antes disso ele guarda uma cópia do `images.env` junto com o Caddyfile e o compose, e o rollback a devolve e sobe `edge`, `docs` e `study` pelo helper `compose`, então desfazer um deploy de docs volta aos digests testados.

## Lacunas conhecidas

- As actions de terceiros (`docker/setup-buildx-action@v3`, `docker/login-action@v3`, `docker/bake-action@v6`) estão presas pela tag de versão maior, não pelo SHA do commit, em jobs que têm `packages: write`. Uma tag movida no repositório da action mudaria o código que roda com esse token. O `images.yml` do `main` já seguia o mesmo padrão.
- Cada push num pull request do próprio repositório publica 18 imagens `sha-<commit de merge>` no GHCR, públicas, e nada as apaga. Falta uma limpeza periódica das versões que não viraram `main` nem tag de versão.
- O `fakeservicebus` é construído duas vezes por run, como explicado em "Construir uma vez".

## Tempos medidos

Todos os números desta seção saem do `gh run view` e usam um método só. O tempo de um run vai do `createdAt` ao `updatedAt` do run, e o tempo de um job vai do `startedAt` ao `completedAt` do job.

| Pipeline | Run | Tempo do run | Observação |
|---|---|---|---|
| Serial, um job depois do outro | 49561679006 no `main` | 2.634 s (cerca de 44 min) | o último run bem-sucedido do pipeline serial; o `integration` sozinho levou 2.294 s. O último run serial de todos, 49635181853, falhou aos 1.204 s |
| Paralelo, cada job de pilha construindo as suas imagens | 49672632812 no `main` | 468 s | o `contracts-and-front`, com 463 s, era o caminho mais longo |
| Construir uma vez e promover | 49677801736 no pull request | 505 s | `images` em 126 s, `contracts-and-front` em 355 s depois dele |
| Construir uma vez e promover | 49679478785 no pull request | 495 s | `images` em 155 s, `contracts-and-front` em 333 s depois dele |

O tempo do run piorou um pouco, de 468 s para 495 a 505 s, e isso é esperado: o caminho mais longo agora é o `images` seguido do job de pilha mais lento, e a compilação que saiu dos jobs de pilha voltou, uma vez só, no `images`. O ganho está em outro lugar. Os jobs de pilha encurtaram (no run 49679478785, `contracts-and-front` de 463 s para 333 s, `docs-live` de 358 s para 259 s, as partes do `e2e` de 299 a 388 s para 245 a 263 s e o `docs-image` de 139 s para 85 s), a soma de todos os jobs caiu de 3.154 s para 2.965 s no run 49677801736 e 2.884 s no run 49679478785 e, principalmente, existe agora um único artefato por commit, testado pelo mesmo digest que o deploy vai puxar. Com o cache frio, no primeiro run deste pipeline (49676913767, cancelado depois que o passo seguinte falhou), o passo do bake levou 228 s, então um commit que muda `src/` paga cerca de 4 min no `images` antes de os jobs de pilha começarem.
