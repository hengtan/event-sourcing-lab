---
title: Referência da API
lead: Os contratos dos 11 serviços, gerados a partir do código, junto com os exemplos que aparecem nestas páginas.
sources:
  - contracts/openapi
  - contracts/errors/catalog.json
  - docs-site/openapi-examples
  - docs-site/content/manifest.json
---
Escolha um serviço na barra abaixo para ver cada operação com seus parâmetros, suas respostas e os códigos de erro que ela pode devolver. Todo erro, inclusive os que o próprio framework responde, como token ausente ou rota inexistente, volta em `application/problem+json` com um código estável no `title`, e o `contracts/errors/catalog.json` do repositório lista todos esses códigos, gerado a partir do código e conferido a cada push. A única exceção é a requisição malformada demais para ser lida, como um cabeçalho com caractere de controle, que o servidor web recusa com um 400 sem corpo antes de qualquer código do serviço rodar. As requisições feitas daqui passam pelo gateway e usam o seu cookie de sessão, e não um token bearer. Os nomes de operações e de campos, assim como os rótulos da referência, ficam em inglês.
