---
title: Identidade
lead: Cadastro, confirmação de e-mail, senhas, segundo fator opcional e tokens de vida curta.
sources:
  - docs/AUTENTICACAO.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Identity
---
## Fundamentos

As senhas usam PBKDF2-SHA256 com 600 mil iterações e um sal por senha, com mínimo de 12 caracteres. Um segundo fator (TOTP) é opcional. Os tokens de acesso duram 5 minutos. Os tokens de renovação são opacos, rodam a cada uso, e só o SHA-256 deles é guardado.

Os serviços aceitam dois emissores ao mesmo tempo: o Keycloak e o próprio do lab. A claim de tenant é a mesma nos dois. A equipe lê só as configurações do próprio tenant; outro tenant responde 404, como um tenant que não existe.

## Guia de implementação

O cadastro responde 202 do mesmo jeito para um e-mail novo, um pendente e um já existente, então não revela quais contas existem. O link de confirmação leva o token no fragmento da URL, que o navegador nunca envia a um servidor. No console, o login passa pelo BFF, não direto por este serviço.

@operations

## Eventos

O Identity guarda registros de segurança em vez de publicar eventos de domínio: tokens de confirmação (com hash, de uso único e com prazo), famílias de tokens de renovação e uma lista de revogação.

## Erros e solução de problemas

E-mail ou senha errados respondem 401. O login é limitado a 10 tentativas por minuto por endereço, e os outros endpoints têm limites próprios, respondidos com 429 e `Retry-After`. Um token malformado cai no validador interno e recebe 401, nunca 500.

## Escopo e limites

Os testes do Keycloak precisam de um realm em execução e são ignorados sem ele. O realm e os usuários são de demonstração. Não há rotação de chaves, nem MFA no Keycloak, nem federação.
