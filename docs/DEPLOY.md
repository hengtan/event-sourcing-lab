# Demo pública em https://lab.mocktstudio.com

Aqui você descobre o que sobe na demo pública, como subir, como zerar e o que ela não prova. O console, o BFF e os serviços de contas rodam numa VPS própria, atrás de TLS de verdade.

![Console ao vivo, tema claro](imagens/live-console-light.png)
![Console ao vivo, tema escuro](imagens/live-console-dark.png)

## O que sobe

É uma stack Docker Compose em `/srv/lab` (projeto `lab`), com o que está em `deploy/vps/docker-compose.yml`:

| Serviço | Papel | Teto de memória |
|---|---|---|
| `docs` (Caddy) | site público de documentação (`docs-public`, HTML estático, inglês e português, referência da API em Scalar), imagem construída no CI e puxada pelo digest | 48 MB |
| `study` (Caddy) | edição de estudo (`docs-site`, Docusaurus), atrás de login em `/estudo/` | 48 MB |
| `edge` (Caddy) | serve o console estático e repassa `/bff/*` e `/api/*` ao BFF | 64 MB |
| `bff` | sessão por cookie, proxy para os serviços | 256 MB |
| `identity` | cadastro, login, TOTP | 256 MB |
| `accounts-api` | contas, depósitos, saques, extrato, SSE | 256 MB |
| `transfers` | saga de transferência | 256 MB |
| `eventstore` | EventStoreDB | 768 MB (cache de chunks e de stream reduzidos) |
| `mongo` | projeções e revogação (cache WiredTiger de 0,25 GB) | 512 MB |
| `postgres` | estado do saga | 256 MB |
| `redis` | sessões do BFF, cache quente e contadores do limite de taxa compartilhado | 96 MB (`maxmemory` 64 MB) |
| `mailpit` | caixa de entrada do SMTP do Identity, só rede interna | 64 MB |

Os tetos somam cerca de 2,8 GB, mas o consumo medido logo depois do deploy e do smoke ficou em cerca de 1 GB. O `ledger-migrate` (192 MB) não fica de pé: é um job de uma vez só, que o deploy roda e remove, como explica [Papéis do razão no Postgres que já existe](#papéis-do-razão-no-postgres-que-já-existe).

Kafka, Debezium, os seis serviços de checkout (pedidos, estoque, pagamentos, notas, notificações, antifraude), Ledger, FakeBank, AgentTools e observabilidade não sobem. Como a tela de pedidos, o estoque e a privacidade dependem do checkout, o console público é compilado com `VITE_LAB_COMMERCE=off`, que tira esses itens do menu. A tela de operações (Ledger) só aparece para a equipe e não está disponível. Todos esses serviços continuam no repositório e na stack local.

## Duas edições da documentação

O repositório mantém duas edições da documentação, cada uma com seu papel:

- A edição pública fica em `/docs/` (`docs-public`). É um site enxuto e estático, com inglês primeiro e português a um clique (`/docs/en/` e `/docs/pt/`), que traz um tour de 9 passos, as decisões, a arquitetura e a referência da API (Scalar, com "Try it" na própria sessão do visitante). Ela é construída por `docs-public/Dockerfile`, servida pelo container `docs` e é o que o GitHub Pages publica.
- A edição de estudo fica em `/estudo/` (`docs-site`, Docusaurus) e reúne o material denso, com guias, preparação e anotações. Ela sobe como o container `study`, construído por `docs-site/Dockerfile` com `DOCS_BASE_URL=/estudo/` e `DOCS_DIR=estudo`, e **só abre com login** (HTTP basic auth no `edge`). Nunca vai para o GitHub Pages, e a edição pública nunca aponta para ela.

Alguns pontos importam aqui:

- A senha da edição de estudo é gerada uma vez pelo `scripts/deploy-vps.sh` (ou pelo `scripts/deploy-docs-vps.sh`) e fica **só** em `/srv/lab/.env`, nas variáveis `STUDY_BASIC_AUTH_USER`, `STUDY_BASIC_AUTH_PASSWORD` e `STUDY_BASIC_AUTH_HASH` (o hash bcrypt que o Caddy usa, entre aspas simples por causa dos `$`). Para ler, rode `ssh darktube 'grep ^STUDY_BASIC_AUTH_ /srv/lab/.env'`. O compose falha se o hash faltar (`${VAR:?}`), então o `/estudo/` nunca sobe aberto por engano.
- Cada edição traz a própria CSP, gerada no build (`csp.txt`). No `edge`, os ramos `/docs*` e `/estudo*` repassam a CSP da imagem correspondente, enquanto o console continua com a dele nos outros ramos. Os demais cabeçalhos de segurança vêm do `edge`, que remove os duplicados, e o ramo `/estudo*` ainda manda `X-Robots-Tag: noindex` e `Cache-Control: private, no-store`.
- Os três não se atrapalham, porque os arquivos do console ficam em `/assets/*`, os do site público em `/docs/assets/*` e os da edição de estudo em `/estudo/assets/*`, e as regras de cache e de compressão do console excluem `/docs` e `/estudo`. Um caminho desconhecido sob `/docs` responde 404 do site público, nunca o `index.html` do console.
- Os pedidos "Try it" do Scalar vão para `/api/<serviço>/...` na mesma origem, passando pelo BFF, com o cabeçalho `X-Lab-Csrf: 1` e a sessão que o visitante abre no painel de login do site. Nenhuma credencial vem preenchida e nenhuma é guardada.
- Se o Caddyfile do `edge` mudar, o deploy recarrega só o `lab-edge`, já que o arquivo é montado por bind e o container não o relê sozinho.
- O `scripts/deploy-docs-vps.sh` publica **só** as duas edições. Ele pega a trava de deploy no servidor (`/srv/lab/.deploy.lock`, a mesma do `scripts/deploy-vps.sh`) e espera qualquer build ou pull em andamento terminar, registra os códigos HTTP de `mocktstudio.com`, `grana.mocktstudio.com` e `lab.mocktstudio.com` antes e depois (precisam ser iguais), guarda cópia do Caddyfile e do compose no servidor, valida o Caddyfile antes de recarregar e desfaz tudo se algo falhar. Ele não recompila os serviços .NET.
- A verificação fica com o `scripts/smoke-public.sh` (site público em 200 em inglês e português, CSP estrita, CSP do console intacta, passo do tour, decisões, referência, OpenAPI mesclado, imagem de diagrama, `/estudo/` em 401 sem credenciais e nenhum link do site público para ela) e com o Playwright em `docs-site` (`tests/e2e-public/lab.spec.mjs`, um arquivo por vez, com `docs-site/playwright.public.config.mjs`). O site público tem ainda os próprios testes em `docs-public/tests` (guarda de conteúdo, paridade EN e PT, build determinístico, links, orçamento de bytes, axe nos dois temas, teclado).
- Para manter as duas em dia, qualquer mudança de comportamento ou de arquitetura atualiza a edição de estudo (`docs/` em português e o espelho em inglês) **e** a página pública cujas fontes mudaram. O `make docs-public-check` aponta qual página é, e o `make docs-public-ack` registra a revisão. Os detalhes estão em `docs/DOCUMENTACAO-VISUAL.md`.
- `LAB_SKIP_WEB=1 scripts/deploy-vps.sh` pula a compilação e o envio do console.

## Rede e exposição

- O proxy da VPS (`proxy-caddy`) termina TLS (Let's Encrypt automático) e encaminha `lab.mocktstudio.com` ao container `lab-edge` pela rede `web`. O script adiciona o bloco no Caddyfile entre as marcas `# >>> lab` e `# <<< lab`, depois de um backup, e só recarrega se `caddy validate` passar. Se a validação falhar, o arquivo volta ao backup.
- Nenhuma porta é publicada no host além das 80 e 443 do proxy que já existia. Todo o resto vive na rede `lab_internal` (`internal: true`, sem rota para fora, sub-rede fixa 10.77.77.0/24).
- Só o `edge` toca as duas redes, por isso pelo domínio público chegam apenas o console e as rotas `/bff/*` e `/api/*` do BFF. Kafka não existe aqui, e EventStoreDB, Mongo, Postgres, Redis, Identity, Accounts, Transfers e Mailpit não têm caminho de fora.
- O IP do visitante segue de `proxy-caddy` ao `edge` (`X-Forwarded-For`), do `edge` ao BFF e do BFF ao Identity, para que o limite por IP valha por pessoa. O BFF e o Identity só confiam nesse cabeçalho quando ele vem de 10.77.77.0/24.

## Contêineres endurecidos

Com isto, um serviço comprometido na VPS encontra muito pouco para usar: não escreve no próprio sistema de arquivos, não tem capacidade do kernel, não ganha privilégio por um binário setuid e não roda como root. Todo serviço do `deploy/vps/docker-compose.yml` sobe com:

- `read_only: true`. Os caminhos que cada imagem realmente escreve, levantados com `docker diff` nos contêineres que já rodavam na VPS, viram tmpfs pequenos: `/tmp` em todos, `/home/app` nos serviços .NET (onde o ASP.NET Core guardaria as chaves do Data Protection; nenhum desses serviços as usa, já que não há cookie, antiforgery nem outro payload protegido, por isso perdê-las num restart não custa nada), `/run/postgresql` no Postgres, `/opt/eventstore/.aspnet` no EventStoreDB e `/config` e `/data` nos três Caddy. Os dados continuam nos mesmos volumes nomeados.
- `cap_drop: [ALL]`. Só os três Caddy (`docs`, `study` e `edge`) recebem `NET_BIND_SERVICE` de volta, porque o binário do Caddy traz essa capacidade como capacidade de arquivo e o kernel recusa executá-lo se ela não estiver no conjunto limite. Com `no-new-privileges` e usuário comum, o processo não fica com ela; o `edge` escuta na porta 80 porque o Docker abre as portas baixas dentro do contêiner (`net.ipv4.ip_unprivileged_port_start=0`).
- `security_opt: [no-new-privileges:true]`, um `pids_limit` (de 64 no Redis e no Mailpit a 512 no EventStoreDB e 1024 no Mongo) e o `mem_limit` que já existia. O Mongo tem a maior folga porque o `mongod` usa uma thread por conexão, e cada um dos três serviços .NET que falam com ele pode abrir até 100 conexões no pool, o que sozinho já chegaria perto de 512. Os outros limites saem do que os serviços rodam hoje, não de um teste de carga. O health check do Mongo também roda o `mongosh` com `HOME=/tmp`, já que a home do usuário `mongodb` é `/data/db` e, sem isso, o `mongosh` gravaria seus logs no volume de dados a cada cinco segundos.
- Um `user` explícito que não é root: `app` nos serviços .NET, `eventstore`, `mongodb`, `postgres` e `redis` nas imagens oficiais, e 65534 (nobody) no Mailpit e nos Caddy. Antes, Postgres, Mongo e Redis começavam como root e trocavam de usuário no entrypoint, e o Mailpit e os Caddy rodavam como root o tempo todo. Os volumes já pertenciam a esses usuários (999 no Mongo e no Postgres, 1000 no EventStoreDB), então o deploy não mexe em dono nem apaga volume.

As seis imagens de terceiros (EventStoreDB, Mongo, Postgres, Redis, Mailpit e Caddy) estão presas por digest, no formato `nome:tag@sha256:...`. Os digests são os que a VPS rodava quando o endurecimento entrou, então o próximo deploy troca só as flags, não os bytes das imagens. Atualizar uma delas passa a ser um commit que muda o digest. As imagens construídas aqui continuam vindo de `LAB_IMAGE_*`, que o deploy preenche com o digest que o CI testou.

Três coisas provam isso:

- `make vps-policy`, no job `guardrails`, lê o compose e falha se um serviço não tiver alguma dessas flags, se rodar como root ou sem `user`, se pedir outra capacidade ou `privileged`, se compartilhar um namespace do host (`network_mode`, `pid`, `ipc`, `uts`, `userns_mode` ou `cgroup`), se desligar o seccomp, o AppArmor ou o SELinux, se montar o socket do Docker, a raiz do host ou um caminho do sistema como `/etc`, `/proc` ou `/var/lib/docker`, ou se uma imagem de terceiro não tiver digest. Os testes em `tests/deploy/test_vps_compose_policy.py` alteram o arquivo real serviço por serviço e conferem que cada alteração é pega.
- O job `vps-boot` sobe o próprio `deploy/vps/docker-compose.yml` no runner com a mesma biblioteca do deploy (`scripts/vps/lib.sh`), confere cada contêiner com `docker inspect` e `docker top` (raiz somente leitura, `CapDrop` igual a `ALL`, nenhum `CapAdd` além de `NET_BIND_SERVICE`, `no-new-privileges`, limites e nenhum processo com uid 0), semeia pelo fluxo real, roda o `scripts/smoke-public.sh` atrás de um Caddy com CA local, como o `proxy-caddy` do servidor, roda o contêiner `ledger-migrate`, endurecido como os outros, para separar os papéis do razão e conferir o livro, e no fim confere que o `mongosh` não deixou nada em `/data/db`. Os testes em `tests/deploy/test_vps_lib.py` rodam essa conferência contra um `docker` falso e mostram que cada flag ausente, um `cap_add` em tempo de execução e um processo root a fazem falhar.
- O `scripts/deploy-vps.sh` roda a mesma conferência (`hardening_check`) no servidor, logo depois que a stack fica saudável, e para se algum contêiner não estiver endurecido. O `scripts/deploy-docs-vps.sh` a roda nos três contêineres que recria (`docs`, `study` e `edge`) e volta atrás se um deles falhar. Antes de qualquer um dos dois subir os contêineres, o `edge_mounts_readable` deixa o console em `/srv/lab/web` e o Caddyfile do edge legíveis por outros usuários, já que o edge rodava como root e agora lê essas montagens como uid 65534.

O que fica de fora: as imagens base dos Dockerfiles (`dotnet/sdk`, `dotnet/aspnet`, `node`, `caddy`) ainda são puxadas pela tag, o runtime .NET é o `aspnet:9.0` completo e não a variante chiseled, os contêineres avulsos do deploy (o `python:3.12-alpine` do seed e o `caddy:2-alpine` que gera o hash da senha de estudo) não passam pela política, e não houve varredura de CVE antes e depois. Os bancos de verdade da VPS ainda não subiram com as flags novas: a única evidência é o dono dos volumes lido por ssh e o job `vps-boot`, que parte de volumes vazios. O primeiro deploy com este arquivo recria todos os contêineres de banco de uma vez, então conte com uma queda curta enquanto eles voltam.

## Configuração de produção

- Todos os serviços .NET rodam com `ASPNETCORE_ENVIRONMENT=Production`. O provedor de e-mail `fake` e o `/dev/outbox` se recusam a subir em Production, então não estão ligados (o endpoint responde 404 dentro da rede).
- Com `Bff:SecureCookies=true`, o cookie é `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, sem `Domain`.
- HSTS, CSP e os demais cabeçalhos vêm do `deploy/vps/edge/Caddyfile` (os mesmos de `clients/web/deploy/Caddyfile`).
- Os segredos `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD`, `LEDGER_APP_PASSWORD` e `DEMO_PASSWORD` são gerados no servidor na primeira execução e ficam em `/srv/lab/.env` (modo 600, dono do deploy). Nada disso vai para o git. Para ler a senha da demo, rode `ssh darktube "grep DEMO_PASSWORD /srv/lab/.env"`.
- Os limites ficam ligados e mais apertados que os do laptop: login 6 por minuto por IP, cadastro 2, global do Identity 120, global do BFF 600 e escrita 60 por minuto, concorrência de escrita 32, no máximo 200 transferências em voo (100 por tenant), 3 streams SSE por cliente e 3 e-mails por hora por endereço.

## E-mail e cadastro na demo

A entrega real de e-mail não foi provada, e confirmar a conta exige abrir o link recebido. Por isso o cadastro aberto está **fechado** na demo: o `edge` responde 403 (`demo.registration_closed`) a qualquer rota `/api/identity/customers*`. Você entra com usuários pré-cadastrados, que o `scripts/seed-demo.py` cria pelo fluxo real (cadastro, leitura do token na caixa do Mailpit, confirmação, login). A senha é o valor de `DEMO_PASSWORD` do servidor, e quem publica a demo a divulga junto com o endereço.

Na demo, a tela de entrada do console avisa que o cadastro está fechado e aponta para a tabela abaixo, e tanto ela quanto a barra lateral têm um link de volta para a documentação em `/docs/`. O aviso e os links vêm de três variáveis de build (`VITE_LAB_DOCS_URL`, `VITE_LAB_DEMO_GUIDE_URL` e `VITE_LAB_DEMO_GUIDE_URL_PT`) que o `scripts/vps/build-console.sh` define, e o script falha se o endereço da lista não chegar ao bundle. Um build local sem essas variáveis não mostra nem o aviso nem os links. O link da lista aponta para o título desta seção no GitHub, então renomear o título exige ajustar o script. A opção de criar conta continua na tela, e quem a usa recebe a recusa do `edge`.

| Usuário | Tenant e moeda | O que tem |
|---|---|---|
| `ana@uk.demo.test` | uk, GBP | conta corrente e poupança |
| `diego@uk.demo.test` | uk, GBP | conta corrente e poupança (o outro usuário do mesmo tenant, para transferências entre pessoas) |
| `bruno@us.demo.test` | us, USD | conta corrente e poupança |
| `carla@br.demo.test` | br, BRL | conta corrente e poupança |
| `smoke@uk.demo.test` | uk, GBP | duas contas vazias, usadas só por `smoke-public`, que deposita e transfere nelas; não use para olhar a demo |

Cada um dos quatro primeiros recebe duas contas e 60 dias de histórico (`SEED_DAYS`, de 30 a 90), de 60 dias atrás até uma hora antes do deploy. A linha do tempo é calculada de trás para frente a partir do fim da janela, e o último pagamento grande tem sempre de 8 a 12 dias de idade (nunca cai nas últimas 72 horas), assim o gráfico não termina numa parede vertical.

Cada pessoa tem uma renda própria. A ana recebe salário mensal e freelances irregulares (GBP), o diego recebe folha a cada 14 dias (GBP), o bruno também recebe folha a cada 14 dias (USD) e a carla recebe adiantamento e salário, mais Pix de conhecidos (BRL). Todos têm depósitos extras e reembolsos ocasionais, de modo que quase toda semana tem entrada. A corrente abre com uma transferência de outro banco (o saldo inicial), e o aluguel sai no dia do pagamento. Os gastos são variados: mercado, comer fora, transporte, contas fixas (luz, água, telefone e internet), assinaturas, compras maiores, saúde e saques, com comerciantes e pagadores na moeda de cada um. São entre 70 e 110 lançamentos por pessoa em 60 dias, com aporte para a poupança a cada ciclo de pagamento e rendimento na poupança. A "poupança" é só a segunda conta do cliente, já que o modelo não tem nome nem tipo de conta, e o console mostra as duas como conta corrente.

O gerador é determinístico (a mesma semente por pessoa) e ajusta o gasto flexível a cada ciclo de pagamento. Assim, o saldo da corrente fica entre 20% e 130% da renda mensal depois do décimo dia e termina entre 25% e 110% dela, e o líquido da janela (sem contar transferências internas) fica entre 8% e 20% das entradas. Nas últimas 8 semanas inteiras há saída em todas, entrada em pelo menos 7 e, no mínimo, 2 semanas de déficit e 2 de superávit, e nenhuma entrada passa de 55% do total.

Isso é provado sem rede por `python3 scripts/verify-seed-timeline.py` (ou `make seed-check`). O script monta a linha do tempo das quatro pessoas para 30, 60 e 90 dias em 400 datas de fim diferentes, imprime a tabela semanal (entradas, saídas, líquido, saldo mínimo e final) e falha se alguma meta for violada, e `--export DIR` grava um JSON por pessoa. Há duas exceções por construção: com 30 dias a ana tem um único salário na janela, então o teto de 55% não se aplica a ela, e abaixo de 4 semanas inteiras não há alternância a medir. O verificador não toca Identity, Transfers nem a VPS, ou seja, não prova que o seed completo roda no servidor.

Transferências entre as próprias contas e entre ana e diego (mesmo tenant) entram no histórico como débito na origem e crédito no destino, com a data simulada. No fim, o saga roda em tempo real: corrente para poupança de cada um e ana com diego (concluídas), uma da poupança da ana maior que o saldo (termina em `Compensated` com "Insufficient funds", sem tirar dinheiro), e bruno para ana e ana para bruno entre tenants. O app não deixa cruzar tenant, então o débito acontece, a conta destino "não foi encontrada" e o saga compensa devolvendo o valor. É essa a demonstração de transferência que falha com compensação. Nenhuma transferência fica em andamento, porque o saga conclui em milissegundos e não há como segurá-lo no meio sem mexer no armazenamento, então isso não foi feito.

### O histórico é sintético, e como ele foi gravado

Os eventos de conta guardam a hora em que o serviço os gravou, então um seed comum produziria tudo no mesmo instante e o gráfico de saldo viraria um pico vertical. Os eventos não foram editados nem redatados depois. Em vez disso, o serviço Accounts aceita, durante o seed e só nele, um cabeçalho interno `X-Seed-Clock` com a hora simulada, e grava o evento com essa hora desde o início. O cabeçalho vale por pedido, em ordem não decrescente por conta, e nunca no futuro.

O mecanismo está cercado por todos os lados (detalhes em `docs/SEGURANCA-WEB.md`):

- Ele vem desligado por padrão (`Seed:ClockEnabled=false`), e desligado o cabeçalho é ignorado.
- Em Production ele exige também `Seed:DemoMode=true`, senão o serviço não sobe.
- Ele só liga durante o seed. O deploy recria o `accounts-api` com o relógio ligado e na rede interna, semeia e recria o serviço com o relógio desligado. Depois confere, com um depósito de teste, que o cabeçalho passou a ser ignorado.
- O serviço recusa o cabeçalho quando ele vem de um proxy (`X-Forwarded-For`), de um endereço fora das redes internas, com hora no futuro ou voltando no tempo na mesma conta.
- O BFF só repassa cabeçalhos de uma lista fixa e o `edge` remove o `X-Seed-Clock`. O `scripts/smoke-public.sh` manda o cabeçalho de fora e confere que o evento sai com a hora real.
- Os créditos entre contas do histórico usam um token de serviço gerado dentro do container do seed com a chave de assinatura, que não sai do servidor.

A hora do evento, o extrato, o saldo numa data (`balance-at`, a viagem no tempo) e o gráfico leem as mesmas datas dos eventos. Isso foi conferido pela URL pública para as oito contas: o saldo é igual à soma das linhas do extrato, o `balance-at` no meio do período é igual à soma das linhas até aquele instante e as linhas estão em ordem de tempo. Os ids das contas mudam a cada reseed (o `reset-vps.sh` apaga os volumes), então links e anotações com ids antigos deixam de valer. As transferências do saga e as compensações têm a data real do deploy, porque o Transfers não conhece o relógio do seed.

Os saldos da corrente e da poupança ao fim do histórico, antes das transferências ao vivo do saga, variam com a data do deploy, já que a janela acompanha essa data (faixa vista em 400 datas): ana 1.743 a 2.638 GBP e cerca de 606 GBP; diego 770 a 1.368 GBP e 605 a 875 GBP; bruno 1.485 a 2.638 USD e 1.178 a 1.508 USD; carla 2.980 a 4.583 BRL e cerca de 1.425 BRL. As transferências ao vivo movem 50 GBP, 75 USD ou 150 BRL da corrente para a poupança de cada um e alguns GBP entre ana e diego. Depois disso, os saldos mudam conforme as pessoas usam a demo, até o próximo `reset-vps.sh`.

O seed é idempotente. Se todos os usuários já têm contas, ele não faz nada, e se encontra um usuário com uma conta só (seed interrompido), recusa e pede `reset-vps.sh`. Uma conta avulsa não pode ser apagada pelo fluxo real (o log de eventos só cresce), por isso a limpeza de lixo é o reset. Cada gravação do histórico precisa de referência única, já que o serviço trata referência repetida como duplicata, então o seed põe a data na referência.

O Mailpit fica só na rede interna, sem porta e sem rota pública, e a interface dele não é exposta nem atrás de senha.

## Subir e atualizar

```bash
scripts/deploy-vps.sh
```

O script é idempotente e segue esta ordem: descobre a release que o CI promoveu, confere as assinaturas das imagens dela, faz um checkout limpo desse commit num diretório temporário, pega a trava de deploy no servidor, confere a memória disponível (e para se houver menos de 7 GB de folga e a stack ainda não existir), compila o console, sincroniza o código com `rsync`, gera os segredos que faltam, grava os digests em `/srv/lab/images.env` e puxa as imagens, sobe a stack com `--no-build`, espera os health checks, confere o endurecimento de cada contêiner, aplica os papéis do razão no Postgres e confere o livro, semeia os usuários (uma vez), adiciona o bloco do proxy e roda `scripts/smoke-public.sh` contra o endereço público. As variáveis são `LAB_SSH` (padrão `darktube`), `LAB_HOST`, `LAB_DIR`, `LAB_RELEASE`, `LAB_WAIT_MINUTES`, `LAB_ALLOW_TAG_FALLBACK`, `LAB_REQUIRE_SIGNATURES`, `LAB_SKIP_SIGNATURE_CHECK`, `LAB_BUILD_ON_VPS` e `LAB_ALLOW_DIRTY`.

Esse caminho pelo digest está escrito, mas ainda não rodou contra o servidor. Nada é compilado na VPS. Sem `LAB_RELEASE`, o script usa o último run de CI bem-sucedido de push no `main`; com `LAB_RELEASE=<sha>`, usa o run daquele commit e para se ele não passou. Os digests vêm do `release.json` do run, e se ele não puder ser lido o script para; só com `LAB_ALLOW_TAG_FALLBACK=1` ele aceita os digests para onde as tags `sha-<commit>` apontam agora, que podem ter mudado. O console, o compose, o Caddyfile e o seed saem de um checkout limpo do commit da release (`git worktree add` num diretório temporário, removido no fim), então nenhum arquivo fora de commit da sua árvore chega à VPS. Antes do checkout e da trava, se a sua máquina tiver o cosign, o script confere que cada digest da release foi assinado pelo `ci.yml` no `main` para aquele commit e traz o SBOM atestado, e para se algum falhar; sem o cosign, ele avisa `SIGNATURE CHECK SKIPPED` e segue, a menos que `LAB_REQUIRE_SIGNATURES=1` esteja definido. Uma release promovida antes de o CI assinar as imagens não tem assinatura, então um rollback com `LAB_RELEASE=<sha antigo>` numa máquina com cosign para com `NOT SIGNED`; para voltar a ela de propósito, passe `LAB_SKIP_SIGNATURE_CHECK=1`, que também avisa que a conferência foi pulada. O `images.env` só é trocado depois que o pull dá certo. Se o pull anônimo falhar porque os pacotes do GHCR são privados, o script para e explica as duas saídas: tornar os pacotes públicos ou fazer `docker login ghcr.io` na VPS com um token só de `read:packages`. Como caminho de emergência, `LAB_BUILD_ON_VPS=1 scripts/deploy-vps.sh` constrói as imagens no servidor a partir do `HEAD` atual, uma por vez com `nice` e `ionice`, e só apaga o `images.env` depois que o build termina bem. Ele recusa uma árvore de trabalho suja, a menos que você passe `LAB_ALLOW_DIRTY=1`. O fluxo completo está em [PIPELINE-DE-CI.md](PIPELINE-DE-CI.md).

Na sua máquina você precisa de Node.js com npm, além de `ssh` e `rsync`. O console é compilado localmente por `scripts/vps/build-console.sh`, que roda `npm ci` em `clients/typescript` e em `clients/web` sempre que falta `node_modules` ou o `package-lock.json` mudou desde a última instalação. Isso importa porque o console importa o client tipado direto de `clients/typescript/src`, então um checkout limpo sem as dependências do client quebrava o build com `TS2307` em `openapi-fetch`. Você pode rodar o script sozinho para conferir o build sem tocar no servidor.

## Papéis do razão no Postgres que já existe

O Postgres da VPS já tem dados, porque a busca de extrato do Accounts e o estado do saga moram no banco `ledger`. O deploy aplica nele a divisão de papéis do razão ([LEDGER.md](LEDGER.md#papel-mínimo-no-postgres-e-conferência-do-livro)) sem zerar nada. A próxima execução de `scripts/deploy-vps.sh` faz o seguinte, e as execuções seguintes repetem tudo sem efeito colateral:

1. Grava `LEDGER_APP_PASSWORD` em `/srv/lab/.env` se ainda não existir (`openssl rand -hex 24`). A senha nunca é impressa.
2. Acrescenta a imagem `ledger` às que saem do `release.json` e ao pull por digest, que passa a gravar `LAB_IMAGE_LEDGER` em `/srv/lab/images.env`.
3. Depois que a stack fica saudável, roda `docker compose --profile migrate run --rm -T ledger-migrate` contra o mesmo volume `postgres-data`. O job conecta como `lab` e, numa transação só, cria as tabelas do razão que faltarem, os gatilhos de só crescer e de `TRUNCATE`, o papel `ledger_app` e as permissões dele. As tabelas que já existem, como as `statement_search_*`, não mudam, e o `ledger_app` não recebe nada nelas. O job também revoga qualquer filiação do `ledger_app` em outro papel e tira `TEMPORARY` do banco `ledger` de `PUBLIC`, o que não afeta nenhum serviço da VPS, porque todos os outros conectam como `lab`, que é superusuário. Se o job recusar, o deploy para com a stack de pé e o banco como estava.
4. Roda `verify` como `ledger_app`, só leitura, e imprime o resultado por tenant. Uma divergência vira um aviso no log do deploy e não derruba a demo.

O `ledger-migrate` fica no perfil `migrate`, então o `up -d` de sempre não o sobe e nada dele fica rodando. O deploy só roda os passos 3 e 4 quando o compose da release define o serviço, por isso voltar para uma release anterior continua funcionando, e as tabelas e o papel ficam onde estão. Para repetir à mão no servidor, com as imagens da release que está no ar:

```bash
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate'
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate verify'
```

Quando o `verify` aponta divergência, nenhum lançamento feito pelo serviço a resolve, e o item de operação reabre toda noite. O roteiro está em [Como fechar um incidente](LEDGER.md#como-fechar-um-incidente), e os comandos do dono rodam pelo mesmo job, depois de investigar. Para uma linha editada, o `correct-journal` lança a correção na conta de suspense do tenant, acerta os saldos e aceita o lançamento numa transação só. O `repair-balances` só serve para um saldo editado sozinho, e recusa enquanto houver lançamento editado sem correção. O `accept-journal` fica para um lançamento cujo dinheiro já foi acertado de outro jeito:

```bash
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate correct-journal TENANT REFERENCIA CONTA "incidente"'
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate repair-balances'
ssh darktube 'cd /srv/lab/app/deploy/vps && set -a && . /srv/lab/images.env && set +a && docker compose --env-file /srv/lab/.env -p lab --profile migrate run --rm -T ledger-migrate accept-journal TENANT REFERENCIA "incidente e como o dinheiro foi acertado"'
```

Para conferir o papel sem abrir o `.env`, rode `ssh darktube "cd /srv/lab/app/deploy/vps && docker compose --env-file /srv/lab/.env -p lab exec -T postgres psql -U lab -d ledger -c '\du ledger_app'"`. A saída precisa mostrar o papel sem `Superuser`, `Create role` e `Create DB`, e trocar `\du ledger_app` por `\drg ledger_app` não pode listar nenhuma filiação. Se um dia for preciso remover o papel, rode como `lab` no banco `ledger`: `DROP OWNED BY ledger_app; DROP ROLE ledger_app;`.

## Zerar e remover

```bash
scripts/reset-vps.sh            # apaga os volumes do lab, semeia de novo
scripts/teardown-vps.sh --yes   # tira o bloco do proxy, a stack, as imagens e /srv/lab
```

Os dois só tocam no projeto `lab`, no bloco marcado do Caddyfile e em `/srv/lab`.

## Verificação

O `scripts/smoke-public.sh` (variável `DEMO_PASSWORD`, `LAB_URL` opcional) confere tudo isto por HTTPS: certificado válido, HSTS e CSP, redirecionamento de 80 para 443, `/dev/outbox` fora do ar, cadastro fechado, login sem o cabeçalho CSRF recusado, login pelo BFF, cookie `__Host-` com `HttpOnly`/`Secure`/`SameSite=Strict`/sem `Domain`, corpo do login sem token, depósito, evento de saldo chegando pelo SSE sem buffer, transferência concluída, código de comprovante que leva à mesma transferência e código malformado em 404, busca no extrato achando um texto do extrato e busca vazia em 400, analytics do tenant em 403 para cliente comum, token forjado da sala de espera recusado, escrita sem CSRF recusada, logout e replay do cookie recusado.

Para rodar o Playwright contra a URL pública: `cd clients/web && DEMO_PASSWORD=... npx playwright test -c playwright.public.config.ts --output=/tmp/pw-public`.

## Limites, ditos sem enfeite

- É um único nó, sem alta disponibilidade, então se a VPS cair, a demo cai junto. As outras aplicações da VPS dividem CPU e disco com ela.
- O `accounts-api` roda numa réplica só e sem o gateway L7. As duas réplicas atrás do YARP, com sonda de prontidão e drenagem, existem só na stack local (`make up-gateway`, [GATEWAY.md](GATEWAY.md)).
- Os dados são de demonstração e podem ser apagados a qualquer momento (`reset-vps.sh`). Não há backup.
- Qualquer pessoa com a senha da demo entra como os três usuários e mexe nos mesmos saldos. Isso é de propósito, e os tetos acima limitam o estrago.
- A entrega de e-mail para provedores reais não foi exercitada, só o SMTP até o Mailpit.
- Não há Kafka, checkout, Ledger nem observabilidade na VPS, ou seja, o que a demo mostra é a parte de contas e transferências com event sourcing. O job de migração do razão roda lá a cada deploy, mas só prepara o banco e o papel `ledger_app`, e o caminho até agora foi provado no CI e contra um Postgres 16 local, não na VPS.
- O proxy da VPS não tem Cloudflare na frente deste host (DNS direto). Se o proxy da Cloudflare for ligado, a regra de IP do cliente muda (veja `Cf-Connecting-Ip`).
- Não foi feito teste de carga nem de segurança ofensiva contra a URL pública.
