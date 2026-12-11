# Como isto é testado

Cada promessa deste portal tem um teste que falha quando ela deixa de ser verdade. Os comandos rodam dentro de `docs-site/`.

| O que se promete | Como se prova | Comando |
|---|---|---|
| O contrato descreve os serviços reais | Schemathesis gera casos a partir dos contratos e os envia aos serviços de verdade | `npm run test:contract` |
| Os exemplos da referência estão em dia | Cada exemplo de requisição e resposta é validado contra o esquema e executado contra os serviços | `npm run test:static` e `npm run test:examples` |
| Os trechos de código dos guias funcionam | Os blocos marcados com `test` (curl e cliente TypeScript) rodam contra a pilha de teste | `npm run test:snippets` |
| Nenhum link nem imagem está quebrado | O build falha em link quebrado e uma varredura do site pronto confere links, âncoras e imagens | `npm run build` e `npm run test:links` |
| Português e inglês têm o mesmo conteúdo | Falha se uma página, uma operação, um bloco de código ou um diagrama existe em uma língua e não na outra | `npm run test:static` |
| A interface é acessível e funciona | Playwright abre o portal, troca o idioma, roda o axe em claro e escuro e chama um serviço pelo Try it | `npm run test:e2e` |

## Contrato contra a implementação

O Schemathesis lê `contracts/openapi/<serviço>.json` e testa cada operação do serviço que está no ar, com um token de cliente (ou de operador, no razão). Os streams SSE ficam de fora, porque o Schemathesis não consome fluxo contínuo; quem os cobre é o smoke do cliente TypeScript.

O resultado é honesto, não limpo. Os desvios que ele achou estão em `docs-site/CONTRACT-FINDINGS.md`, e `tests/contract/known-findings.json` lista as classes conhecidas por serviço. O teste falha se aparecer uma classe nova e também se uma classe conhecida deixar de aparecer, para o arquivo nunca esconder uma correção.

## Exemplos executáveis

Os exemplos moram em `docs-site/openapi-examples/` e são mesclados aos contratos no build, sem editar os arquivos gerados. O teste cadastra, confirma pelo Mailpit, entra, renova o token, abre contas, deposita e transfere, e compara cada resposta real com o exemplo documentado. Um campo que some, aparece ou muda de tipo derruba o teste.

## Duas línguas de verdade

O português é a origem dos guias, copiados de `docs/` sem alteração. O inglês vive em `docs-site/translations/en/` e carrega o hash do original, e o build avisa quando o original mudou depois da tradução. As descrições da API ficam em `docs-site/openapi-i18n/` nas duas línguas, e um teste exige que toda operação e todo texto do contrato tenham versão nas duas.

## Limites do que é provado

- O Try it do portal é testado contra os serviços locais por um proxy de mesma origem. Contra a demo pública ele depende de o BFF repassar as chamadas, o que não é testado aqui.
- O rótulo da interface do Scalar (botões, títulos de seção) está em inglês nas duas línguas.
- Links para sites externos não são seguidos; só os links para arquivos deste repositório são conferidos.
