# Changelog da API

Com esta página você sabe quando um contrato publicado em `contracts/openapi/` mudou de um jeito que pode quebrar o seu cliente e o que fazer a respeito. Mudança aditiva, como endpoint novo, campo opcional novo no pedido ou campo novo na resposta, nunca aparece aqui, então um cliente que ignora campo desconhecido atualiza sem ler nada. O registro oficial das quebras fica na versão em inglês, [en/API-CHANGELOG.md](en/API-CHANGELOG.md), porque é esse arquivo que o portão do CI lê; esta página explica a regra.

## Como o portão decide

O workflow `api-contracts` (`.github/workflows/api-contracts.yml`) roda o `scripts/openapi-breaking.py` em todo pull request. Ele compara cada contrato com o mesmo arquivo no branch em que o pull request vai entrar e julga cada mudança pelo sentido em que o dado viaja:

| Onde | Quebra o cliente | Não quebra |
|---|---|---|
| Documento, caminho, operação | Contrato, caminho ou operação removidos, status de sucesso removido, `operationId` renomeado, autenticação exigida onde não era | Contrato, caminho ou operação novos; status de erro removido |
| Parâmetros e corpo do pedido (o que você envia) | Campo ou parâmetro removido, um novo obrigatório, um opcional que virou obrigatório, enum que perdeu valor ou passou a existir, `maxLength`, `minLength`, `maximum`, `minimum`, `maxItems`, `minItems` ou `pattern` mais apertados, `null` que deixou de valer, tipo ou formato trocados | Campo ou parâmetro opcional novo, enum que ganhou valor, limite mais folgado, `integer` alargado para `number`, `int32` alargado para `int64` |
| Corpo e cabeçalhos da resposta (o que você lê) | Campo ou cabeçalho removido, campo obrigatório que virou opcional, campo que agora pode vir `null`, enum que ganhou valor ou sumiu, tipo ou formato trocados | Campo novo, mesmo obrigatório, enum que perdeu valor |

Renomear um parâmetro de caminho (`/payments/{id}` para `/payments/{paymentId}`) não muda a operação, já que o formato na rede é o mesmo.

## Como publicar uma quebra de propósito

O portão fica vermelho até o pull request trazer as duas partes da exceção:

1. O rótulo `api-breaking-change`. Pôr ou tirar o rótulo roda de novo só essa checagem.
2. Uma entrada nova em [en/API-CHANGELOG.md](en/API-CHANGELOG.md) que cite cada contrato quebrado pelo nome do arquivo (`transfers`, `ledger`, `accounts`), com o que mudou, por quê e como o cliente migra.

Antes de remover, a regra é depreciar. Marque a operação com `deprecated: true` no contrato e registre no changelog a data a partir da qual ela pode sair, o sunset, com pelo menos 90 dias de antecedência. A remoção entra depois dessa data, com o rótulo e uma entrada própria. A saída do portão já diz se a operação removida foi depreciada antes. Os cabeçalhos de resposta `Deprecation` e `Sunset`, que avisariam o mesmo a um cliente em execução, ainda não existem nos serviços, por isso hoje o contrato e o changelog são o único aviso.

## O que o portão não cobre

- Ele compara os contratos commitados. Quem garante que eles batem com o que os serviços geram é o job `contracts-and-front` do `ci.yml`, então uma mudança de código sem `make openapi` cai lá, não aqui.
- Mudança de comportamento com o mesmo formato (um código de erro novo no `title`, uma regra de negócio diferente) não aparece no contrato e passa.
- Limites mais folgados na resposta e composições (`allOf`, `oneOf`, `anyOf`) com outro número de esquemas são tratados de forma conservadora: o primeiro passa, o segundo sempre conta como quebra.
- No push no `main` só rodam os testes do portão, porque ali não há rótulo para ler; a decisão vale no pull request.

## Como rodar local

`make api-breaking` compara a sua árvore com o merge base de `origin/main`, e `make api-breaking-test` roda os testes do portão, que montam um repositório descartável com um commit base e um commit de pull request para provar que remover campo e estreitar enum deixam o portão vermelho, que um campo opcional novo passa e que a exceção precisa do rótulo e da entrada.
