---
title: BFF
lead: O gateway do console. Guarda os tokens no servidor e dá ao navegador um cookie opaco.
sources:
  - docs/BFF.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Bff
---
## Fundamentos

O BFF roda na mesma origem do console. Depois do login, guarda os tokens de acesso e de renovação cifrados e define um único cookie `HttpOnly` e `SameSite=Strict` que leva só um id opaco. Ele põe o token bearer em cada chamada que repassa e nunca repassa o cookie.

As sessões terminam depois de 15 minutos sem atividade ou de 8 horas no total, o que vier primeiro.

## Guia de implementação

`POST /bff/session` recebe o e-mail, a senha e, se ativo, um código TOTP, e responde só o perfil. `DELETE /bff/session` revoga a sessão e é idempotente. As chamadas aos serviços vão para `/api/<serviço>/<caminho>` com o cookie e o cabeçalho `X-Lab-Csrf: 1`.

@operations

## Eventos

O BFF exporta métricas: `lab.bff.sessions`, `lab.bff.refresh`, `lab.bff.csrf_rejections`, `lab.bff.upstream.duration` e `lab.bff.upstream.failures`.

## Erros e solução de problemas

Uma requisição sem o cabeçalho CSRF ou com origem estranha responde 403 `csrf.rejected`. Com o armazenamento de sessões fora do ar, a resposta é 503 `bff.session_store_unavailable` com `Retry-After`. O BFF não cai para a memória.

## Escopo e limites

O BFF impede o roubo de token. Não impede ações feitas por um script enquanto a página está aberta. As sessões dependem de o Redis estar disponível.
