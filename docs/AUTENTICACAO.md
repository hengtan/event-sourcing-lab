# Autenticação e autorização

> **Mapa dos documentos de autenticação e segurança** (leia nesta ordem)
>
> | Documento | Responde a | Em uma linha |
> |---|---|---|
> | [AUTENTICACAO.md](AUTENTICACAO.md) | O que o serviço Identity oferece | Endpoints, senha, bloqueio, TOTP, token, refresh token |
> | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | Como o back-end resiste a ataques | Logout, revogação, limite de taxa, refresh rotativo, confirmação de e-mail |
> | [BFF.md](BFF.md) | Onde o navegador guarda o token | Em lugar nenhum: cookie HttpOnly, tokens no servidor |
> | [SEGURANCA-WEB.md](SEGURANCA-WEB.md) | O que a auditoria do front achou | Achados do SPA, CSRF, CSP, o que foi provado e o que não |
> | [MULTITENANCY.md](MULTITENANCY.md) | Quem pode ver o quê entre bancos | Tenant no token, papéis, Keycloak |
>
> English summary: [en/AUTH-AND-SECURITY.md](en/AUTH-AND-SECURITY.md).


## O que existe

- **Serviço Identity** (porta 5088): `POST /customers` cadastra uma conta pendente e manda o e-mail de confirmação (responde 202 igual para e-mail novo, pendente e já existente; o id vem no login), `POST /customers/confirm` ativa a conta com o token do e-mail, `POST /customers/confirmation` reenvia o e-mail (202 igual para qualquer endereço), `POST /sessions` faz login e devolve um token de acesso de 5 minutos mais um refresh token de 8 horas, `POST /sessions/refresh` troca o refresh token por um par novo, `DELETE /sessions/current` encerra a sessão (revoga o token de acesso e, se o corpo trouxer o refresh token, a família dele), `GET /me` mostra o perfil, `POST /me/totp` e `POST /me/totp/confirm` ligam o segundo fator.
- **Senhas:** PBKDF2-SHA256 com 600 mil iterações e sal único por senha, comparação em tempo constante, mínimo de 12 caracteres. A senha nunca é guardada nem logada.
- **Bloqueio:** 5 senhas erradas bloqueiam a conta por 15 minutos, mesmo para a senha certa. Um e-mail que não existe e uma senha errada devolvem exatamente a mesma resposta, e o login de e-mail inexistente gasta o mesmo tempo de uma verificação de verdade.
- **Segundo fator (TOTP, RFC 6238):** 6 dígitos, janelas de 30 segundos, aceita um passo antes e um depois. Um código já usado não vale de novo. Os testes usam os vetores de referência do RFC e o smoke confirma um código calculado em Node e validado em .NET.
- **Token:** JWT assinado com HMAC-SHA256, com emissor, audiência e validade verificados, tolerância de 30 segundos de relógio e só o algoritmo esperado aceito. As claims são `sub` (o id do cliente) e `role`.
- **Duração:** o token de acesso dura `Auth:SessionMinutes` (padrão 5, aceita 1 a 1440; `AUTH_SESSION_MINUTES` no compose). O refresh token dura `Auth:RefreshHours` contados do login (padrão 8, aceita 1 a 720; `AUTH_REFRESH_HOURS`), e girar o token não prolonga esse prazo.
- **Refresh token:** opaco, 256 bits de um gerador criptográfico, em base64url. O servidor guarda só o SHA-256, junto da família (uma por login), do cliente, do tenant, da emissão, da expiração, de quando foi usado e do token que o substituiu. Cada troca em `POST /sessions/refresh` devolve token de acesso e refresh token novos e marca o antigo como usado em uma única operação atômica (no Mongo, `findOneAndUpdate`; em memória, troca por comparação), então duas trocas simultâneas com o mesmo token nunca vencem as duas. Apresentar um token já usado é reuso: a família inteira é apagada e a resposta é o mesmo 401 de um token inválido. Token desconhecido, expirado, reusado, de cliente bloqueado ou removido: sempre o mesmo 401 `identity.invalid_refresh_token`. Detalhes e limites em `docs/SEGURANCA-IDENTIDADE.md`.

![Login, access token de 5 minutos, refresh rotativo e sessão do BFF](imagens/diagramas/auth-session.pt.png)

*Figura: login, renovação com detecção de reuso, cookie do BFF e CSRF.*

## Confirmação de e-mail

Uma conta nasce **pendente** e só vira ativa quando o dono do endereço abre o link enviado por e-mail. Detalhes, garantias e limites em `docs/SEGURANCA-IDENTIDADE.md`, seção 5.

- **Token:** opaco, 256 bits de um gerador criptográfico, base64url. Só o SHA-256 é gravado (Mongo, coleção `email_confirmations`, com índice TTL), de uso único (troca atômica) e com prazo de `Auth:EmailConfirmationHours` (padrão 24, aceita 1 a 168; `AUTH_EMAIL_CONFIRMATION_HOURS` no compose). A comparação do hash recalculado com o guardado é em tempo constante.
- **Link:** `{Auth:ConsoleUrl}/#/confirm-email?token=...`. O token fica no fragmento da URL, que o navegador nunca envia a servidor nem a proxy; o console lê o fragmento, apaga da barra de endereço e chama `POST /customers/confirm`.
- **Resposta única:** token inválido, expirado ou já usado devolvem o mesmo `400 identity.invalid_confirmation_token`. O login de uma conta pendente devolve a mesma resposta de e-mail inexistente (`401 identity.invalid_credentials`), inclusive o bloqueio após 5 falhas.
- **Endereço que já tem conta:** o cadastro devolve o mesmo 202 e o dono recebe um e-mail "você já tem uma conta", sem link de ativação e sem mudar nada na conta.
- **Reenvio e limites:** `POST /customers/confirmation` (`RateLimit:Resend`, padrão 3 por 60 s por endereço IP; `RateLimit:Confirm`, padrão 10 por 60 s, para a confirmação) e um teto de `Auth:EmailMaxPerHour` e-mails por endereço por hora (padrão 5), contado para endereços que existem ou não.
- **Provedores de e-mail** (`Email:Provider`, obrigatório, sem valor padrão): `smtp` (`Email:Smtp:Host`, `Port`, `StartTls`, `User`, `Password`, `Email:From`; credenciais só por variável de ambiente) ou `fake`. O `fake` guarda as mensagens em memória, recusa subir em Production e só abre `GET /dev/outbox?to=` com `Email:DevOutbox=true` fora de Production. No compose o padrão é `smtp` para o Mailpit (`make up-bff` sobe; caixa de entrada em `http://localhost:8025`). Os scripts de seed, demo, carga e smoke leem o token na API do Mailpit (`MAILPIT_URL`).

![Confirmação de e-mail](imagens/diagramas/email-confirmation.pt.png)

*Figura: cadastro Pending, token de uso único e confirmação.*

## Como o navegador entra: o BFF

O console web não fala com o Identity nem guarda token. Ele chama `POST /bff/session` no BFF (porta 5094, mesma origem do console), que faz o login no Identity, guarda o token de acesso e o refresh token cifrados no servidor e devolve só o perfil mais um cookie `HttpOnly` com um id opaco. Nas chamadas seguintes (`/api/{serviço}/...`), o BFF põe o `Authorization: Bearer`, renova o token de acesso quando faltam menos de 30 segundos e repete uma vez a chamada que levou 401. Se o Identity recusa o refresh token, a sessão é apagada e o console recebe 401 `session.expired`. Os serviços continuam recebendo o mesmo JWT de antes; o que mudou é quem o guarda. Os clientes que não são navegador (smoke, scripts) seguem usando `/sessions` direto. Veja [BFF.md](BFF.md).

## Quem pode o quê

| Rota | Exige |
|---|---|
| `/accounts/**` | token de cliente, e a conta tem de ser dele |
| `POST /transfers` | token, e a conta de origem tem de ser dele |
| `GET /transfers/{id}` | token |
| `POST /orders`, `GET /orders/{id}`, `DELETE /customers/{id}/personal-data` | token, e o cliente do pedido tem de ser o do token |
| `/admin/**` | `X-Admin-Key` |
| `/health`, `/openapi/v1.json`, cadastro e login | nada |

A titularidade de uma conta vem do próprio agregado (`HolderId`), então não existe uma tabela de permissões para manter em sincronia. Abrir uma conta para outro titular é 403.

O saga de transferência fala com o Accounts com um token de curta duração (5 minutos) com papel `service`, nunca com a identidade do cliente. O Transfers confere a titularidade da origem chamando o Accounts com o token do próprio cliente antes de iniciar o saga.

## Configuração

`AUTH_SIGNING_KEY` no `.env`, com no mínimo 32 bytes (`openssl rand -base64 48`). O compose recusa subir sem ela, e o Identity também recusa. Sem a chave, um serviço roda sem enforcement, o que só serve para testes e uma execução local avulsa.

## Limites conhecidos

- A chave é simétrica e compartilhada: quem valida também poderia assinar. O próximo passo é ES256 com um endpoint JWKS.
- Há revogação por token de acesso (logout) e por família de refresh token, com alcance da lista de revogação limitado a quem a compartilha. O logout só com o bearer não encontra a família do refresh token: ela vive até `Auth:RefreshHours` ou até alguém apresentar o token. Veja `docs/SEGURANCA-IDENTIDADE.md`.
- Além do bloqueio por conta há limite de taxa por IP no Identity; não há CAPTCHA. Veja `docs/SEGURANCA-IDENTIDADE.md`.
- Os serviços do checkout que só leem (estoque, pagamentos, notas, notificações, antifraude) continuam abertos: são internos e não deveriam estar expostos fora de uma rede privada.
- Não há recuperação de senha.
- Contas pendentes que nunca confirmam ficam no banco (não há limpeza), e o e-mail delas fica reservado até o dono cadastrar de novo (o cadastro seguinte substitui a senha da conta pendente).
