# Demo pública em https://lab.mocktstudio.com

O console, o BFF e os serviços de contas rodam em uma VPS própria atrás de TLS de verdade. Este documento diz o que sobe, como subir, como zerar e o que a demo não prova.

![Console ao vivo, tema claro](imagens/live-console-light.png)
![Console ao vivo, tema escuro](imagens/live-console-dark.png)

## O que sobe

Uma stack Docker Compose em `/srv/lab` (projeto `lab`), com o que está em `deploy/vps/docker-compose.yml`:

| Serviço | Papel | Teto de memória |
|---|---|---|
| `docs` (Caddy) | site público de documentação (`docs-public`, HTML estático, inglês e português, referência da API em Scalar), imagem construída no servidor | 48 MB |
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

Os tetos somam cerca de 2,8 GB. O consumo medido logo depois do deploy e do smoke foi de cerca de 1 GB.

Não sobem: Kafka, Debezium, os seis serviços de checkout (pedidos, estoque, pagamentos, notas, notificações, antifraude), Ledger, FakeBank, AgentTools e observabilidade. A tela de pedidos, o estoque e a privacidade dependem do checkout, então o console público é compilado com `VITE_LAB_COMMERCE=off`, que tira esses itens do menu. A tela de operações (Ledger) só aparece para a equipe e não está disponível. Esses serviços continuam no repositório e na stack local.

## Duas edições da documentação

O repositório mantém duas edições, cada uma com seu papel:

- **Pública, em `/docs/`** (`docs-public`): site enxuto e estático, inglês primeiro e português a um clique (`/docs/en/` e `/docs/pt/`), com um tour de 9 passos, as decisões, a arquitetura e a referência da API (Scalar, com "Try it" na própria sessão do visitante). Construída por `docs-public/Dockerfile` e servida pelo container `docs`. É o que o GitHub Pages publica.
- **De estudo, em `/estudo/`** (`docs-site`, Docusaurus): o material denso, com guias, preparação e anotações. Sobe como o container `study`, construído por `docs-site/Dockerfile` com `DOCS_BASE_URL=/estudo/` e `DOCS_DIR=estudo`, e **só abre com login** (HTTP basic auth no `edge`). Nunca vai para o GitHub Pages e a edição pública nunca aponta para ela.

Pontos que importam:

- A senha da edição de estudo é gerada uma vez pelo `scripts/deploy-vps.sh` (ou `scripts/deploy-docs-vps.sh`) e fica **só** em `/srv/lab/.env`, nas variáveis `STUDY_BASIC_AUTH_USER`, `STUDY_BASIC_AUTH_PASSWORD` e `STUDY_BASIC_AUTH_HASH` (o hash bcrypt que o Caddy usa, entre aspas simples por causa dos `$`). Para ler: `ssh darktube 'grep ^STUDY_BASIC_AUTH_ /srv/lab/.env'`. O compose falha se o hash faltar (`${VAR:?}`), então o `/estudo/` nunca sobe aberto por engano.
- Cada edição traz a própria CSP (gerada no build, `csp.txt`). No `edge`, os ramos `/docs*` e `/estudo*` repassam a CSP da respectiva imagem; o console continua com a dele nos outros ramos. Os demais cabeçalhos de segurança vêm do `edge`, que remove os duplicados. O ramo `/estudo*` ainda manda `X-Robots-Tag: noindex` e `Cache-Control: private, no-store`.
- Os três não se atrapalham: os arquivos do console ficam em `/assets/*`, os do site público em `/docs/assets/*` e os da edição de estudo em `/estudo/assets/*`; as regras de cache e de compressão do console excluem `/docs` e `/estudo`. Um caminho desconhecido sob `/docs` responde 404 do site público, nunca o `index.html` do console.
- Os pedidos "Try it" do Scalar vão para `/api/<serviço>/...` na mesma origem, pelo BFF, com o cabeçalho `X-Lab-Csrf: 1` e a sessão que o visitante abre no painel de login do site. Nenhuma credencial vem preenchida e nenhuma é guardada.
- Se o Caddyfile do `edge` mudar, o deploy recarrega só o `lab-edge` (o arquivo é montado por bind e o container não o relê sozinho).
- `scripts/deploy-docs-vps.sh` publica **só** as duas edições: espera outro deploy terminar, registra os códigos HTTP de `mocktstudio.com`, `grana.mocktstudio.com` e `lab.mocktstudio.com` antes e depois (precisam ser iguais), guarda cópia do Caddyfile e do compose no servidor, valida o Caddyfile antes de recarregar e desfaz tudo se algo falhar. Não recompila os serviços .NET.
- Verificado por `scripts/smoke-public.sh` (site público em 200 em inglês e português, CSP estrita, CSP do console intacta, passo do tour, decisões, referência, OpenAPI mesclado, imagem de diagrama, `/estudo/` em 401 sem credenciais e nenhum link do site público para ela) e pelo Playwright em `docs-site` (`tests/e2e-public/lab.spec.mjs`, um arquivo por vez, com `docs-site/playwright.public.config.mjs`); o site público tem os próprios testes em `docs-public/tests` (guarda de conteúdo, paridade EN e PT, build determinístico, links, orçamento de bytes, axe nos dois temas, teclado).
- Manter as duas em dia: qualquer mudança de comportamento ou de arquitetura atualiza a edição de estudo (`docs/` em português e o espelho em inglês) **e** a página pública cujas fontes mudaram (`make docs-public-check` aponta qual; `make docs-public-ack` registra a revisão). Detalhes em `docs/DOCUMENTACAO-VISUAL.md`.
- `LAB_SKIP_WEB=1 scripts/deploy-vps.sh` pula a compilação e o envio do console.

## Rede e exposição

- O proxy da VPS (`proxy-caddy`) termina TLS (Let's Encrypt automático) e encaminha `lab.mocktstudio.com` ao container `lab-edge` pela rede `web`. O bloco no Caddyfile é adicionado pelo script, entre as marcas `# >>> lab` e `# <<< lab`, depois de um backup, e só é recarregado se `caddy validate` passar. Se falhar, o arquivo volta ao backup.
- Nenhuma porta é publicada no host além das 80 e 443 do proxy que já existia. Tudo o mais vive na rede `lab_internal` (`internal: true`, sem rota para fora, sub-rede fixa 10.77.77.0/24).
- Só o `edge` toca as duas redes. Pelo domínio público chegam apenas o console e as rotas `/bff/*` e `/api/*` do BFF. Kafka não existe aqui; EventStoreDB, Mongo, Postgres, Redis, Identity, Accounts, Transfers e Mailpit não têm caminho de fora.
- O IP do visitante segue de `proxy-caddy` ao `edge` (`X-Forwarded-For`), do `edge` ao BFF e do BFF ao Identity, para o limite por IP valer por pessoa. O BFF e o Identity só confiam nesse cabeçalho vindo de 10.77.77.0/24.

## Configuração de produção

- `ASPNETCORE_ENVIRONMENT=Production` em todos os serviços .NET. O provedor de e-mail `fake` e o `/dev/outbox` recusam subir em Production e não estão ligados (o endpoint responde 404 dentro da rede).
- `Bff:SecureCookies=true`: o cookie é `__Host-lab_session`, `HttpOnly`, `Secure`, `SameSite=Strict`, sem `Domain`.
- HSTS, CSP e demais cabeçalhos vêm do `deploy/vps/edge/Caddyfile` (os mesmos de `clients/web/deploy/Caddyfile`).
- Segredos: `AUTH_SIGNING_KEY`, `BFF_SESSION_KEY`, `ADMIN_API_KEY`, `POSTGRES_PASSWORD` e `DEMO_PASSWORD` são gerados no servidor na primeira execução e ficam em `/srv/lab/.env` (modo 600, dono do deploy). Nada disso vai para o git. Para ler a senha da demo: `ssh darktube "grep DEMO_PASSWORD /srv/lab/.env"`.
- Limites ligados e mais apertados que os do laptop: login 6 por minuto por IP, cadastro 2, global do Identity 120, global do BFF 600 e escrita 60 por minuto, concorrência de escrita 32, no máximo 200 transferências em voo (100 por tenant), 3 streams SSE por cliente, 3 e-mails por hora por endereço.

## E-mail e cadastro na demo

A entrega real de e-mail não foi provada, e a confirmação de conta exige abrir o link recebido. Por isso o cadastro aberto está **fechado** na demo: o `edge` responde 403 (`demo.registration_closed`) a qualquer rota `/api/identity/customers*`. A entrada é por usuários pré-cadastrados, criados pelo fluxo real (cadastro, leitura do token na caixa do Mailpit, confirmação, login) por `scripts/seed-demo.py`. A senha é o valor de `DEMO_PASSWORD` do servidor; quem publica a demo a divulga junto do endereço.

| Usuário | Tenant e moeda | O que tem |
|---|---|---|
| `ana@uk.demo.test` | uk, GBP | conta corrente e poupança |
| `diego@uk.demo.test` | uk, GBP | conta corrente e poupança (o outro usuário do mesmo tenant, para transferências entre pessoas) |
| `bruno@us.demo.test` | us, USD | conta corrente e poupança |
| `carla@br.demo.test` | br, BRL | conta corrente e poupança |
| `smoke@uk.demo.test` | uk, GBP | duas contas vazias, usadas só por `smoke-public`, que deposita e transfere nelas; não use para olhar a demo |

Cada um dos quatro primeiros recebe duas contas e 60 dias de histórico (`SEED_DAYS`, de 30 a 90), de 60 dias atrás até uma hora antes do deploy. A linha do tempo é calculada de trás para frente a partir do fim da janela: o último pagamento grande tem sempre de 8 a 12 dias de idade (nunca nas últimas 72 horas), então o gráfico não termina numa parede vertical. Cada pessoa tem uma renda própria: ana recebe salário mensal e freelances irregulares (GBP); diego recebe folha a cada 14 dias (GBP); bruno recebe folha a cada 14 dias (USD); carla recebe adiantamento e salário, mais Pix de conhecidos (BRL). Todos têm depósitos extras e reembolsos ocasionais, de modo que quase toda semana tem entrada. A corrente abre com uma transferência de outro banco (o saldo inicial) e o aluguel sai no dia do pagamento. Os gastos são variados: mercado, comer fora, transporte, contas fixas (luz, água, telefone e internet), assinaturas, compras maiores, saúde e saques, com comerciantes e pagadores da moeda de cada um. São entre 70 e 110 lançamentos por pessoa em 60 dias, com aporte para a poupança a cada ciclo de pagamento e rendimento na poupança. A "poupança" é só a segunda conta do cliente: o modelo não tem nome nem tipo de conta, e o console mostra as duas como conta corrente.

O gerador é determinístico (a mesma semente por pessoa) e ajusta o gasto flexível a cada ciclo de pagamento, para que o saldo da corrente fique entre 20% e 130% da renda mensal depois do décimo dia, termine entre 25% e 110% dela e o líquido da janela (sem contar transferências internas) fique entre 8% e 20% das entradas. Nas últimas 8 semanas inteiras há saída em todas, entrada em pelo menos 7 e, no mínimo, 2 semanas de déficit e 2 de superávit, e nenhuma entrada passa de 55% do total. Isso é provado sem rede por `python3 scripts/verify-seed-timeline.py` (ou `make seed-check`): ele monta a linha do tempo das quatro pessoas para 30, 60 e 90 dias em 400 datas de fim diferentes, imprime a tabela semanal (entradas, saídas, líquido, saldo mínimo e final) e falha se uma meta for violada; `--export DIR` grava um JSON por pessoa. Duas exceções por construção: com 30 dias a ana tem um único salário na janela, então o teto de 55% não se aplica a ela, e abaixo de 4 semanas inteiras não há alternância a medir. O verificador não toca Identity, Transfers nem a VPS, então não prova que o seed completo roda no servidor.

Transferências entre as próprias contas e entre ana e diego (mesmo tenant) entram no histórico como débito na origem e crédito no destino, com a data simulada. No fim, o saga roda em tempo real: corrente para poupança de cada um e ana com diego (concluídas), uma da poupança da ana maior que o saldo (termina em `Compensated` com "Insufficient funds", sem tirar dinheiro), e bruno para ana e ana para bruno entre tenants. O app não deixa cruzar tenant: o débito acontece, a conta destino "não foi encontrada" e o saga compensa devolvendo o valor, a demonstração de transferência falha com compensação. Não há transferência deixada em andamento: o saga conclui em milissegundos e não há como segurá-la no meio sem mexer no armazenamento, então isso não foi feito.

### O histórico é sintético, e como ele foi gravado

Os eventos de conta guardam a hora em que o serviço os gravou, então um seed comum produz tudo no mesmo instante e um gráfico de saldo vira um pico vertical. Os eventos não foram editados nem datados depois: o serviço Accounts aceita, durante o seed e só nele, um cabeçalho interno `X-Seed-Clock` com a hora simulada, e grava o evento com essa hora desde o início. O cabeçalho vale por pedido, em ordem não decrescente por conta, nunca no futuro.

O mecanismo está cercado (detalhes em `docs/SEGURANCA-WEB.md`):

- Desligado por padrão (`Seed:ClockEnabled=false`). Desligado, o cabeçalho é ignorado.
- Em Production exige também `Seed:DemoMode=true`, senão o serviço não sobe.
- Só liga durante o seed: o deploy recria `accounts-api` com o relógio ligado e na rede interna, semeia e recria o serviço com o relógio desligado. Depois confere, por um depósito de teste, que o cabeçalho passou a ser ignorado.
- O serviço recusa o cabeçalho vindo de um proxy (`X-Forwarded-For`), de um endereço fora das redes internas, no futuro ou que volte no tempo na mesma conta.
- O BFF só repassa cabeçalhos de uma lista fixa e o `edge` remove `X-Seed-Clock`; `scripts/smoke-public.sh` manda o cabeçalho de fora e confere que o evento sai com a hora real.
- Os créditos entre contas do histórico usam um token de serviço gerado dentro do container do seed com a chave de assinatura, que não sai do servidor.

Hora do evento, extrato, saldo em uma data (`balance-at`, a viagem no tempo) e o gráfico leem as mesmas datas dos eventos. Conferido pela URL pública para as oito contas: o saldo é igual à soma das linhas do extrato, o `balance-at` no meio do período é igual à soma das linhas até aquele instante e as linhas estão em ordem de tempo. Os ids das contas mudam a cada reseed (o `reset-vps.sh` apaga os volumes), então links e anotações com ids antigos deixam de valer. As transferências do saga e as compensações têm a data real do deploy, e o Transfers não conhece o relógio do seed.

Saldos da corrente e da poupança ao fim do histórico, antes das transferências ao vivo do saga (como a janela acompanha a data do deploy, o valor varia; faixa vista em 400 datas): ana 1.743 a 2.638 GBP e cerca de 606 GBP; diego 770 a 1.368 GBP e 605 a 875 GBP; bruno 1.485 a 2.638 USD e 1.178 a 1.508 USD; carla 2.980 a 4.583 BRL e cerca de 1.425 BRL. As transferências ao vivo movem 50 GBP, 75 USD ou 150 BRL da corrente para a poupança de cada um e alguns GBP entre ana e diego. Os saldos mudam conforme as pessoas usam a demo, até o próximo `reset-vps.sh`.

O seed é idempotente: se todos os usuários já têm contas, não faz nada; se encontra um usuário só com uma conta (seed interrompido), recusa e pede `reset-vps.sh`. Uma conta avulsa não pode ser apagada pelo fluxo real (o log de eventos só cresce), então a limpeza de lixo é o reset. Cada gravação do histórico precisa de referência única (o serviço trata referência repetida como duplicata), então o seed põe a data na referência.

O Mailpit fica só na rede interna, sem porta e sem rota pública. A interface dele não é exposta, nem atrás de senha.

## Subir e atualizar

```bash
scripts/deploy-vps.sh
```

Idempotente. Na ordem: confere a memória disponível (para se houver menos de 7 GB de folga e a stack ainda não existir), compila o console, sincroniza o código com `rsync`, gera os segredos que faltam, constrói as imagens uma por vez com `nice` e `ionice` (para não competir com os outros apps), sobe a stack, espera os health checks, semeia os usuários (uma vez), adiciona o bloco do proxy e roda `scripts/smoke-public.sh` contra o endereço público. Variáveis: `LAB_SSH` (padrão `darktube`), `LAB_HOST`, `LAB_DIR`.

## Zerar e remover

```bash
scripts/reset-vps.sh            # apaga os volumes do lab, semeia de novo
scripts/teardown-vps.sh --yes   # tira o bloco do proxy, a stack, as imagens e /srv/lab
```

Os dois só tocam no projeto `lab`, no bloco marcado do Caddyfile e em `/srv/lab`.

## Verificação

`scripts/smoke-public.sh` (variável `DEMO_PASSWORD`, `LAB_URL` opcional) confere por HTTPS: certificado válido, HSTS e CSP, redirecionamento 80 para 443, `/dev/outbox` fora do ar, cadastro fechado, login sem o cabeçalho CSRF recusado, login pelo BFF, cookie `__Host-` com `HttpOnly`/`Secure`/`SameSite=Strict`/sem `Domain`, corpo do login sem token, depósito, evento de saldo chegando pelo SSE sem buffer, transferência concluída, escrita sem CSRF recusada, logout e replay do cookie recusado.

O Playwright contra a URL pública: `cd clients/web && DEMO_PASSWORD=... npx playwright test -c playwright.public.config.ts --output=/tmp/pw-public`.

## Limites, ditos sem enfeite

- É um único nó, sem alta disponibilidade. Se a VPS cair, a demo cai. As outras aplicações da VPS dividem CPU e disco com ela.
- Os dados são de demonstração e podem ser apagados a qualquer momento (`reset-vps.sh`). Não há backup.
- Qualquer pessoa com a senha da demo entra como os três usuários e mexe nos mesmos saldos. Isso é de propósito, e os tetos acima limitam o estrago.
- A entrega de e-mail para provedores reais não foi exercitada; só o SMTP até o Mailpit.
- Sem Kafka, checkout, Ledger e observabilidade na VPS. O que a demo mostra é a parte de contas e transferências com event sourcing.
- O proxy da VPS não tem Cloudflare na frente deste host (DNS direto). Se o proxy da Cloudflare for ligado, a regra de IP do cliente muda (veja `Cf-Connecting-Ip`).
- Não foi feito teste de carga nem de segurança ofensiva contra a URL pública.
