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
| `redis` | sessões do BFF e cache quente | 96 MB (`maxmemory` 64 MB) |
| `mailpit` | caixa de entrada do SMTP do Identity, só rede interna | 64 MB |

Os tetos somam cerca de 2,8 GB, mas o consumo medido logo depois do deploy e do smoke ficou em cerca de 1 GB.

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

## Configuração de produção

- Todos os serviços .NET rodam com `ASPNETCORE_ENVIRONMENT=Production`. O provedor de e-mail `fake` e o `/dev/outbox` se recusam a subir em Production, então não estão ligados (o endpoint responde 404 dentro da rede).
- Com `Bff:SecureCookies=true`, o cookie é `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, sem `Domain`.
- HSTS, CSP e os demais cabeçalhos vêm do `deploy/vps/edge/Caddyfile` (os mesmos de `clients/web/deploy/Caddyfile`).
- Os segredos `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD` e `DEMO_PASSWORD` são gerados no servidor na primeira execução e ficam em `/srv/lab/.env` (modo 600, dono do deploy). Nada disso vai para o git. Para ler a senha da demo, rode `ssh darktube "grep DEMO_PASSWORD /srv/lab/.env"`.
- Os limites ficam ligados e mais apertados que os do laptop: login 6 por minuto por IP, cadastro 2, global do Identity 120, global do BFF 600 e escrita 60 por minuto, concorrência de escrita 32, no máximo 200 transferências em voo (100 por tenant), 3 streams SSE por cliente e 3 e-mails por hora por endereço.

## E-mail e cadastro na demo

A entrega real de e-mail não foi provada, e confirmar a conta exige abrir o link recebido. Por isso o cadastro aberto está **fechado** na demo: o `edge` responde 403 (`demo.registration_closed`) a qualquer rota `/api/identity/customers*`. Você entra com usuários pré-cadastrados, que o `scripts/seed-demo.py` cria pelo fluxo real (cadastro, leitura do token na caixa do Mailpit, confirmação, login). A senha é o valor de `DEMO_PASSWORD` do servidor, e quem publica a demo a divulga junto com o endereço.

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

O script é idempotente e segue esta ordem: descobre a release que o CI promoveu, faz um checkout limpo desse commit num diretório temporário, pega a trava de deploy no servidor, confere a memória disponível (e para se houver menos de 7 GB de folga e a stack ainda não existir), compila o console, sincroniza o código com `rsync`, gera os segredos que faltam, grava os digests em `/srv/lab/images.env` e puxa as imagens, sincroniza o console, sobe a stack com `--no-build`, espera os health checks, semeia os usuários (uma vez), adiciona o bloco do proxy e roda `scripts/smoke-public.sh` contra o endereço público. As variáveis são `LAB_SSH` (padrão `darktube`), `LAB_HOST`, `LAB_DIR`, `LAB_RELEASE`, `LAB_WAIT_MINUTES`, `LAB_ALLOW_TAG_FALLBACK`, `LAB_BUILD_ON_VPS`, `LAB_ALLOW_DIRTY`, `LAB_HEALTH_TRIES`, `LAB_ROLLBACK`, `LAB_RESTORE_KEPT` e `LAB_REHEARSE_BROKEN`. Antes de trocar qualquer coisa, o script guarda a release em uso para poder voltar a ela, como explica a seção de rollback abaixo.

Esse caminho pelo digest está escrito, mas ainda não rodou contra o servidor. Nada é compilado na VPS. Sem `LAB_RELEASE`, o script usa o último run de CI bem-sucedido de push no `main`; com `LAB_RELEASE=<sha>`, usa o run daquele commit e para se ele não passou. Os digests vêm do `release.json` do run, e se ele não puder ser lido o script para; só com `LAB_ALLOW_TAG_FALLBACK=1` ele aceita os digests para onde as tags `sha-<commit>` apontam agora, que podem ter mudado. O console, o compose, o Caddyfile e o seed saem de um checkout limpo do commit da release (`git worktree add` num diretório temporário, removido no fim), então nenhum arquivo fora de commit da sua árvore chega à VPS. O `images.env` só é trocado depois que o pull dá certo. Se o pull anônimo falhar porque os pacotes do GHCR são privados, o script para e explica as duas saídas: tornar os pacotes públicos ou fazer `docker login ghcr.io` na VPS com um token só de `read:packages`. Como caminho de emergência, `LAB_BUILD_ON_VPS=1 scripts/deploy-vps.sh` constrói as imagens no servidor a partir do `HEAD` atual, uma por vez com `nice` e `ionice`, e só apaga o `images.env` depois que o build termina bem. Ele recusa uma árvore de trabalho suja, a menos que você passe `LAB_ALLOW_DIRTY=1`. O fluxo completo está em [PIPELINE-DE-CI.md](PIPELINE-DE-CI.md).

Na sua máquina você precisa de Node.js com npm, além de `ssh` e `rsync`. O console é compilado localmente por `scripts/vps/build-console.sh`, que roda `npm ci` em `clients/typescript` e em `clients/web` sempre que falta `node_modules` ou o `package-lock.json` mudou desde a última instalação. Isso importa porque o console importa o client tipado direto de `clients/typescript/src`, então um checkout limpo sem as dependências do client quebrava o build com `TS2307` em `openapi-fetch`. Você pode rodar o script sozinho para conferir o build sem tocar no servidor.

## Rollback por digest

Aqui você vê o que acontece quando uma release nova não fica de pé, como voltar à anterior sem compilar nada e por que o alvo do rollback só anda depois que uma release prova que está saudável.

O servidor guarda duas cópias de release, com papéis diferentes. A primeira, `/srv/lab/running`, é a release que estava no ar quando a execução começou: o `images.env` com os digests, o commit (`release.sha`), o compose, o Caddyfile, o console e o smoke (o `smoke-public.py` e o `smoke-public.sh` que o chama). O script a tira antes de qualquer arquivo mudar e a usa só para desfazer a execução em curso. A segunda, `/srv/lab/prev`, tem o mesmo conteúdo e é o alvo do `LAB_ROLLBACK=1`. Ela muda num único ponto: depois que a release nova passa nos health checks e no smoke, o script marca essa release como provada em `/srv/lab/release.proven`, que guarda os digests e o commit dela, e só então promove a cópia `running` a `prev`. Por isso nenhum deploy que falha, nenhum ensaio e nenhum rollback mexe no alvo.

A marca de provada falha fechada. Logo depois da cópia, e antes de qualquer arquivo do servidor mudar, o deploy apaga o `release.proven`, e o deploy da documentação faz o mesmo. A marca só volta de dois jeitos: a release passa nos health checks e no smoke, ou um deploy que parou antes da troca devolve todos os arquivos a partir de `running`, e aí a marca que ela tinha volta junto. Uma devolução que falha deixa a release do ar sem marca, então os digests dela nunca viram alvo ao lado de arquivos de uma release que nunca rodou.

A release substituída só vira alvo se cumprir três condições, e quando alguma falha o alvo fica onde estava e o script diz o motivo na saída. Ela precisa fixar as seis imagens por digest, o que deixa de fora o primeiro deploy, uma stack compilada no servidor e uma release mexida por um deploy da documentação, que tira `docs` e `study` do `images.env`. Ela precisa estar marcada como provada quando o deploy começou, o que deixa de fora uma release quebrada que ficou no ar porque não havia para onde voltar e uma release cujos arquivos um deploy da documentação ou uma devolução que falhou deixaram sem conferência. E ela precisa ser diferente da nova, nos digests ou no commit, já que refazer o deploy da release do ar não pode apagar o alvo. Assim, o alvo pode ficar mais de uma release para trás: se a release substituída foi compilada no servidor, por exemplo, o `prev` continua com a última release fixada por digest e provada que veio antes dela. Com um deploy da documentação entre cada dois deploys por digest, o alvo não anda nunca, e esse é o preço de nunca confiar numa release que ninguém conferiu.

Se o deploy para antes de mexer na stack, por exemplo porque o pull falhou, o script devolve o compose, o Caddyfile e o smoke da release do ar a partir de `running` e sai com 1, já que nenhum contêiner foi trocado e o `images.env` continua o mesmo. Isso vale também quando o servidor não tem `images.env` (a stack no ar foi compilada no servidor). O console só é sincronizado depois da troca, então um deploy que para antes nunca muda o que a página pública serve. Se essa devolução também falhar, o script avisa com `PUT-BACK FAILED` e sai com 3. Se a stack já foi trocada e algum passo falha (os health checks, o seed, o proxy ou o smoke), ele restaura os digests de `running`, roda `compose up -d`, espera os health checks, repete o smoke dessa release, marca-a como provada de novo e sai com 2, avisando que houve rollback. A mensagem traz dois tempos: por quantos segundos o lab ficou com a release que falhou, contados da troca do `images.env` até o smoke da anterior passar, e quanto disso foi o rollback em si. O tempo antes da troca não conta, porque nenhum contêiner muda antes dela.

O primeiro deploy por digest substitui uma stack compilada no servidor, que não tem `images.env`. Se ele falhar, o rollback volta para essa stack: devolve os arquivos dela, apaga o `images.env` e roda `compose up -d --no-build`, que sobe as imagens `lab/*:local` que continuam no servidor. Isso só funciona enquanto essas imagens existirem, por isso um rollback depois de um `docker image prune` falha nos health checks e sai com 3. Quando a própria execução que falhou foi um build com `LAB_BUILD_ON_VPS=1` sobre uma stack compilada no servidor, ela acabou de recompilar essas imagens, e o script não finge um rollback: sai com 3.

Um build com `LAB_BUILD_ON_VPS=1` que falha ou é interrompido no meio também deixa um rastro para as execuções seguintes. O build reetiqueta as imagens `lab/*:local` um serviço por vez, e um build parado com Ctrl-C pode continuar rodando no servidor depois que a trava é solta, por isso o script grava `/srv/lab/local-images.rebuilt` antes de o build começar. Se o build parar, o script devolve o compose, o Caddyfile e o smoke da stack do ar, e os contêineres dela continuam com as imagens com que subiram, mas ele não marca essa stack como provada de novo e sai com o código do próprio build. A partir daí, todo rollback para uma stack compilada no servidor se recusa: o automático sai com 3 sem anunciar nada, o `LAB_RESTORE_KEPT=1` sai com 1 sem mudar nada e a devolução de um `LAB_ROLLBACK=1` sai com 3. A marca só some quando um deploy com `LAB_BUILD_ON_VPS=1` passa nos health checks e no smoke, já que só então as imagens locais batem com uma stack provada.

Ele sai com 3 quando não existe release anterior nenhuma (nada rodou antes do primeiro deploy), quando a anterior não pôde ser devolvida ou quando ela voltou mas falhou nos health checks ou no smoke. A mensagem diz qual dos casos aconteceu.

O console volta por `rsync --delete` dentro do mesmo diretório, porque o edge monta `/srv/lab/web` por bind mount e um diretório recriado deixaria o contêiner servindo o antigo. O rollback não desfaz mudança de schema, por isso, enquanto não houver migrações versionadas, uma release que altera o schema não pode contar com ele.

A cópia em `running` só é apagada quando a release do ar volta a estar provada, ou quando a cópia não tem release nenhuma para onde voltar. Qualquer outro desfecho a mantém: um exit 3, uma devolução que falhou, uma execução cortada antes de terminar. Nesses casos o script imprime `KEPT:` com o commit que ficou guardado. Ctrl-C, SIGTERM e SIGHUP encerram o script com 128 mais o número do sinal e passam pela mesma limpeza, então um deploy interrompido durante a espera dos health checks ainda volta a release anterior. Um segundo Ctrl-C durante esse rollback mata o comando ssh em andamento e deixa o rollback pela metade, por isso o script sai com 3 e guarda a cópia em `running` para o `LAB_RESTORE_KEPT=1`. Quando a própria promoção não alcança o servidor depois de um smoke que passou, a release nova continua no ar sem a marca de provada e o script avisa; se a `running` ainda estiver no servidor depois disso, apague-a à mão em vez de rodar o `LAB_RESTORE_KEPT=1`, que poria a release mais antiga de volta por cima da boa. O próximo deploy ou `LAB_ROLLBACK=1` só apaga uma `running` que sobrou quando a release do ar está provada ou é a mesma release, arquivo por arquivo. Caso contrário, ele se recusa e sai com 1 sem mudar nada, e o `LAB_RESTORE_KEPT=1 scripts/deploy-vps.sh` devolve a release guardada, sobe a stack, roda o smoke guardado com ela, marca-a como provada e apaga a cópia. Se a release guardada falhar nas conferências, o script sai com 3 e continua guardando. Quando você tiver certeza de que ninguém precisa dela, a mensagem de recusa traz o `rm -rf` que a remove.

Para voltar sob demanda, rode `LAB_ROLLBACK=1 scripts/deploy-vps.sh`. Ele pega a mesma trava, guarda a release do ar em `running`, restaura os digests e os arquivos de `prev`, sobe a stack e roda o smoke guardado junto com eles. Se a cópia da release do ar falhar, ele sai com 1 antes de tocar em qualquer coisa. Se o alvo não passar, ou se a execução for interrompida antes disso, o script devolve a release que estava no ar, roda o smoke dela e sai com 2; se nem ela voltar, sai com 3 e deixa a cópia em `running`. Um rollback, automático ou sob demanda, não mexe no alvo. Depois de um rollback automático, então, um `LAB_ROLLBACK=1` volta à release anterior à que ficou no ar. Depois de um `LAB_ROLLBACK=1`, o `prev` e o ar são a mesma release, e um segundo `LAB_ROLLBACK=1` se recusa e sai com 1 sem tocar em nada, porque não mudaria coisa alguma. Ele também sai com 1 quando ainda não existe alvo, o que dura até uma release fixada por digest e provada ser substituída por outra que também passa. Para ir a qualquer outra release, faça o deploy dela com `LAB_RELEASE=<commit>`. Só existe um nível de volta: o `prev` guarda uma release, não o histórico. A promoção troca o diretório inteiro de uma vez (o alvo antigo vai para `prev.old` e a cópia nova toma o lugar dele), e se ela for interrompida no meio, o próximo deploy ou rollback devolve o alvo antigo antes de qualquer outra coisa.

Cada deploy, rollback e deploy da documentação acrescenta uma linha em `/srv/lab/releases.log`, que só cresce: a hora em UTC, o commit, o resultado (`ok`, `failed-<passo>`, `rolled-back`, `rollback-failed`, `manual-rollback`, `manual-rollback-failed`, `manual-rollback-interrupted`, `manual-rollback-undone`, `kept-restored`, `kept-restore-failed`, `docs-ok`, `docs-rolled-back` ou `docs-rollback-failed`), o resultado do smoke e os digests que ficaram no ar. O `scripts/deploy-docs-vps.sh` usa a mesma trava, o mesmo registro e o mesmo reinício do edge, mas mantém o rollback próprio, com backup do Caddyfile, do compose e do `images.env` em `/srv/lab/backups`. Quando esse rollback não consegue devolver algum deles, ele avisa com `DOCS ROLLBACK INCOMPLETE` e sai com 3. Ele não mexe em `/srv/lab/prev`, por isso um `LAB_ROLLBACK=1` depois de um deploy da documentação desfaz também esse deploy: volta os digests antigos de `docs` e `study` e o Caddyfile antigo. Depois de um rollback assim, rode o `deploy-docs-vps.sh` de novo. Como o deploy da documentação tira `docs` e `study` do `images.env` e apaga a marca de provada, a release que ele deixa no ar não vira alvo no deploy seguinte. Um deploy da documentação que se desfaz sozinho também não devolve a marca de provada, então até uma release que ele traz de volta intacta espera um deploy antes de poder virar alvo.

### Ensaio de uma release quebrada

`LAB_REHEARSE_BROKEN=1 LAB_RELEASE=<commit no ar> scripts/deploy-vps.sh` ensaia o rollback sem levar código quebrado para o `main`. O script só aceita a release que já está no ar, ou seja, o `images.env` resolvido precisa ser idêntico ao do servidor, e assim nenhum schema muda. Depois de um deploy da documentação isso nunca acontece, e o script explica: faça primeiro o deploy de uma release por digest e ensaie depois. O ensaio guarda a release do ar em `running`, como qualquer deploy, e volta a partir dela. Ele sempre termina antes do ponto em que o alvo anda, então o `/srv/lab/prev` continua intacto e um `LAB_ROLLBACK=1` depois do ensaio ainda volta para a release anterior. A cópia em `running` é apagada no fim, a menos que o rollback do ensaio falhe e alguém precise dela. O script grava um override de compose que existe só durante o ensaio, `/srv/lab/rehearse-broken.yml`, e que faz o `transfers` escutar na porta 8081, onde ninguém chama. O health check pelo edge falha, o rollback sobe a mesma release sem o override, o smoke passa e o script sai com 2. Se o override não quebrar nada, o ensaio não provou coisa alguma: o script volta a release do mesmo jeito e sai com 1. `LAB_HEALTH_TRIES` (padrão de 90 tentativas, uma a cada 3 s) encurta a espera.

O ensaio prova que o script percebe uma release quebrada e a traz de volta, mas ele devolve os mesmos digests, e por isso o Compose recria só o `transfers`. Um rollback de verdade recria cada serviço da aplicação cujo digest mudou, então o tempo dele precisa ser medido com um deploy real de A, depois de B e um rollback para A.

### O que está provado

`make deploy-test` roda `tests/Scripts/deploy-rollback.test.sh`, que também roda no job de checks do CI. O teste executa o `deploy-vps.sh` e o `deploy-docs-vps.sh` de verdade contra um servidor falso num diretório temporário: `ssh`, `docker`, `gh`, `npm`, `curl` e o smoke são trocados por versões locais, e os arquivos do servidor são reais. O `ssh` falso consegue derrubar a conexão num comando escolhido, e alguns cenários mandam sinais de verdade para o script. São 46 cenários, em seis grupos.

- O deploy e o rollback automático: a release saudável registrada e marcada como provada, sem alvo no primeiro deploy; a falha no health check e no smoke, com rollback, exit 2, o smoke da release anterior e nenhum alvo criado; o primeiro deploy sem anterior e a anterior também quebrada, os dois com exit 3; o pull que falha e devolve os arquivos, inclusive numa stack compilada no servidor; o primeiro deploy por digest que falha sobre uma stack compilada no servidor e volta para ela, enquanto um build no servidor que falha sobre uma dessas sai com 3 sem fingir um rollback; o build no servidor que falha ou é parado por Ctrl-C deixa a stack que ele substituía sem marca e registrada como recompilada, então o próximo deploy por digest que falha sai com 3 em vez de voltar para ela, até um build no servidor passar de novo; o `git worktree prune` que falha não esconde o código de saída do rollback; a promoção que não alcança o servidor avisa para não devolver a release mais antiga; o deploy interrompido por SIGTERM durante a espera dos health checks, que volta a anterior; a mensagem de recuperação contada desde a troca do `images.env`; o rollback que usa o `smoke-public.sh` da release anterior; e a release saudável que sai com 0 mesmo quando a linha do registro não pode ser escrita.
- Quando o alvo anda e quando não anda: deploy A e deploy B deixam A como alvo; um deploy que falha antes da troca mantém A como alvo e devolve o smoke de B, de modo que o próximo deploy bem-sucedido promove B com o smoke certo; um `LAB_ROLLBACK=1` logo depois de um pull que falhou ainda leva a A; um rollback automático de C mantém A, então o `LAB_ROLLBACK=1` seguinte leva a A e o segundo se recusa; uma primeira release quebrada nunca vira alvo; refazer o deploy da release do ar mantém o alvo; uma stack compilada no servidor e uma release mexida por um deploy da documentação nunca viram alvo, nem quando um rollback automático volta a ela e a marca como provada; e uma promoção interrompida devolve o alvo antigo.
- A devolução que falha e a execução que para: o deploy cuja devolução falha sai com 3, não toca no console de B e deixa B sem marca, o deploy seguinte se recusa, o `LAB_RESTORE_KEPT=1` traz B de volta e só então B vira alvo com o compose e o smoke dele; a release guardada depois de um rollback que não conseguiu devolvê-la sobrevive a um `LAB_ROLLBACK=1`; o `LAB_RESTORE_KEPT=1` se recusa quando não há nada guardado, recusa uma stack compilada no servidor guardada depois que as imagens dela foram recompiladas e mantém guardada uma release que falha nas conferências; e uma cópia que sobrou nunca trava um deploy quando a release do ar é a mesma ou está provada.
- O rollback sob demanda: volta à release anterior sem mover o alvo; recusa quando não há alvo, depois de um rollback automático da segunda release e na segunda vez seguida; sai com 1 sem mudar nada quando a cópia da release do ar falha; devolve a release que estava no ar e sai com 2 quando o alvo não passa ou quando um Ctrl-C interrompe a execução; e quando nenhuma das duas passa, sai com 3, sem marcar nada como provado e com a cópia em `running` guardada.
- O ensaio: quebra e volta; com um override que não quebra nada, volta e sai com 1 sem criar alvo; recusa uma release que não é a do ar, e recusa depois de um deploy da documentação dizendo o motivo; e preserva o alvo, de modo que deploy A, deploy B, ensaio de B e `LAB_ROLLBACK=1` deixam A no ar.
- O deploy da documentação: o que falha tira a marca de provada, o que não consegue devolver o compose sai com 3 e essa release nunca vira alvo, o interrompido por SIGTERM volta o que tinha mudado, e o que não consegue escrever a linha do registro ainda sai com 0.

Isso prova a decisão e a ordem dos passos, não o servidor. Nem o rollback nem o `LAB_RESTORE_KEPT=1` rodaram contra a VPS ainda, e o tempo de recuperação de um rollback de verdade ainda precisa ser medido com uma execução real de A para B e de volta para A.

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
- Não há Kafka, checkout, Ledger nem observabilidade na VPS, ou seja, o que a demo mostra é a parte de contas e transferências com event sourcing.
- O proxy da VPS não tem Cloudflare na frente deste host (DNS direto). Se o proxy da Cloudflare for ligado, a regra de IP do cliente muda (veja `Cf-Connecting-Ip`).
- Não foi feito teste de carga nem de segurança ofensiva contra a URL pública.
