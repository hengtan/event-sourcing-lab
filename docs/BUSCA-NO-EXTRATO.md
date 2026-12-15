# Busca no extrato

Com esta página você busca texto no extrato de uma conta, sugere estabelecimentos enquanto o cliente digita, entende por que a busca mora no Postgres enquanto o extrato continua no Mongo e sabe quais índices sustentam cada consulta. Ela também diz quando valeria levar a busca para um motor dedicado alimentado por CDC e quanto isso custaria. No fim estão os testes que provam cada parte e o que ainda ficou sem prova.

Versão em inglês: [en/STATEMENT-SEARCH.md](en/STATEMENT-SEARCH.md).

## Como buscar

```http
GET /accounts/{id}/statement/search?q=padaria&limit=20&offset=0
```

A resposta traz as linhas que casaram, da mais relevante para a menos e, no empate, da mais nova para a mais velha. Cada item tem o mesmo id estável do extrato e do diário (`{conta}:{revisão}`), o tipo, o valor sinalizado, a referência, o estabelecimento e um `rank`. O campo `match` diz como a busca achou o resultado: `fulltext` quando as palavras casaram, `fuzzy` quando só a busca por trigramas encontrou algo e `none` quando nada casou.

A paginação é por `limit` (de 1 a 50, 20 por padrão) e `offset` (de 0 a 1000). A ordem é total, já que a revisão desempata tudo, por isso as páginas não repetem nem pulam linhas enquanto a conta não recebe lançamentos novos. `nextOffset` vem nulo na última página. `q` precisa ter de 1 a 100 caracteres; fora disso, ou com `limit` e `offset` fora da faixa, a resposta é 400 com `search.invalid_query`, `search.invalid_limit` ou `search.invalid_offset`.

O isolamento segue a exportação de extrato: a conta de outro tenant e a de outro cliente respondem 404 `aggregate.not_found`, igual a uma conta que não existe, de modo que um id adivinhado não confirma nada. O dono e o tenant vêm do stream da conta (`IAccountLedger`), e a consulta SQL ainda filtra por `tenant_id` e `account_id`, então nem um erro na rota faria uma linha de outro tenant aparecer.

## Onde a busca mora

O extrato vive no Mongo, dentro do `AccountReadModel`, como um array de linhas por conta. Isso serve bem para mostrar o extrato inteiro, mas não para buscar texto com relevância, idioma e acento. Em vez de mover a fonte do extrato, o lab acrescenta uma projeção nova, `accounts-statement-search` (`StatementSearchProjection`), que assina os mesmos eventos da categoria `account` e grava uma linha por lançamento numa tabela do Postgres. O Mongo continua sendo a fonte do extrato; o Postgres guarda só um índice derivado.

As duas projeções usam a mesma função para transformar um evento em linha (`StatementLines.Of`), e por isso o extrato e a busca nunca discordam sobre o que uma linha diz. A chave da tabela é `(tenant_id, account_id, revision)`, e a inserção ignora a linha que já existe. Assim, reaplicar um evento ou reconstruir a projeção do zero pelo replay (`POST /admin/projections/accounts-statement-search/rebuild`) escreve as mesmas linhas, com a linha e o checkpoint gravados na mesma transação.

A projeção é ligada por `Search:ConnectionString`. Sem essa configuração, ela guarda as linhas em memória, o que mantém o replay testável, e a rota responde 503 `search.unavailable`, em vez de fingir que nada casou. O schema é criado no primeiro uso, sob um advisory lock, e de novo depois de uma tentativa que falhou.

## O documento de busca

A coluna `document` é um `tsvector` gerado pelo próprio Postgres a partir da linha:

```sql
document tsvector GENERATED ALWAYS AS (
    setweight(to_tsvector(config, coalesce(merchant, '')), 'A') ||
    setweight(to_tsvector(config, coalesce(reference, '')), 'B')) STORED
```

O estabelecimento recebe peso A e a referência, peso B. Com os pesos padrão do `ts_rank_cd`, a mesma palavra no estabelecimento vale mais que na descrição, e é isso que põe "Padaria Estrela" acima de "reembolso da padaria" numa busca por "padaria". As transferências guardam a conta de destino como contraparte, mas ela é um id e não um nome, então hoje só o estabelecimento ocupa o peso A.

## Idioma por tenant

Cada linha guarda a configuração de busca textual com que foi indexada, e a escolha sai do locale do tenant no `TenantCatalog`, no momento em que a conta abre:

| Locale do tenant | Configuração | O que faz |
|---|---|---|
| `pt-*` | `lab_portuguese` | Tira acento com `unaccent` e reduz ao radical com o stemmer português |
| `en-*` | `lab_english` | Tira acento e reduz ao radical com o stemmer inglês |
| qualquer outro | `lab_simple` | Só tira acento e ignora maiúsculas, já que um stemmer do idioma errado atrapalha mais do que ajuda |

As três configurações são cópias das nativas do Postgres com o dicionário `unaccent` antes do stemmer. Assim, `farmacias` acha "farmácia", `cafe sao joao` acha "Café São João" e, num tenant inglês, `run shoe` acha "running shoes". O catálogo sempre resolve um locale, porque o baseline da plataforma é `pt-BR`; um tenant que o catálogo não conhece cai nesse baseline, e sem o catálogo ligado (o caso do replay em memória) vale o mesmo `pt-BR`.

A busca usa a configuração gravada para a conta, não a do catálogo no momento da consulta. Por isso, se o locale de um tenant mudar, as contas antigas continuam indexadas no idioma antigo até a projeção ser reconstruída.

## Por que um GIN composto

O índice principal é um GIN sobre `(tenant_id, account_id, document)`, com a extensão `btree_gin` para as duas colunas escalares:

```sql
CREATE INDEX ix_statement_search_document ON statement_search_lines USING gin (tenant_id, account_id, document);
```

Um GIN de várias colunas não depende da ordem das colunas, e o Postgres combina as três condições num único bitmap: o filtro de tenant, o de conta e o casamento do texto. A alternativa de um índice parcial por tenant (`WHERE tenant_id = 'br'`) exigiria um DDL novo a cada tenant que entra, o que não escala com o catálogo. Já um GIN só sobre `document` acharia a palavra em todos os tenants e só depois filtraria, ou seja, o custo cresceria com o volume da plataforma inteira em vez do volume da conta.

O plano depende do tamanho da conta, e isso foi conferido no Postgres 16 local. Numa conta pequena, o planejador prefere a chave primária, um btree que já começa por `(tenant_id, account_id)` e devolve poucas linhas para filtrar, o que é a escolha barata. Numa conta grande, com 20 mil linhas no meio de 40 mil, ele usa `ix_statement_search_document` com as três condições no `Index Cond`, e o teste trava esse caso.

## Tolerância a erro de digitação

Quando as palavras não casam com linha nenhuma, a busca tenta de novo por trigramas (`pg_trgm`) sobre uma coluna `fuzzy`, que junta estabelecimento e referência em minúsculas e sem acento. O índice é outro GIN composto, `(tenant_id, account_id, fuzzy gin_trgm_ops)`, e a consulta usa o operador `<%` com `pg_trgm.word_similarity_threshold` em 0,4, aplicado só naquela transação. O padrão de 0,6 deixava "padria" de fora de "Padaria Estrela" (similaridade 0,5).

O fallback só roda quando a busca textual não acha nada em nenhuma página e a consulta tem pelo menos 3 caracteres. Desse modo, um acerto de verdade nunca se mistura com quase acertos, e o custo extra fica restrito à busca que já ia voltar vazia.

## Consistência

A busca é eventual, como o extrato sem `X-Min-Revision`: uma linha recém-gravada aparece quando a projeção a alcança. A rota não aceita `X-Min-Revision`, então quem precisa da própria escrita na hora lê o extrato com o cabeçalho ([CONSISTENCIA-POR-OPERACAO.md](CONSISTENCIA-POR-OPERACAO.md)).

## Autocomplete de estabelecimentos

Enquanto o cliente digita, o app pode pedir sugestões de estabelecimento já vistos naquela conta:

```http
GET /accounts/{id}/statement/merchants?prefix=pad&limit=8
```

A resposta traz no máximo `limit` estabelecimentos distintos (de 1 a 10, 8 por padrão), cada um com o nome como apareceu no lançamento mais recente, o número de lançamentos (`uses`), a data do último (`lastSeenAt`), um `score` e o `match`. O `match` vale `prefix` quando o nome, ou uma das palavras do nome, começa com o que foi digitado, e `fuzzy` quando só a semelhança por trigramas encontrou o estabelecimento. Acento e maiúsculas não contam dos dois lados, então `pao d` sugere "Pão de Açúcar" e `cic` sugere "Café Padre Cícero". `prefix` precisa ter de 1 a 50 caracteres; fora disso a resposta é 400 `search.invalid_prefix`, e um `limit` fora da faixa é 400 `search.invalid_limit`.

A ordem é sempre a mesma: primeiro quem começa com o prefixo, depois quem tem uma palavra que começa com ele, e dentro de cada grupo o estabelecimento mais usado vem antes. A tolerância a erro de digitação só entra a partir de 3 caracteres e só completa a lista depois dos acertos por prefixo, com `word_similarity` e o mesmo limiar de 0,4 da busca. Com isso `padria` ainda sugere "Padaria Estrela", mas `padr` mostra "Padre Ramos Livraria" na frente, porque esse é um acerto de verdade. Os curingas do `LIKE` que o cliente digita (`%`, `_` e a barra invertida) são escapados, então `50%` não acha "500 Bar" como prefixo.

As sugestões não varrem as linhas do extrato. A mesma projeção que indexa as linhas mantém a tabela `statement_search_merchants`, com uma linha por estabelecimento distinto de cada conta e chave `(tenant_id, account_id, merchant_key)`, em que `merchant_key` é o nome dobrado por `SearchText.Fold`. O contador só sobe quando a linha do extrato é nova de fato, já que o `INSERT` da linha que já existe não afeta nada e o contador fica na mesma transação. Por isso reaplicar um evento, ou reconstruir a projeção pelo replay, devolve os mesmos números. O isolamento segue a busca: a rota responde 404 `aggregate.not_found` para a conta de outro tenant ou de outro cliente, e o SQL filtra por `tenant_id` e `account_id`.

### Latência com limite

Cada consulta roda numa transação com `statement_timeout` igual ao orçamento configurado em `Search:SuggestTimeoutMilliseconds`, 200 ms por padrão. Quando o banco estoura esse tempo, o Postgres cancela a consulta (SQLSTATE `57014`) e a rota responde 503 `search.suggest_timeout`. Uma lista vazia diria "esse estabelecimento não existe", o que seria mentira, e o app consegue simplesmente ignorar a sugestão que falhou. O orçamento cobre o tempo da consulta no servidor, inclusive a espera por lock, mas não a fila do pool de conexões nem a rede.

O custo acompanha o número de estabelecimentos da conta, não o tamanho da plataforma. Com 50 mil estabelecimentos no banco, 5 mil deles numa conta só, o planejador do Postgres 16 local vai pela chave primária, que começa por `(tenant_id, account_id)`, e só filtra os estabelecimentos dessa conta, tanto na consulta por prefixo quanto na que usa trigramas. Um GIN de trigramas sobre `merchant_key` foi testado e o planejador não o escolheu nesse volume, por isso ele não existe: seria custo de escrita sem uso. Num `EXPLAIN ANALYZE` feito à mão nesse cenário, a consulta com trigramas levou cerca de 5 ms e a de prefixo cerca de 1 ms, mas esses números não estão travados em teste.

Num banco indexado antes de a tabela existir, as linhas e o checkpoint já estão lá, e por isso a projeção nunca voltaria a contar aqueles estabelecimentos. Para cobrir esse caso, o `EnsureAsync` preenche `statement_search_merchants` uma única vez, no momento em que cria a tabela: percorre as linhas de cada conta em ordem de revisão e aplica a mesma regra da projeção, o que dá as mesmas linhas que um replay do zero daria. Depois disso a tabela segue só a projeção, e um rebuild (`POST /admin/projections/accounts-statement-search/rebuild`) também a esvazia antes de refazer.

## Quando a busca sairia do Postgres

Hoje a busca e o autocomplete moram no mesmo Postgres que outras partes do lab usam, e isso é uma escolha deliberada: um banco a menos para operar, a mesma transação para linha e checkpoint e um índice que se reconstrói pelo replay. O lab levaria a busca para um motor dedicado, como OpenSearch, Elasticsearch, Typesense ou Meilisearch, quando um destes sinais aparecer, e nenhum deles foi medido aqui ainda:

- A busca precisar atravessar contas, por exemplo o atendimento procurando um estabelecimento em todas as contas de um tenant. Os índices atuais começam por `(tenant_id, account_id)` justamente porque a consulta é sempre de uma conta só.
- O produto pedir recursos que o full text do Postgres resolve mal, como sinônimos, distância de edição por campo, facetas e agregações sobre milhões de linhas ou ranking ajustado por comportamento.
- A escrita do índice começar a disputar o banco com o caminho do dinheiro. Cada lançamento atualiza um `tsvector` e dois GIN, e a demo pública usa o mesmo Postgres das transferências.
- A busca precisar de um SLO de latência próprio, que o lab não consegue dar enquanto ela divide CPU, memória e I/O com o resto.

Nesse cenário, o caminho natural é CDC: o Debezium lê `statement_search_lines` e `statement_search_merchants` pelo log do Postgres, publica no Kafka e um consumidor grava no motor. O teste automatizado do outbox com Debezium ([DUAL-WRITE.md](DUAL-WRITE.md)) mostra que esse trecho funciona com o conector que o lab já tem. Também daria para alimentar o motor direto por uma projeção nova a partir do EventStoreDB, sem CDC, o que tira um salto do caminho mas duplica a lógica de `StatementLines.Of` em outro lugar.

O custo é concreto e aparece em várias camadas:

- Operar mais um cluster com estado: backup, atualização de versão, memória dimensionada para o heap e o cache de índice, além de alertas próprios.
- Consistência mais fraca. O atraso passa a ser o da projeção, mais o do CDC, mais o intervalo de refresh do motor (cerca de 1 s por padrão no OpenSearch), e o `match` de uma busca feita logo após o lançamento pode não ver a linha.
- Retenção de WAL. Enquanto o conector está parado, o slot de replicação segura o WAL no Postgres. É por isso que a linha gravada com o Connect fora do ar chega quando ele volta, mas um conector esquecido enche o disco.
- Entrega *at least once*. O consumidor precisa gravar por id estável (`{tenant}:{conta}:{revisão}`) com upsert, e o contador `uses` deixaria de ser um incremento e passaria a ser recalculado ou guardado com a versão da linha.
- Isolamento reimplementado. O filtro de tenant teria que ir em toda consulta ao motor, ou cada tenant ganharia um índice próprio com roteamento, e o 404 de dono continuaria na API.
- Idioma reimplementado. Os analisadores do motor precisariam reproduzir `lab_portuguese`, `lab_english` e `lab_simple`, e o golden do replay deixaria de cobrir o que o motor indexa.
- Reconstrução mais cara. Um rebuild vira reindexar num índice novo e trocar um alias, em vez de um `TRUNCATE` seguido de replay.

Enquanto nenhum desses sinais for medido, o Postgres continua sendo a resposta mais barata para uma busca que é sempre dentro de uma conta.

## O que os testes provam

- `tests/Integration/Lab.Accounts.IntegrationTests/StatementSearchTests.cs`, contra um Postgres real, com um banco novo por teste:
  - o estabelecimento passa à frente da mesma palavra na referência;
  - português tira acento e junta plural e singular (`farmacias`, `pagamento`, `transferencia`, `cafe sao joao`);
  - inglês faz o mesmo com o idioma do tenant (`cafe`, `run shoe`, `grocery subscription`);
  - um erro de digitação cai em `fuzzy` só quando nenhuma palavra casa, e `none` quando nada casa;
  - outro tenant e outro cliente recebem 404, e a consulta no store com o tenant errado volta vazia;
  - três páginas de 10 cobrem 23 linhas uma única vez, na mesma ordem da página inteira, e as entradas fora da faixa dão 400;
  - reconstruir a projeção pelo replay devolve os mesmos resultados;
  - o `EXPLAIN` da consulta real, com 40 mil linhas e estatísticas atualizadas, usa `ix_statement_search_document` e não tem `Seq Scan`;
  - sem Postgres, a rota responde 503 `search.unavailable`.
- `tests/Integration/Lab.Accounts.IntegrationTests/MerchantAutocompleteTests.cs`, também contra um Postgres real com um banco novo por teste:
  - o prefixo vem antes da palavra do meio, sem acento e sem diferença de maiúsculas, com um estabelecimento por nome dobrado e a contagem de lançamentos;
  - um erro de digitação (`padria`, `mercdo`) ainda sugere o estabelecimento como `fuzzy`, enquanto um acerto por prefixo continua na frente e `50%` não casa "500 Bar" como prefixo;
  - outro tenant e outro cliente recebem 404, e a consulta no store com o tenant errado volta vazia;
  - prefixo vazio, longo demais e `limit` fora da faixa dão 400;
  - aplicar a mesma linha duas vezes e reconstruir a projeção pelo replay mantêm as mesmas contagens;
  - num banco indexado antes de a tabela de sugestões existir, criar a tabela a preenche a partir das linhas, com exatamente as linhas que a projeção tinha gravado, e rodar o schema de novo não muda nada;
  - com a tabela travada por outra transação, a consulta é cancelada no orçamento, o store informa o estouro em menos de 2 s e a rota responde 503 `search.suggest_timeout`, voltando a 200 quando o lock sai;
  - o `EXPLAIN` das duas consultas, com 50 mil estabelecimentos e estatísticas atualizadas, usa a chave primária com `tenant_id` e `account_id` no `Index Cond` e não tem `Seq Scan`.
- `scripts/smoke-public.sh`: na demo pública, que liga a busca no mesmo Postgres das transferências, a busca acha um texto do extrato de uma conta demo e a busca vazia responde 400.
- `tests/Unit/Lab.Accounts.Tests/StatementSearchTests.cs`: escolha da configuração pelo locale, dobra de acento, limites de entrada, quando o fallback roda e o filtro de tenant dentro do serviço.
- `tests/Unit/Lab.Accounts.Tests/MerchantAutocompleteTests.cs`: limites do autocomplete, dobra do prefixo, trigramas só a partir de 3 caracteres, o orçamento repassado ao store, o filtro de tenant dentro do serviço e o estouro virando 503, nunca lista vazia.
- `tests/Unit/Lab.Replay.Tests`: a projeção entra no replay do corpus, com o golden `accounts-statement-search.json`, que fixa as linhas indexadas e a configuração de cada tenant (inglês para `uk`, português para `br` e `default`). Os goldens das outras projeções não mudaram com a troca para `StatementLines.Of`.

## O que ainda não foi provado

- Latência e volume: só o plano foi conferido, com 40 mil linhas num nó para a busca e 50 mil estabelecimentos para o autocomplete. Não há medida de tempo de resposta travada em teste nem de custo de escrita dos índices; os 5 ms e 1 ms do autocomplete vieram de um `EXPLAIN ANALYZE` feito à mão.
- O preenchimento inicial da tabela de sugestões roda numa transação só, segurando o lock do schema, e junta os estabelecimentos em memória. Ele foi testado com poucas contas, e o tempo e a memória que gasta num banco com milhões de linhas não foram medidos.
- O orçamento do autocomplete limita o tempo da consulta no Postgres, mas não a espera por uma conexão do pool nem a rede, então a latência vista pelo cliente pode passar dele.
- A qualidade das sugestões foi checada em poucos nomes. O limiar de 0,4 pode sugerir estabelecimentos parecidos demais em contas com muitos nomes curtos, e isso não foi medido.
- Os sinais para sair do Postgres são critérios, não medições: o lab não tem carga, volume nem SLO que mostre em que ponto o motor dedicado se paga, e o caminho por CDC até um motor de busca não foi construído.
- A busca roda na demo pública, no mesmo Postgres das transferências, mas não está ligada no Compose local nem no Kubernetes; ali ela só roda nos testes e onde alguém configurar `Search:ConnectionString`.
- A qualidade do ranking foi checada em poucos casos. O stemmer português tem limites conhecidos, por exemplo "aluguel" e "aluguéis" não viram o mesmo radical.
- A troca de locale de um tenant não reindexa sozinha; é preciso reconstruir a projeção.
- Os valores das linhas seguem o `decimal` do read model do extrato, como o próprio `AccountReadModel`, e não o `Money` em unidade menor.
