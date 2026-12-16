# Pipeline de CI: construir uma vez e promover pelo digest

Com esta página você entende o que cada job do `.github/workflows/ci.yml` faz, por que ele existe, quanto o pipeline leva e como a imagem que passou nos testes é exatamente a que chega à VPS. Ela também explica o caminho de pull request vindo de fork, o script que impede o CI de perder testes e o caminho de emergência que constrói na própria VPS.

Versão em inglês: [en/CI-PIPELINE.md](en/CI-PIPELINE.md).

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
| `images` | Constrói as 16 imagens de serviço, o site público (`docs`) e a edição de estudo (`study`) numa única execução do `docker buildx bake`, empurra tudo para o GHCR com a tag `sha-<commit>` e publica o mapa nome para digest | nada |
| `checks` | Varredura de segredo, o guarda de cobertura dos testes, o seed da demo, docs visuais, regras de alerta e SLO, manifestos do Kubernetes e do KEDA, Bicep e o build do portal de docs | nada |
| `build-and-unit` | Compila a solução com aviso tratado como erro, roda o replay contra os arquivos aprovados, os testes unitários e, sozinhos no runner, os de paridade de tempo | nada |
| `integration` | Três grupos de testes de integração contra a infraestrutura real (EventStoreDB, Mongo, Postgres, Kafka, Redis, MinIO e, num grupo, Keycloak), sem imagem de serviço | nada |
| `contracts-and-front` | Contratos OpenAPI em dia, client tipado, front e o e2e de sessão curta contra os serviços rodando | `images` |
| `e2e` | O e2e de navegador com acessibilidade, dividido em três pilhas | `images` |
| `docs-live` | Portal de docs contra os serviços (Schemathesis, exemplos, snippets, Try it) | `images` |
| `docs-image` | Sobe a imagem `study` que a VPS roda, em `/estudo`, e passa nela os testes de navegação, troca de idioma, política de segurança e axe; sobe também a imagem `docs` e confere as rotas que o health check da VPS usa | `images` |
| `promote` | Só num push no `main`, depois de todos os outros jobs passarem: põe a tag `main` em cada digest testado e grava o `release.json` | todos |

Só os jobs que precisam dos serviços esperam pelo `images`. Os que usam apenas infraestrutura (`checks`, `build-and-unit` e a matriz de integração) começam no primeiro segundo, então o tempo total é o do caminho `images` mais o job de pilha mais lento.

## Construir uma vez

Antes, cada job de pilha (`contracts-and-front`, as três partes do `e2e` e o `docs-live`) construía as 12 imagens de serviço por conta própria, o que custava de 190 a 290 segundos por job num runner de 4 vCPUs. Eram cinco compilações iguais do mesmo commit, e a VPS ainda fazia a sexta.

Agora o `docker-bake.hcl` na raiz descreve todas as imagens. Os 16 alvos de serviço saem do mesmo `src/Services/Dockerfile`, cujo estágio de build compila uma vez os hosts do `Services.slnf`, então o bake compila uma vez só e cada alvo copia a própria saída. O `docs` sai do `docs-public/Dockerfile`, e o `study` sai do `docs-site/Dockerfile` com os mesmos argumentos da VPS (`DOCS_BASE_URL=/estudo/`, `DOCS_DIR=estudo`). Cada imagem leva os rótulos OCI `org.opencontainers.image.source` e `org.opencontainers.image.revision`.

O cache fica no cache do GitHub Actions (`type=gha`). O estágio de compilação vai num escopo `services` gravado por um alvo só, para que os 16 alvos não disputem o mesmo índice, e cada site de docs tem o seu escopo. Um commit que não muda `src/` reaproveita a compilação inteira.

O job termina com o `images.json`, que mapeia cada nome para `ghcr.io/<dono>/<repo>/<nome>@sha256:<digest>`. Ele sai como output do job, como artefato `images` e no resumo do run, e o job confere que o mapa tem uma entrada para cada alvo do bake.

Sem o bake no laptop, nada muda: o `infra/docker-compose.yml` ganhou `image: ${LAB_IMAGE_<NOME>:-event-sourcing-lab-<serviço>}` em cada serviço construído, com o padrão igual ao nome que o compose já dava, e o `Makefile` usa `UP_BUILD ?= --build`. Os alvos `make up-*` continuam construindo localmente.

## Puxar pelo digest

A action `.github/actions/lab-stack` recebe o mapa no input `images`. Com ele, ela valida que cada referência é `ghcr.io/...@sha256:` com 64 dígitos hexadecimais, exporta `LAB_IMAGE_<NOME>` e `UP_BUILD=--no-build` para o resto do job, faz `docker compose pull` dos 12 serviços enquanto a infraestrutura sobe e confere, serviço por serviço, que a imagem resolvida pelo compose é a referência fixada e existe localmente. Depois disso, `make up-checkout up-transfers up-ledger` sobe tudo com `--no-build`, e até o `make web-e2e-refresh`, que recria o Identity e o BFF no fim, usa as mesmas imagens.

O log de cada job de pilha imprime linhas como `bff runs ghcr.io/hengtan/event-sourcing-lab/bff@sha256:...`, que você compara com o `images.json` do mesmo run para ver que o digest testado é o digest construído.

O `docs-image` faz o mesmo com o `study` e o `docs`. Antes ele construía o portal com a base `/docs/`, que não roda em lugar nenhum, porque na VPS o `/docs/` é o site público. Agora os testes de navegação e de acessibilidade aceitam `DOCS_PATH` (padrão `/docs`, como antes, para rodar local), e o CI os passa contra a imagem `study` servida em `/estudo`, a mesma que o deploy usa.

## Promover

O `promote` só roda num push no `main` e depende de todos os outros jobs, então uma falha em qualquer um deles impede a promoção. Para cada imagem, ele roda `docker buildx imagetools create --prefer-index=false --tag <repo>:main <repo>@<digest>`, que só adiciona a tag ao mesmo manifesto, e confere com `imagetools inspect` que `main` aponta para o digest testado. Depois grava o `release.json`:

```json
{
  "commit": "<sha do commit>",
  "images": { "accounts": "ghcr.io/hengtan/event-sourcing-lab/accounts@sha256:...", "...": "..." },
  "run_attempt": 1,
  "run_id": 123
}
```

O `release.json` fica como artefato `release` do run, guardado por 90 dias, e no resumo do run. Não virou release do GitHub de propósito: uma release cria uma tag git a cada commit no `main` e pediria `contents: write`, enquanto o artefato pede só leitura. O registro durável é o próprio GHCR, já que a tag `sha-<commit>` de cada imagem continua lá depois que o artefato expira.

As permissões seguem o mínimo. O workflow inteiro tem `contents: read` e `packages: read`, e só o `images` e o `promote` recebem `packages: write`, porque são os dois que escrevem no registro.

## Tags de versão

O `images.yml` não constrói mais nada. Numa tag `v*`, ele procura o run de CI bem-sucedido no `main` para o commit da tag, baixa o `release.json` desse run e põe a tag da versão e `latest` nos mesmos digests, conferindo cada um. Se o commit não passou no CI do `main`, o workflow para e diz isso, então uma versão nunca aponta para uma imagem que não foi testada. O arquivo continua separado do `ci.yml` porque reage a outro evento e precisa de `actions: read` para ler o artefato.

## Pull request de fork

Um pull request vindo de um fork recebe um token sem escrita em pacotes, então o `images` não teria como empurrar. O primeiro passo do job compara `github.event.pull_request.head.repo.full_name` com `github.repository` e, quando são diferentes, encerra sem construir e com o output vazio. A `lab-stack` entende o mapa vazio como "construa aqui" e volta ao comportamento antigo, com o build paralelo no próprio runner, e o `docs-image` constrói `study` e `docs` com o mesmo `docker-bake.hcl`. O run de um fork fica mais lento, mas não falha por falta de permissão.

## O guarda do pipeline

O `scripts/ci-test-coverage.py` roda no `checks` e falha o run em dois casos. O primeiro já existia: um projeto de teste que precisa de infraestrutura e não é rodado por nenhum passo de integração. O segundo veio com esta mudança: um job que sobe a pilha completa sem esperar pelo `images` ou sem passar os digests à `lab-stack` (ele voltaria a compilar escondido) e um `promote` que não espera por todos os outros jobs.

## Deploy na VPS

O `scripts/deploy-vps.sh` puxa pelo digest por padrão:

1. Resolve a release. Sem `LAB_RELEASE`, ele usa o último run de CI bem-sucedido de push no `main`, com `gh run list`. Com `LAB_RELEASE=<sha>`, usa o run bem-sucedido daquele commit, e para se não houver um.
2. Baixa o `release.json` desse run com `gh run download`. Se o artefato já expirou, lê os digests das tags `sha-<commit>` com `docker buildx imagetools inspect`.
3. Grava `LAB_IMAGE_ACCOUNTS`, `LAB_IMAGE_IDENTITY`, `LAB_IMAGE_TRANSFERS`, `LAB_IMAGE_BFF`, `LAB_IMAGE_DOCS` e `LAB_IMAGE_STUDY` em `$LAB_DIR/images.env` no servidor, nunca no git, todos no formato `nome@sha256:`.
4. Roda `docker compose pull` e `up -d --no-build`. O `deploy/vps/docker-compose.yml` lê essas variáveis e, sem elas, volta a `lab/<nome>:local`.

As esperas de saúde, o seed, o bloco do Caddy e o smoke continuam iguais. O helper `compose` do `scripts/vps/lib.sh` carrega o `images.env` antes de cada comando, então o `reset-vps.sh` e o seed usam os mesmos digests.

Se os pacotes do GHCR forem privados, o pull anônimo da VPS falha. O script reconhece a resposta (`denied`, `unauthorized` e afins) e para com as duas saídas possíveis, sem imprimir segredo nenhum: tornar os pacotes públicos nas configurações de pacote do GitHub ou fazer `docker login ghcr.io` na VPS com um token que tenha só `read:packages`. O script não cria token.

O caminho de emergência continua lá. Com `LAB_BUILD_ON_VPS=1`, o deploy apaga o `images.env` e constrói na VPS como antes, uma imagem por vez com `nice` e `ionice`. O `scripts/deploy-docs-vps.sh`, que publica só as duas edições de docs construindo no servidor, tira `LAB_IMAGE_DOCS` e `LAB_IMAGE_STUDY` do `images.env` para que a imagem recém-construída seja a que sobe.

## Tempos medidos

| Pipeline | Tempo de parede | Observação |
|---|---|---|
| Serial, um job depois do outro | cerca de 44 min | a soma dos jobs, antes da paralelização |
| Paralelo, cada job de pilha construindo as suas imagens | cerca de 7 a 8 min | run 49672632812 no `main`: 468 s, com o `contracts-and-front` em 463 s como caminho mais longo |
| Construir uma vez e promover | cerca de 8 min | run 49677801736 no pull request: 485 s do primeiro job ao último, com o `images` em 126 s (cache quente) e o `contracts-and-front` em 355 s depois dele |

O tempo de parede ficou praticamente igual, e isso é esperado: o caminho mais longo agora é o `images` seguido do job de pilha mais lento, e a compilação que saiu dos jobs de pilha voltou, uma vez só, no `images`. O ganho está em outro lugar. Os jobs de pilha encurtaram (`contracts-and-front` de 463 s para 355 s, `docs-live` de 358 s para 266 s, as partes do `e2e` de 299 a 388 s para 255 a 316 s e o `docs-image` de 139 s para 73 s), a soma de todos os jobs caiu de 3.154 s para 2.965 s e, principalmente, existe agora um único artefato por commit, testado e implantado pelo mesmo digest. Com o cache frio, como no primeiro run deste pipeline, o bake levou cerca de 3 min 50 s, então um commit que muda `src/` paga esse tempo no `images` antes de os jobs de pilha começarem.
