---
title: BFF
lead: O gateway do console, que guarda os tokens no servidor e entrega ao navegador só um cookie opaco.
sources:
  - docs/BFF.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Bff
---
## Fundamentos

O BFF roda na mesma origem do console. Depois do login, ele guarda cifrados os tokens de acesso e de renovação e define um único cookie `HttpOnly` e `SameSite=Strict`, que carrega apenas um id opaco. Em cada chamada que repassa, o BFF coloca o token bearer e nunca encaminha o cookie.

A sessão termina depois de 15 minutos sem atividade ou de 8 horas no total, o que acontecer primeiro.

## Guia de implementação

O `POST /bff/session` recebe o e-mail, a senha e, quando ativo, um código TOTP, e devolve só o perfil. O `DELETE /bff/session` revoga a sessão e é idempotente. Para falar com os serviços, chame `/api/<serviço>/<caminho>` com o cookie e o cabeçalho `X-Lab-Csrf: 1`.

@operations

## Eventos

O BFF não publica eventos de domínio, mas exporta as métricas `lab.bff.sessions`, `lab.bff.refresh`, `lab.bff.csrf_rejections`, `lab.bff.upstream.duration` e `lab.bff.upstream.failures`.

## Erros e solução de problemas

Uma requisição sem o cabeçalho CSRF ou vinda de uma origem desconhecida recebe 403 `csrf.rejected`. Se o armazenamento de sessões estiver fora do ar, a resposta é 503 `bff.session_store_unavailable` com `Retry-After`, já que o BFF não recorre à memória como plano B. O limite por chamador do próprio BFF conta uma vez só no Redis para todas as réplicas dele, e cada resposta que ele decidiu traz os cabeçalhos `RateLimit-Policy` e `RateLimit`. Qualquer outro erro vem do serviço por trás e chega ao console exatamente como o serviço escreveu, com o status e o documento de problema, mesmo quando o serviço não mandou corpo nenhum.

## Escopo e limites

O BFF impede o roubo de token, mas não impede que um script aja enquanto a página está aberta. Além disso, as sessões dependem de o Redis estar disponível.
