# Analytics do tenant

Com esta página você entende como o administrador de um banco parceiro vê, por semana e por tipo de movimentação, quantas operações o banco teve e quanto elas somaram, sempre ao lado da mesma semana do ano anterior. Ela também explica o raciocínio de desenho de sistema por trás disso: por que os números saem de um read model próprio em vez de uma consulta no banco transacional, quanto custa o atraso e a reconstrução, e em que ponto valeria trocar isso por um data warehouse. No fim estão os testes que provam cada parte e o que ainda ficou sem prova.

Versão em inglês: [en/TENANT-ANALYTICS.md](en/TENANT-ANALYTICS.md).

## Como consultar

```http
GET /tenant-admin/analytics?from=2026-01-05&to=2026-03-29&currency=BRL
Authorization: Bearer <token com papel admin e claim tenant>
```

`from` e `to` são datas e se estendem até a semana ISO em que caem (segunda a domingo, em UTC). Sem eles, a resposta traz as últimas 12 semanas até hoje, e o limite é de 53 semanas por consulta. `currency` assume a moeda do tenant no catálogo. Os erros são 400 com código estável: `analytics.invalid_currency`, `analytics.invalid_range` (início depois do fim) e `analytics.range_too_long`.

A resposta lista todas as semanas do intervalo e, em cada uma, todos os tipos de movimentação, inclusive os que ficaram em zero. Cada célula traz `count` e `totalMinor`, um inteiro em unidade menor da moeda (`exponent` diz quantas casas decimais ela tem), e os campos do ano anterior: `priorCount`, `priorTotalMinor`, `countDelta`, `totalDeltaMinor` e `totalChangeBasisPoints`. Há também `totals`, a soma do intervalo por tipo, e `lastMovementAt`, a movimentação mais nova que a projeção já contou para esse tenant nessa moeda.

## Quem pode ler

Só um administrador do próprio tenant, ou seja, um token com papel `admin` e claim `tenant`. A política `lab-tenant-admin` (`RequireTenantAdmin` em `Lab.Auth`) recusa com 403 o cliente, o operador, o token de serviço e também o admin de plataforma sem claim de tenant, porque um número agregado sem tenant definido não tem dono. O tenant da consulta vem exclusivamente do token: não existe parâmetro de tenant, e um `?tenant=` na URL é ignorado. Por isso um admin do tenant A nunca enxerga o tenant B, nem por engano na rota, já que a consulta SQL também filtra por `tenant_id`.

A rota fica em `/tenant-admin`, e não em `/admin`, por uma razão de modelo de autorização. No lab, `/admin/**` é a superfície do operador de plataforma, protegida pela chave `X-Admin-Key` e conferida pela auditoria de contratos (`scripts/audit-contracts.py`). Misturar uma rota de token por tenant nesse prefixo apagaria a fronteira entre a chave da plataforma e o papel de quem administra um banco.

## Os tipos de movimentação

A classificação sai dos eventos da conta, em `AnalyticsClassifier`:

| Tipo | Evento |
|---|---|
| `deposit` | `MoneyDeposited` ou `AccountShardCredited` sem contraparte e sem referência de transferência |
| `transfer-in` | depósito com referência terminada em `:credit` ou com contraparte, que é como a saga de transferência credita o destino |
| `transfer-reversal` | depósito com referência terminada em `:refund`, que é o estorno da saga quando o crédito no destino falha |
| `withdrawal` | `MoneyWithdrawn` |
| `card` | `CardPurchaseAuthorized` |
| `transfer-out` | `MoneyTransferred` |

A varredura de uma conta quente (`ShardSwept`) não entra, já que só move para o saldo principal um dinheiro que o crédito no shard já contou. Abertura de conta e ativação de conta quente também não são movimentação. Tarifas não aparecem porque o domínio de contas não tem evento de tarifa hoje; quando existir, vira um tipo novo nessa tabela. Os eventos do serviço de transferências não são lidos, porque o débito e o crédito que a saga causa já chegam como eventos da conta, e ler os dois lados contaria a mesma transferência duas vezes.

## O read model

Cada linha da tabela `analytics_weekly` é um tenant, uma moeda, uma semana ISO, um tipo e a projeção que escreveu, com a contagem, o total em `bigint` de unidade menor e a hora da movimentação mais nova. A moeda faz parte da chave primária, então nem a projeção nem a consulta têm como somar reais com libras. A conversão do valor do evento, que é decimal em unidade maior, usa `Money.FromMajor`, que é exata. Um valor com mais casas do que a moeda permite, que só aparece em eventos gravados antes de a conta passar a conferir os valores, fica fora da série, na contagem e no total, em vez de ser arredondado para dentro dela, e o checkpoint segue em frente para a projeção não travar.

Duas projeções escrevem nas mesmas tabelas. `AccountAnalyticsProjection` assina a categoria `account` e `ShardAnalyticsProjection` assina `accountshard`, de onde vêm os depósitos de uma conta quente. Cada uma tem o seu checkpoint e marca as próprias linhas com o nome dela, e a leitura soma as duas. Assim, reconstruir uma fonte apaga só o que ela escreveu, sem levar junto as linhas da outra.

Como cada evento soma 1 e um valor numa linha que já existe, reaplicar o mesmo evento contaria duas vezes. É por isso que o checkpoint anda na mesma transação do incremento, e é ele que decide. A transação primeiro tenta mover o checkpoint com `UPDATE ... WHERE position < @position`. Se nenhuma linha muda, o evento já foi contado, e a transação é desfeita sem tocar nos totais. Esse `UPDATE` também trava a linha do checkpoint, de modo que duas réplicas que por acaso entreguem o mesmo evento ao mesmo tempo ficam em fila, e só a primeira soma. A versão em memória (`InMemoryTenantAnalyticsStore`) segue a mesma regra e é a que o replay usa.

A projeção é ligada ao Postgres por `Analytics:ConnectionString`. Sem essa configuração, as mesmas linhas ficam em memória e são reconstruídas a partir do EventStoreDB toda vez que o serviço sobe, o que funciona, mas joga fora o trabalho a cada reinício. A consulta também funciona com o armazenamento em memória, diferente da busca no extrato, que precisa do Postgres para ordenar por relevância.

## A comparação com o ano anterior

O ano anterior é a mesma semana ISO, com o mesmo número, no ano ISO anterior. Essa escolha compara segunda com segunda e mantém o mesmo número de dias úteis, o que uma comparação por data de calendário não garante. Há porém um caso sem par: a semana 53 de um ano depois de um ano de 52 semanas, como 2026-W53. Nesse caso os campos do ano anterior vêm `null`, e o console escreve "sem semana comparável".

A diferença entre `null` e zero é proposital. Uma semana que existiu e não teve movimentação vem com zero, e uma semana que não existe vem com `null`, então ninguém confunde "nada aconteceu" com "não dá para comparar". `totalChangeBasisPoints` é a variação em pontos-base, truncada em direção a zero, e vem `null` quando o total anterior é zero, porque um percentual de nada não é um número. As contas usam `Int128` por dentro, e um resultado que não cabe em `long` também vira `null` em vez de um número estourado. No total do intervalo, o ano anterior soma só as semanas que têm par.

## Por que um read model separado, e não uma consulta no banco transacional

A pergunta "quanto cada banco movimentou por semana" é de BI, e ela tem um formato diferente do formato do dado transacional. O lado de escrita guarda eventos por conta, ordenados por revisão, otimizado para carregar um agregado e decidir uma operação. Responder ao painel a partir dali exigiria ler todos os streams de todas as contas do tenant, dobrar os eventos e agrupar por semana a cada clique. Mesmo num banco relacional, um `GROUP BY` sobre a tabela de lançamentos concorre pelos mesmos índices, pelo mesmo cache e pelos mesmos locks que o débito e o crédito usam, e o painel que alguém abre segunda de manhã passa a disputar recurso com o cliente tentando pagar uma conta.

Separar a leitura analítica é o que o CQRS oferece aqui. A projeção faz o trabalho uma vez por evento, no momento em que ele acontece, e grava já no formato da pergunta: uma linha por tenant, moeda, semana e tipo. A consulta passa a ler, no máximo, 53 semanas vezes seis tipos, duas vezes (este ano e o anterior), independentemente de quantas movimentações houve. Ela vira uma varredura curta no índice `(tenant_id, currency, week_start)`, sem tocar no caminho de escrita.

O preço tem duas partes, e as duas precisam ser ditas.

A primeira é o atraso. O número da tela é tão novo quanto o último evento que a projeção aplicou. Para um painel semanal, segundos de atraso não mudam nenhuma decisão, por isso a operação é PA/EL na tabela de consistência, mas o atraso precisa ficar visível, e é para isso que existe `lastMovementAt`. O console mostra a hora e avisa que o número vem de uma projeção. Se a projeção parar, o painel congela no último valor contado, e hoje nada alerta sobre isso: o atraso de projeção não tem meta nem alerta no lab.

A segunda é o custo de reconstrução. Mudar a classificação, por exemplo separar tarifas quando elas existirem, exige reconstruir a projeção a partir do evento zero (`POST /admin/projections/accounts-tenant-analytics/rebuild`). Isso é barato num lab e caro num banco com anos de eventos, porque o tempo cresce com o histórico inteiro e não com o tamanho do painel. Enquanto reconstrói, a tabela começa vazia e vai enchendo, e o painel mostra números parciais. Um caminho mais maduro é reconstruir numa tabela nova e trocar o nome quando ela alcançar o fim, ao estilo blue-green, que o lab ainda não faz.

## Quando trocar por um data warehouse

O read model serve enquanto as perguntas são poucas, conhecidas de antemão e cabem numa tabela pequena por tenant. Ele deixa de servir em três situações. A primeira é quando as perguntas passam a ser abertas: cortar por estabelecimento, por faixa de valor, por coorte de clientes, por hora do dia. Cada corte novo vira uma projeção nova e uma reconstrução, e aí um armazenamento colunar que aceita SQL arbitrário (BigQuery, Snowflake, Redshift, ClickHouse) responde melhor do que uma tabela por pergunta. A segunda é quando o dado precisa cruzar fontes, juntando contas, razão, checkout e dados de fora, o que pede um modelo dimensional (fatos e dimensões) num lugar só. A terceira é quando o volume e a retenção passam do que um Postgres operacional guarda com conforto, ou quando o time de dados precisa de reprocessamento histórico sem tocar na produção.

Nesse ponto, o mesmo fluxo de eventos continua sendo a fonte. O caminho natural é publicar os eventos de integração (que o lab já envia ao Kafka pelo outbox) num pipeline que grava em formato colunar e particionado por data, e deixar o warehouse fazer o que este read model faz, só que sem o desenho fixo. O read model pequeno pode continuar existindo para a tela do console, que precisa de latência baixa e de uma resposta estável, enquanto o warehouse atende à exploração.

## O console

A tela fica em `#/analytics` e aparece no menu, no grupo "Administração", só para quem tem papel `admin` e claim de tenant (`isTenantAdmin`). Qualquer outra pessoa que abra a rota vê um aviso e o console nem chama a API. O gráfico é de barras agrupadas por semana: a barra cheia é este ano e a barra vazada é o ano anterior, e a semana sem par não desenha a barra do ano anterior. O tipo de movimentação e a medida (valor ou quantidade) são escolhidos por botões segmentados. Abaixo do gráfico, uma tabela de verdade traz os mesmos números com a variação, para leitores de tela e para quem quer o valor exato. Cores e contrastes vêm dos tokens do console, então a tela segue o tema claro e o escuro, e os textos existem em pt-BR e inglês.

## Os testes

- `tests/Unit/Lab.Accounts.Tests/TenantAnalyticsTests.cs` confere a série contra um fixture somado à mão (dois tenants, duas moedas, um ano antes e todos os tipos), a matemática do ano anterior com semana sem movimentação, total anterior zero e semana 53 sem par, o arredondamento dos pontos-base, a separação de moedas e de tenants, a entrega repetida contada uma vez, a reconstrução de uma fonte sem apagar a outra e a validação dos parâmetros.
- `tests/Unit/Lab.Replay.Tests/ReplayTests.cs` passa o corpus gravado pelas duas projeções e compara com `golden/accounts-tenant-analytics.json`. O mesmo teste confere a contagem contra o diário e o total de entradas contra o diário mais os créditos dos shards. Outro teste reaplica todos os eventos e depois reconstrói do zero, e as linhas saem idênticas.
- `tests/Integration/Lab.Accounts.IntegrationTests/TenantAnalyticsTests.cs` roda contra um Postgres real, cada teste com o seu banco: totais em unidade menor pela rota, isolamento entre tenants, o tenant vindo só do token, 401 e 403 para cada papel que não é admin do tenant, os 400 com código, a reconstrução pela rota de administração dando a mesma série e o armazenamento Postgres contando uma posição repetida uma vez e separando moedas.
- `clients/web/src/features/analytics/analytics.test.tsx` confere a regra de quem é admin do tenant, a leitura de unidade menor com o expoente, a diferença entre `null` e zero, a troca de tipo e medida, o texto em pt-BR e inglês e o estado de erro.
- O smoke do cliente TypeScript chama a rota com um token de admin do tenant contra o stack de pé e confere que um cliente recebe 403.

## O que ainda não está provado

- Nada foi medido em latência, volume nem atraso de projeção. Não há meta nem alerta para o atraso.
- No Compose e na demo, `Analytics:ConnectionString` não está configurada, então a projeção roda em memória e é refeita a cada subida do serviço. O caminho no Postgres só é exercitado pelos testes de integração.
- A semana é calculada em UTC, e não no fuso do tenant. Uma movimentação de domingo à noite em São Paulo pode cair na semana seguinte.
- O valor em unidade menor viaja como número JSON, e o console o lê como `number` do JavaScript, que é exato só até 2^53. Isso não foi testado com totais perto desse limite.
- Não há tela de seleção de período nem de moeda no console: ele mostra as 12 semanas padrão na moeda do tenant.
- Não existe teste ponta a ponta no navegador para esta tela; a prova do console são os testes de unidade.
- Uma movimentação antiga deixada de fora por ter mais casas do que a moeda não aparece em lugar nenhum, então uma série que pulou uma parece igual a uma que não pulou.
