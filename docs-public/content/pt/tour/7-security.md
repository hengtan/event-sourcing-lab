---
title: Segurança
short: Segurança
lead: O navegador nunca guarda um token, só um cookie opaco.
icon: shield
diagram: browser-cookie-session
sources:
  - docs/BFF.md
  - docs/AUTENTICACAO.md
  - docs/diagramas/fontes/browser-cookie-session.json
links:
  - BFF | area:bff
  - Decisão: BFF em vez de tokens no navegador | decision:bff
---
O console conversa com um gateway na própria origem, o BFF. O login acontece ali. Os tokens de acesso e de renovação ficam no servidor, cifrados, e o navegador recebe um cookie `HttpOnly` e `SameSite=Strict` com um id opaco.

Toda requisição que altera estado precisa do cabeçalho `X-Lab-Csrf` e de um `Origin` permitido, senão a resposta é 403. As sessões expiram com 15 minutos de inatividade ou 8 horas no total.

Se o armazenamento de sessões cair, o BFF falha fechado com 503. O limite está dito no diagrama: isto impede o roubo de token, não ações feitas por um script enquanto a página está aberta.
