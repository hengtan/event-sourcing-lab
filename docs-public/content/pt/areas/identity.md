---
title: Identidade
lead: Cadastro, confirmação de e-mail, senhas e sua redefinição, segundo fator opcional e tokens de vida curta.
sources:
  - docs/AUTENTICACAO.md
  - docs/SEGURANCA-IDENTIDADE.md
  - docs/en/MULTITENANCY.md
  - docs/LIMITES-E-DEGRADACAO.md
  - src/Services/Identity
  - docs/en/CONCURRENCY-AND-PARALLELISM.md
---
## Fundamentos

As senhas têm no mínimo 12 caracteres. Cada uma passa por HMAC-SHA256 com um pepper secreto e depois por Argon2id (64 MiB, 3 passes e 4 lanes por padrão), com um sal próprio, e o hash guarda a versão, os parâmetros e o id da chave do pepper. É isso que deixa uma conta com hash antigo, inclusive o PBKDF2-SHA256 de 600 mil iterações usado antes, que já atendia a recomendação do OWASP, passar para o formato atual no próximo login, e é assim que o pepper troca sem resetar ninguém. Quem quiser pode ativar um segundo fator (TOTP). Os tokens de acesso duram 5 minutos. Já os tokens de renovação são opacos e trocam a cada uso, e o serviço guarda só o SHA-256 deles.

Por padrão o token de acesso é assinado com HS256 e uma chave compartilhada. Com um anel de chaves ES256 configurado, o Identity assina com uma chave privada que só ele tem, publica as chaves públicas em `/.well-known/jwks.json`, e os outros serviços validam por esse JWKS, buscando de novo quando aparece um `kid` desconhecido. Assim, dá para publicar a próxima chave, trocar a que assina e aposentar a antiga sem derrubar sessão nenhuma.

Os serviços aceitam dois emissores ao mesmo tempo, o Keycloak e o do próprio lab, e a claim de tenant é a mesma nos dois. A equipe só lê as configurações do próprio tenant: pedir as de outro devolve 404, como se o tenant não existisse.

## Guia de implementação

O cadastro responde 202 do mesmo jeito para um e-mail novo, pendente ou já existente, por isso não revela quais contas existem. O link de confirmação leva o token no fragmento da URL, que o navegador nunca envia a um servidor. No console, o login passa pelo BFF e não chega direto a este serviço.

A redefinição de senha segue as mesmas regras. O pedido responde o mesmo 202 para qualquer endereço e manda um link de uso único que vale 30 minutos, com só o hash guardado. Gravar a senha nova revoga todos os tokens de renovação da conta e põe cada token de acesso ainda vivo na lista de revogação compartilhada, ou seja, todas as sessões abertas terminam, e o segundo fator continua ligado. Contas pendentes que nunca são confirmadas saem do banco depois de 7 dias por padrão, o que libera o e-mail para um cadastro novo.

@operations

## Eventos

Em vez de publicar eventos de domínio, o Identity guarda registros de segurança: tokens de confirmação e de redefinição de senha (com hash, de uso único e com prazo), famílias de tokens de renovação, os ids dos tokens de acesso que emitiu e uma lista de revogação.

## Erros e solução de problemas

E-mail ou senha errados devolvem 401. O login aceita até 10 tentativas por minuto por endereço, o pedido de redefinição até 3 por hora por e-mail, e os outros endpoints têm limites próprios; quem passa do limite recebe 429 com `Retry-After`. Com o limite compartilhado ligado, como no Compose e no compose da demo, os limites por endereço contam uma vez só no Redis para todas as réplicas do Identity, cada resposta traz os cabeçalhos `RateLimit-Policy` e `RateLimit` do draft da IETF com as chamadas que sobram e, com o Redis fora, cada réplica fica com a sua parte do limite. Um token malformado cai no validador interno e recebe 401, nunca 500. Como o Argon2id é trabalho de CPU e de memória, o Identity limita quantos hashes rodam ao mesmo tempo, com o limite calculado pelos núcleos e por um orçamento de memória e uma fila curta na frente. Quando uma rajada enche os dois, cadastro, login e confirmação de redefinição de senha respondem 503 `identity.hashing_saturated` com `Retry-After`; nada mudou, nenhuma tentativa errada foi contada e o link de redefinição continua valendo, então basta repetir.

## Escopo e limites

Os testes do Keycloak precisam de um realm em execução e são ignorados quando ele não está de pé. O realm e os usuários são só de demonstração, e não há rotação de chaves no Keycloak, MFA no Keycloak nem federação.

O ES256 vem desligado, e a rotação é feita à mão em três etapas, com as chaves privadas em variável de ambiente. Mesmo com ele ligado, o token de serviço continua HS256 com a chave compartilhada, o Ledger ainda aceita dela o token de operador com que as ferramentas de agente leem, e um validador que não alcança o JWKS segue aceitando as chaves que já tinha em cache, inclusive uma já aposentada.

Fora de Development, o Identity não sobe sem a chave atual do pepper nem com parâmetros de Argon2id abaixo do mínimo do OWASP. Enquanto uma conta com hash PBKDF2 não entra de novo, uma senha errada nela responde mais rápido que um e-mail desconhecido, ou seja, a proteção de tempo só cobre as contas já migradas, e quem nunca entra fica no PBKDF2. O pepper fica numa variável de ambiente, não num cofre, e tirar uma chave antiga da lista tranca quem ainda não migrou até a pessoa redefinir a senha. O console web ainda não tem a tela de redefinição, então por enquanto o link do e-mail é tratado pela API. O limite de hashes simultâneos vale por processo, então N réplicas permitem N vezes mais hashes ao mesmo tempo.
