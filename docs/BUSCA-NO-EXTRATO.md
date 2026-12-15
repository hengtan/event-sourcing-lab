# Busca no extrato

Com esta página você busca texto no extrato de uma conta, entende por que a busca mora no Postgres enquanto o extrato continua no Mongo e sabe quais índices sustentam a consulta. No fim estão os testes que provam cada parte e o que ainda ficou sem prova.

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
- `scripts/smoke-public.sh`: na demo pública, que liga a busca no mesmo Postgres das transferências, a busca acha um texto do extrato de uma conta demo e a busca vazia responde 400.
- `tests/Unit/Lab.Accounts.Tests/StatementSearchTests.cs`: escolha da configuração pelo locale, dobra de acento, limites de entrada, quando o fallback roda e o filtro de tenant dentro do serviço.
- `tests/Unit/Lab.Replay.Tests`: a projeção entra no replay do corpus, com o golden `accounts-statement-search.json`, que fixa as linhas indexadas e a configuração de cada tenant (inglês para `uk`, português para `br` e `default`). Os goldens das outras projeções não mudaram com a troca para `StatementLines.Of`.

## O que ainda não foi provado

- Latência e volume: só o plano foi conferido, com 40 mil linhas num nó. Não há medida de tempo de resposta nem de custo de escrita do índice.
- A busca roda na demo pública, no mesmo Postgres das transferências, mas não está ligada no Compose local nem no Kubernetes; ali ela só roda nos testes e onde alguém configurar `Search:ConnectionString`.
- A qualidade do ranking foi checada em poucos casos. O stemmer português tem limites conhecidos, por exemplo "aluguel" e "aluguéis" não viram o mesmo radical.
- A troca de locale de um tenant não reindexa sozinha; é preciso reconstruir a projeção.
- Os valores das linhas seguem o `decimal` do read model do extrato, como o próprio `AccountReadModel`, e não o `Money` em unidade menor.
