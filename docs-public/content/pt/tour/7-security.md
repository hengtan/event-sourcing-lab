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

Atrás do BFF, todo serviço nega por padrão. Uma rota que não declara política continua exigindo token, e as poucas rotas que respondem sem ele foram revisadas uma a uma. Algumas são públicas por natureza: os health checks, o contrato publicado, as chaves públicas de assinatura, a lista de bancos da tela de cadastro e, no Identity, o cadastro, a confirmação, o login, a renovação e a recuperação de senha. As outras conferem uma credencial própria no lugar do token: os webhooks assinados, as rotas de operador com a chave de admin, o endpoint das ferramentas de agente com o token de agente e as rotas de sessão e de repasse do BFF, que resolvem o cookie e repassam o token. Fora de produção, uma caixa de saída de e-mail falsa entra na lista. Um teste lê a tabela de rotas de cada serviço construído sobre as bibliotecas comuns de web e de autenticação e quebra o build quando uma rota não está protegida nem aparece nessa lista revisada. Um serviço que sobe sem autenticação configurada recusa toda rota protegida com 401 em vez de rodar aberto, e só um host que sobe de fato em Development, ou um host de teste que peça isso, fica sem a exigência. Um valor de configuração que apenas diz Development não conta.

Se o armazenamento de sessões cair, o BFF falha fechado com 503. O diagrama deixa o limite explícito: esse desenho impede o roubo de token, mas não impede um script de agir enquanto a página está aberta.
