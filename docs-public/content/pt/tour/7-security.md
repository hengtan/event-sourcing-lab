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
O console conversa com um gateway na própria origem, o BFF, e é nele que o login acontece. Os tokens de acesso e de renovação ficam cifrados no servidor, enquanto o navegador recebe só um cookie `HttpOnly` e `SameSite=Strict` com um id opaco.

Toda requisição que altera estado precisa do cabeçalho `X-Lab-Csrf` e de um `Origin` permitido; sem isso, a resposta é 403. As sessões expiram depois de 15 minutos de inatividade ou de 8 horas no total.

Se o armazenamento de sessões cair, o BFF falha fechado com 503. O diagrama deixa o limite explícito: esse desenho impede o roubo de token, mas não impede um script de agir enquanto a página está aberta.
