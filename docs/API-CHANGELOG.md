# Changelog da API

Com esta página você sabe quando um contrato publicado em `contracts/openapi/` mudou de um jeito que pode quebrar o seu cliente e o que fazer a respeito. Mudança aditiva, como endpoint novo, campo opcional novo no pedido ou campo novo na resposta, nunca aparece aqui, então um cliente que ignora campo desconhecido atualiza sem ler nada. O registro oficial das quebras fica na versão em inglês, [en/API-CHANGELOG.md](en/API-CHANGELOG.md), porque é esse arquivo que o portão do CI lê; esta página explica a regra. A checagem do portão ainda não é obrigatória no `main`, então um check vermelho não impede o merge sozinho: o registro só fica completo enquanto ninguém fizer merge por cima dele.

## Como o portão decide

O workflow `api-contracts` (`.github/workflows/api-contracts.yml`) roda o `scripts/openapi-breaking.py` em todo pull request. Ele compara cada contrato com o mesmo arquivo no branch em que o pull request vai entrar e julga cada mudança pelo sentido em que o dado viaja:

| Onde | Quebra o cliente | Não quebra |
|---|---|---|
| Documento, caminho, operação | Contrato, caminho ou operação removidos, status de sucesso removido, `operationId` renomeado, autenticação exigida onde não era | Contrato, caminho ou operação novos; status de erro removido |
| Parâmetros e corpo do pedido (o que você envia) | Campo ou parâmetro removido, inclusive opcional, um novo obrigatório, um opcional que virou obrigatório, enum que perdeu valor ou passou a existir, tipo, esquema `items` de array ou esquema `additionalProperties` que apareceram onde antes valia qualquer coisa, `maxLength`, `minLength`, `maximum`, `minimum`, `maxItems`, `minItems` ou `pattern` mais apertados, `null` que deixou de valer, tipo ou formato trocados | Campo ou parâmetro opcional novo, enum que ganhou valor, limite mais folgado, `int32` alargado para `int64`, `integer` alargado para `number` quando o formato continua o mesmo |
| Corpo e cabeçalhos da resposta (o que você lê) | Campo ou cabeçalho removido, campo obrigatório que virou opcional, campo que agora pode vir `null`, enum que ganhou valor ou sumiu, esquema `items` ou `additionalProperties` removido, tipo ou formato trocados | Campo novo, mesmo obrigatório, enum que perdeu valor |

Renomear um parâmetro de caminho (`/payments/{id}` para `/payments/{paymentId}`) não muda a operação, já que o formato na rede é o mesmo.

Nos contratos gerados pelo .NET, `integer` sempre vem com `int32` ou `int64` e `number` com `double`, por isso alargar `integer` para `number` ali também troca o formato, e o portão acusa a quebra. Tirar um parâmetro de query opcional também conta como quebra, já que um cliente antigo continua mandando o parâmetro; é uma escolha conservadora de propósito.

## Como publicar uma quebra de propósito

A checagem fica vermelha até o pull request trazer as duas partes da exceção:

1. O rótulo `api-breaking-change`. Pôr ou tirar o rótulo roda de novo só essa checagem.
2. Uma entrada nova em [en/API-CHANGELOG.md](en/API-CHANGELOG.md) que cite cada contrato quebrado pelo nome do arquivo (`transfers`, `ledger`, `accounts`), com o que mudou, por quê e como o cliente migra.

Antes de remover, a regra é depreciar. Marque a operação com `deprecated: true` no contrato e registre no changelog a data a partir da qual ela pode sair, o sunset, com pelo menos 90 dias de antecedência. A remoção entra depois dessa data, com o rótulo e uma entrada própria. A saída do portão já diz se a operação removida foi depreciada antes. Os cabeçalhos de resposta `Deprecation` e `Sunset`, que avisariam o mesmo a um cliente em execução, ainda não existem nos serviços, por isso hoje o contrato e o changelog são o único aviso.

## O que o portão não cobre

- Ele compara os contratos commitados. Quem garante que eles batem com o que os serviços geram é o job `contracts-and-front` do `ci.yml`, então uma mudança de código sem `make openapi` cai lá, não aqui.
- Mudança de comportamento com o mesmo formato (um código de erro novo no `title`, uma regra de negócio diferente) não aparece no contrato e passa.
- Limites mais folgados na resposta e composições (`allOf`, `oneOf`, `anyOf`) com outro número de esquemas são tratados de forma conservadora: o primeiro passa, o segundo sempre conta como quebra.
- No push no `main` só rodam os testes do portão, porque ali não há rótulo para ler; a decisão vale no pull request.
- A checagem não é obrigatória: o ruleset do `main` exige pull request e as duas checagens agregadas, `ci-ok` e `docs-ok`, mas este portão roda num workflow próprio e não é uma delas, então o portão vermelho avisa e quem revisa decide. Torná-la obrigatória é uma configuração do repositório, não uma mudança de código, e ainda não foi ligada.
- Os requisitos de segurança são comparados pelo nome do esquema, então escopos OAuth mais apertados passariam. Hoje todo contrato usa token bearer, por isso nada depende de escopo ainda.
- O workflow roda a cópia do `scripts/openapi-breaking.py` que vem no pull request, ou seja, um pull request pode afrouxar o portão na mesma mudança. Revise um diff no script ou no workflow como uma mudança no próprio portão.
- A exceção aceita qualquer linha adicionada ao changelog que cite o contrato. O rótulo continua dependendo de uma pessoa, então ninguém satisfaz a checagem por acaso.

## Como rodar local

`make api-breaking` compara a sua árvore com o merge base de `origin/main`, e `make api-breaking-test` roda os testes do portão, que montam um repositório descartável com um commit base e um commit de pull request para provar que remover campo e estreitar enum deixam o portão vermelho, que um campo opcional novo passa e que a exceção precisa do rótulo e da entrada.

## Entradas

### Negado por padrão nos serviços do checkout

Contratos: `inventory`, `antifraud`, `invoices`, `notifications`, `payments`.

- O que mudou: seis operações que eram anônimas agora exigem token bearer, `GET /stock/{sku}`, `PUT /stock/{sku}`, `GET /flags/{orderId}`, `GET /invoices/{orderId}`, `GET /notifications/{orderId}` e `GET /payments/{orderId}`. O `PUT /stock/{sku}` também exige papel de staff, e um token de cliente recebe 403.
- Por quê: toda rota de um host construído sobre a pilha web compartilhada passa a ser negada, a menos que declare o contrário, e essas leituras e a escrita de estoque estavam abertas por omissão, não por decisão.
- Como um cliente migra: mande o mesmo `Authorization: Bearer` que os outros contratos já recebem. Pelo BFF nada muda para um cliente logado que lê esses recursos; só staff define estoque.
