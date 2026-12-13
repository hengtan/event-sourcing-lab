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

As senhas têm no mínimo 12 caracteres e usam PBKDF2-SHA256 com 600 mil iterações e um sal por senha, e quem quiser pode ativar um segundo fator (TOTP). Os tokens de acesso duram 5 minutos. Já os tokens de renovação são opacos e trocam a cada uso, e o serviço guarda só o SHA-256 deles.

Os serviços aceitam dois emissores ao mesmo tempo, o Keycloak e o do próprio lab, e a claim de tenant é a mesma nos dois. A equipe só lê as configurações do próprio tenant: pedir as de outro devolve 404, como se o tenant não existisse.

## Guia de implementação

O cadastro responde 202 do mesmo jeito para um e-mail novo, pendente ou já existente, por isso não revela quais contas existem. O link de confirmação leva o token no fragmento da URL, que o navegador nunca envia a um servidor. No console, o login passa pelo BFF e não chega direto a este serviço.

@operations

## Eventos

Em vez de publicar eventos de domínio, o Identity guarda registros de segurança: tokens de confirmação (com hash, de uso único e com prazo), famílias de tokens de renovação e uma lista de revogação.

## Erros e solução de problemas

E-mail ou senha errados devolvem 401. O login aceita até 10 tentativas por minuto por endereço, e os outros endpoints têm limites próprios; quem passa do limite recebe 429 com `Retry-After`. Um token malformado cai no validador interno e recebe 401, nunca 500.

## Escopo e limites

Os testes do Keycloak precisam de um realm em execução e são ignorados quando ele não está de pé. O realm e os usuários são só de demonstração, e não há rotação de chaves, MFA no Keycloak nem federação.
