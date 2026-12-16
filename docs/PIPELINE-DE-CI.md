# Pipeline de CI: construir uma vez e promover pelo digest

Com esta página você entende o que cada job do `.github/workflows/ci.yml` faz, por que ele existe, quanto o pipeline leva e como ele foi desenhado para que a imagem que passou nos testes seja exatamente a que chega à VPS. Ela também explica como um servidor busca sozinho tudo o que uma release implanta, o caminho de pull request vindo de fork, o script que impede o CI de perder testes e o caminho de emergência que constrói na própria VPS.

Versão em inglês: [en/CI-PIPELINE.md](en/CI-PIPELINE.md).

## O que já rodou e o que só está escrito

Parte do pipeline só dispara num push no `main`, numa tag `v*`, num pull request de fork ou num deploy feito à mão, e nem todos esses eventos aconteceram depois que cada parte foi escrita. Por isso vale separar o que foi provado do que ainda espera a primeira execução:

| Parte | Estado |
|---|---|
| `images`, os jobs de pilha puxando pelo digest e o `docs-image` contra a imagem `study` | rodou em pull request do próprio repositório, com os digests conferidos no log |
| `promote` (tag `main` e `release.json`) | rodou no `main` nos runs 49692027374, 49693799292 e 49712617424 |
| Imagens `console` e `release`, buscadas sem credencial e conferidas no `docs-image` | rodaram em pull request do próprio repositório, no run 49733239639: o `docs-image` buscou as duas sem credencial e os três passos novos passaram |
| `promote` conferindo a imagem `release`, marcando `promoted-<commit>` e buscando a release só pelo commit | escrito, ainda não rodou: só dispara num push no `main`. Os mesmos passos foram ensaiados contra um registro local, fora do CI |
| Um servidor buscando a release com `scripts/vps/fetch-release.sh` | nunca rodou na VPS, e nenhum deploy consome ainda o que ele busca |
| Tag de versão pelo `images.yml` | escrito, ainda não rodou: só dispara numa tag `v*` |
| Caminho de pull request de fork | escrito, ainda não rodou: nenhum fork abriu pull request |
| Deploy da VPS pelo digest (`scripts/deploy-vps.sh`) | escrito, ainda não rodou contra o servidor |

Quando cada um rodar pela primeira vez, esta tabela muda junto com o número do run que o prova.

## O grafo de jobs

```text
images ──────────────┬─> contracts-and-front ─┐
                     ├─> e2e (3 partes) ──────┤
                     ├─> docs-live ───────────┤
                     └─> docs-image ──────────┤
checks ───────────────────────────────────────┤
build-and-unit ───────────────────────────────┼─> promote (só em push no main)
integration (3 grupos) ───────────────────────┘
```

| Job | Por que existe | Espera por |
|---|---|---|
| `images` | Constrói as 16 imagens de serviço, o site público (`docs`), a edição de estudo (`study`) e o console (`console`) numa única execução do `docker buildx bake`, empurra tudo para o GHCR com a tag `sha-<commit>` e publica o mapa nome para digest. Com o mapa pronto, constrói a imagem `release`, que leva o `release.json` e os arquivos de deploy do commit | nada |
| `checks` | Varredura de segredo, o guarda de cobertura dos testes, os testes do script que busca uma release, o seed da demo, docs visuais, regras de alerta e SLO, manifestos do Kubernetes e do KEDA, Bicep e o build do portal de docs | nada |
| `build-and-unit` | Compila a solução com aviso tratado como erro, roda o replay contra os arquivos aprovados, os testes unitários e, sozinhos no runner, os de paridade de tempo | nada |
| `integration` | Três grupos de testes de integração contra a infraestrutura real (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO e, num grupo, Keycloak), sem imagem de serviço, a não ser o simulador de Service Bus (veja a exceção abaixo) | nada |
| `contracts-and-front` | Contratos OpenAPI em dia, client tipado, front e o e2e de sessão curta contra os serviços rodando | `images` |
| `e2e` | O e2e de navegador com acessibilidade, dividido em três pilhas | `images` |
| `docs-live` | Portal de docs contra os serviços (Schemathesis, exemplos, snippets, Try it) | `images` |
| `docs-image` | Sobe a imagem `study` que a VPS roda, em `/estudo`, e passa nela os testes de navegação, troca de idioma, política de segurança e axe; sobe também a imagem `docs` e confere as rotas que o health check da VPS usa; por fim busca a imagem `release` e o console sem credencial, compara com o commit e serve o console atrás do Caddyfile da mesma release | `images` |
| `promote` | Só num push no `main`, depois de todos os outros jobs passarem: confere a imagem `release`, põe a tag `main` em cada digest testado, marca a `release` como `promoted-<commit>` e guarda o `release.json` | todos |

Só os jobs que precisam dos serviços esperam pelo `images`. Os que usam apenas infraestrutura (`checks`, `build-and-unit` e a matriz de integração) começam no primeiro segundo, então o tempo total é o do caminho `images` mais o job de pilha mais lento.

## Construir uma vez

Antes, cada job de pilha (`contracts-and-front`, as três partes do `e2e` e o `docs-live`) construía as 12 imagens de serviço por conta própria. No run 49672632812 do `main`, o passo da `lab-stack` que constrói as imagens, sobe a infraestrutura e espera cada serviço levou de 115 a 145 s em cada um desses jobs; no run 49679478785, já puxando pelo digest, o mesmo passo levou de 58 a 73 s. Eram cinco compilações iguais do mesmo commit, e a VPS ainda fazia a sexta.

Agora o `docker-bake.hcl` na raiz descreve todas as imagens. Os 16 alvos de serviço saem do mesmo `src/Services/Dockerfile`, cujo estágio de build compila uma vez os hosts do `Services.slnf`, então o bake compila uma vez só e cada alvo copia a própria saída. O `docs` sai do `docs-public/Dockerfile`, e o `study` sai do `docs-site/Dockerfile` com os mesmos argumentos da VPS (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). O `console` sai do `clients/web/Dockerfile`: um estágio Node roda o mesmo `scripts/vps/build-console.sh` que a estação de trabalho usa no deploy, então o console da imagem é o build da demo pública, sem as telas de comércio e com os links para a documentação e para o guia da demo. O estágio final é `scratch` com o resultado em `/dist`, então a imagem não roda nada, só carrega os arquivos do console. Cada imagem leva os rótulos OCI `org.opencontainers.image.source` e `org.opencontainers.image.revision`.

O cache fica no cache do GitHub Actions (`type=gha`). O estágio de compilação vai num escopo `services` gravado por um alvo só, para que os 16 alvos não disputem o mesmo índice, e cada site de docs tem o seu escopo. Um commit que não muda `src/` reaproveita a compilação inteira.

O job termina com o `images.json`, que mapeia cada nome para `ghcr.io/<dono>/<repo>/<nome>@sha256:<digest>`. Ele sai como output do job, como artefato `images` e no resumo do run, e o job confere que o mapa tem uma entrada para cada alvo do bake.

Só então o job constrói a imagem `release`, num segundo bake de um alvo só, porque ela precisa dos digests que o primeiro acabou de publicar. Ela também é `scratch` e leva em `/release` o `release.json` (commit, run e o digest de cada imagem), o diretório `deploy/vps` inteiro (o compose e o Caddyfile do edge) e os scripts `seed-demo.py`, `smoke-public.py` e `smoke-public.sh`, todos do mesmo commit. O digest dela sai no output `release` do job, separado do mapa, já que uma imagem não tem como listar o próprio digest.

Há uma exceção, e ela é consciente. O grupo de integração do checkout ainda constrói o `fakeservicebus` no próprio runner, enquanto o `images` também o constrói e publica. O GitHub Actions só aceita `needs` no job inteiro, não numa perna da matriz, então fazer esse grupo puxar o digest exigiria que os três grupos de integração esperassem o `images` e começassem uns dois minutos mais tarde. Como o simulador é só de teste e nunca vai para a VPS, a construção dupla fica, e é a única.

Sem o bake no laptop, nada muda: o `infra/docker-compose.yml` ganhou `image: ${LAB_IMAGE_<NOME>:-event-sourcing-lab-<serviço>}` em cada serviço construído, com o padrão igual ao nome que o compose já dava, e o `Makefile` usa `UP_BUILD ?= --build`. Os alvos `make up-*` continuam construindo localmente.

## Puxar pelo digest

A action `.github/actions/lab-stack` recebe o mapa no input `images` e a marca de fork no input `fork`, os dois vindos do `images`. Se o mapa chegar vazio num run que não é de fork, ela falha em vez de construir, porque um `images` quebrado não pode virar uma recompilação silenciosa que deixa tudo verde; o `docs-image` segue a mesma regra. Com o mapa, ela valida que cada referência é `ghcr.io/...@sha256:` com 64 dígitos hexadecimais, exporta `LAB_IMAGE_<NOME>` e `UP_BUILD=--no-build` para o resto do job, faz `docker compose pull` dos 12 serviços enquanto a infraestrutura sobe e confere, serviço por serviço, que a imagem resolvida pelo compose é a referência fixada e existe localmente. Depois disso, `make up-checkout up-transfers up-ledger` sobe tudo com `--no-build`, e até o `make web-e2e-refresh`, que recria o Identity e o BFF no fim, usa as mesmas imagens.

O log de cada job de pilha imprime linhas como `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, que você compara com o `images.json` do mesmo run para ver que o digest testado é o digest construído.

O `docs-image` faz o mesmo com o `study` e o `docs`. Antes ele construía o portal com a base `/docs/`, que não roda em lugar nenhum, porque na VPS o `/docs/` é o site público. Agora os testes de navegação e de acessibilidade aceitam `DOCS_PATH` (padrão `/docs`, como antes, para rodar local), e o CI os passa contra a imagem `study` servida em `/estudo`, a mesma que o deploy usa.

O `docs-image` também prova a imagem `release` e o `console` antes de qualquer promoção. Ele roda `scripts/vps/fetch-release.sh --image <digest>` com uma configuração do Docker vazia, ou seja, sem credencial nenhuma, como um servidor faria, e isso só passa se os dois pacotes forem públicos. Depois compara o que veio com o checkout (o `deploy/vps` e os três scripts byte a byte, e o `release.json` contra o mapa do `images`) e confere com `docker compose config`, com todos os perfis ligados, que os serviços que o lab constrói resolvem exatamente para os digests do `images.env` gerado. Por fim sobe um `caddy:2-alpine` com o Caddyfile e o console da própria release, montados como na VPS, e confere que o `index.html` não traz script nem estilo inline, que a política de segurança servida é a mesma que os testes do console fixam em `clients/web/deploy/Caddyfile`, que os assets saem com cache imutável, que o bundle foi compilado sem as telas de comércio e que ele traz os links do guia da demo que o `build-console.sh` embute. Trocar o `Dockerfile` do console por um build sem esse script fez essa última conferência falhar.

## Promover

O `promote` só roda num push no `main` e depende de todos os outros jobs. Como o `if:` dele não usa nenhuma função de status, vale o `success()` implícito, então uma falha, um cancelamento ou um pulo em qualquer job impede a promoção. Antes de mexer em qualquer tag, ele busca a imagem `release` pelo digest que o `images` publicou e confere que o `release.json` dela é deste commit, deste run e lista exatamente os digests testados; se algo divergir, nada é promovido. Aí, para cada imagem, ele roda `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, que só adiciona a tag ao mesmo manifesto, e confere com `imagetools inspect` que `main` aponta para o digest testado. A imagem `release` recebe do mesmo jeito as tags `main` e `promoted-<commit>`. Por fim ele busca a release de novo, agora só pelo commit e sem credencial, e compara com a primeira busca. O `release.json` que vira artefato é o que saiu de dentro da imagem:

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

As permissões seguem o mínimo. O workflow inteiro tem `contents: read` e `packages: read`, e só o `images` e o `promote` recebem `packages: write`, porque são os dois que escrevem no registro.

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

Nada disso é um deploy ainda. O `scripts/deploy-vps.sh` não mudou: ele continua lendo o artefato com o `gh` e compilando o console na estação de trabalho, e o `fetch-release.sh` nunca rodou na VPS. Além disso, a garantia da tag `promoted-<commit>` vale o que vale o acesso de escrita ao repositório, porque qualquer execução com `packages: write` consegue reescrever uma tag.

## Tags de versão

O `images.yml` não constrói mais nada. Numa tag `v*`, ele procura o run de CI bem-sucedido no `main` para o commit da tag, baixa o `release.json` desse run e põe a tag da versão e `latest` nos mesmos digests, conferindo cada um. Se o commit não passou no CI do `main`, ou se o `release.json` já expirou, o workflow para e diz isso, então uma versão nunca aponta para uma imagem que não foi testada. O arquivo continua separado do `ci.yml` porque reage a outro evento e precisa de `actions: read` para ler o artefato. O `console` está no mapa do `release.json` e recebe a tag de versão com as outras imagens; a imagem `release` fica de fora do mapa e não recebe.

## Pull request de fork

Um pull request vindo de um fork recebe um token sem escrita em pacotes, então o `images` não teria como empurrar. O primeiro passo do job compara `github.event.pull_request.head.repo.full_name` com `github.repository` e, quando são diferentes, encerra sem construir, com o mapa vazio e o output `fork` igual a `true`. Só com essa marca a `lab-stack` aceita o mapa vazio e volta ao comportamento antigo, com o build paralelo no próprio runner, e o `docs-image` constrói `study`, `docs` e `console` com o mesmo `docker-bake.hcl`. Sem digests não há o que a imagem `release` descrever, então nesse caminho o checkout faz o papel dela nas conferências do edge. A intenção é que o run de um fork fique mais lento sem falhar por falta de permissão, mas esse caminho ainda não rodou, já que nenhum fork abriu pull request.

## O guarda do pipeline

O `scripts/ci-test-coverage.py` roda no `checks` e falha o run em dois casos. O primeiro já existia: um projeto de teste que precisa de infraestrutura e não é rodado por nenhum passo de integração. O segundo veio com esta mudança: um job que sobe a pilha completa sem esperar pelo `images` ou sem passar à `lab-stack` os digests e a marca de fork (ele voltaria a compilar escondido), um `promote` que não espera por todos os outros jobs, um `promote` cujo `if:` não é exatamente `github.event_name == 'push' && github.ref == 'refs/heads/main'` e um `promote` que deixe de marcar a imagem `release` como `promoted-<commit>` ou de buscá-la de volta pelo commit. A regra do `if:` existe porque um `always()`, `failure()` ou `!cancelled()` no `if:` faria o `promote` rodar depois de um job vermelho e pôr a tag `main` numa imagem que não passou. Numa cópia descartável do repositório, trocar o `if:` por `always() && ...` fez o guarda acusar o problema, e o arquivo real passa com zero problemas.

## O portão de quebra dos contratos

O `api-contracts.yml` é um workflow à parte, com um job só, que roda em todo pull request e falha quando a mudança quebra um contrato publicado em `contracts/openapi/`. Ele compara cada contrato do merge commit com o do primeiro pai, que é o branch em que o pull request vai entrar, e julga cada diferença pelo sentido do dado: no pedido, quebra o que faz um pedido antigo deixar de ser aceito, como campo removido ou enum estreitado; na resposta, quebra o que faz um leitor antigo deixar de entender, como campo removido ou enum que ganhou valor. A quebra só passa com o rótulo `api-breaking-change` e uma entrada nova em `docs/en/API-CHANGELOG.md` que cite cada contrato quebrado. A checagem não é obrigatória no `main`, já que o ruleset exige pull request mas nenhum check aprovado, então o portão vermelho avisa quem revisa e não impede o merge sozinho. A regra completa, a política de depreciação e o que o portão não cobre estão em [API-CHANGELOG.md](API-CHANGELOG.md).

Ele fica fora do `ci.yml` porque escuta também `labeled` e `unlabeled`, e pôr o rótulo não deve rodar a pilha inteira de novo. Por isso o `promote` não espera por ele. O mesmo job roda os testes do próprio portão (`tests/scripts/test_openapi_breaking.py`), que montam um repositório descartável com um commit base e um de pull request e rodam o script de verdade. Rodado sobre o histórico de `contracts/openapi/`, o portão acusou quatro commits que teriam precisado de entrada e nenhum falso positivo nos outros, e os quatro estão no changelog.

## Deploy na VPS

O `scripts/deploy-vps.sh` puxa pelo digest por padrão. Esse caminho está escrito e conferido localmente, mas ainda não rodou contra o servidor. Ele continua sendo um script de estação de trabalho e não usa a imagem `release` nem a imagem `console`: o `fetch-release.sh` da seção anterior é a base de um deploy que rode no próprio servidor, e esse deploy ainda não foi escrito.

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
- Cada push num pull request do próprio repositório publica 19 imagens e a imagem `release` com a tag `sha-<commit de merge>` no GHCR, públicas, e nada as apaga. Falta uma limpeza periódica das versões que não viraram `main` nem tag de versão. As tags `promoted-<commit>` também se acumulam, uma por commit promovido.
- O console público é compilado sem as telas de comércio, e os jobs de navegador testam o build padrão. Da imagem `console` o CI confere arquivos, cabeçalhos e a ausência dessas telas no bundle, não o comportamento num navegador.
- O `images.yml` não põe a tag de versão na imagem `release`.
- O `fakeservicebus` é construído duas vezes por run, como explicado em "Construir uma vez".

## Tempos medidos

Todos os números desta seção saem do `gh run view` e usam um método só. O tempo de um run vai do `createdAt` ao `updatedAt` do run, e o tempo de um job vai do `startedAt` ao `completedAt` do job.

| Pipeline | Run | Tempo do run | Observação |
|---|---|---|---|
| Serial, um job depois do outro | 49561679006 no `main` | 2.634 s (cerca de 44 min) | o último run bem-sucedido do pipeline serial; o `integration` sozinho levou 2.294 s. O último run serial de todos, 49635181853, falhou aos 1.204 s |
| Paralelo, cada job de pilha construindo as suas imagens | 49672632812 no `main` | 468 s | o `contracts-and-front`, com 463 s, era o caminho mais longo |
| Construir uma vez e promover | 49677801736 no pull request | 505 s | `images` em 126 s, `contracts-and-front` em 355 s depois dele |
| Construir uma vez e promover | 49679478785 no pull request | 495 s | `images` em 155 s, `contracts-and-front` em 333 s depois dele |
| Com o console no bake e a imagem `release` | 49733239639 no pull request | 641 s | `images` em 250 s, `contracts-and-front` em 360 s depois dele |

O tempo do run piorou um pouco, de 468 s para 495 a 505 s, e isso é esperado: o caminho mais longo agora é o `images` seguido do job de pilha mais lento, e a compilação que saiu dos jobs de pilha voltou, uma vez só, no `images`. O ganho está em outro lugar. Os jobs de pilha encurtaram (no run 49679478785, `contracts-and-front` de 463 s para 333 s, `docs-live` de 358 s para 259 s, as partes do `e2e` de 299 a 388 s para 245 a 263 s e o `docs-image` de 139 s para 85 s), a soma de todos os jobs caiu de 3.154 s para 2.965 s no run 49677801736 e 2.884 s no run 49679478785 e, principalmente, existe agora um único artefato por commit, testado pelo mesmo digest que o deploy vai puxar. Com o cache frio, no primeiro run deste pipeline (49676913767, cancelado depois que o passo seguinte falhou), o passo do bake levou 228 s, então um commit que muda `src/` paga cerca de 4 min no `images` antes de os jobs de pilha começarem.

O run 49733239639 foi o primeiro com o console no bake e com a imagem `release`. O passo do bake levou 199 s, a imagem `release` levou 5 s, os três passos novos do `docs-image` somaram 6 s e os cenários do `fetch-release.sh` levaram 6 s no `checks`. Um run só não separa o custo do console da variação dos runners, então esses 641 s ainda não dizem quanto o pipeline ficou mais lento.
