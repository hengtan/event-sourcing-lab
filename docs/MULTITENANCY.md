# Multi-tenancy e Keycloak

Cada banco parceiro é um tenant. O tenant viaja do token até a projeção, e cruzar a fronteira nunca revela que o dado existe.

## O que é um tenant aqui

| Tenant | Moeda | Fuso | Idioma |
|---|---|---|---|
| `default` | BRL | America/Sao_Paulo | pt-BR |
| `uk` | GBP | Europe/London | en-GB |
| `us` | USD | America/New_York | en-US |
| `br` | BRL | America/Sao_Paulo | pt-BR |

A configuração é hierárquica: plataforma, depois tenant, depois produto (`TenantCatalog`, projeto `Lab.Tenancy`). Moeda, fuso, idioma, limite por operação e exigência de KYC saem daí.

## Por onde o tenant passa

1. **Token:** claim `tenant`. O Keycloak o emite por atributo do usuário, e o emissor interno o grava no JWT.
2. **Comando e evento:** `AccountOpened` carrega `TenantId`. Eventos antigos sem o campo continuam legíveis (leitor tolerante), então não houve bump de versão.
3. **Read model:** `AccountView.TenantId`, filtrado em toda consulta.
4. **Chamadas entre serviços:** o `ServiceTokenHandler` usa o tenant do contexto (`TenantContext`, AsyncLocal), então um passo de saga do tenant `uk` não alcança uma conta do `us`.

## Regras de acesso

- Conta de outro tenant devolve **404 idêntico ao de conta inexistente**, com o mesmo código `aggregate.not_found`. Adivinhar um id não confirma nada.
- Dentro do tenant, cliente só age sobre a própria conta (403 `account.forbidden`). Operador e administrador veem o tenant inteiro. O serviço de plataforma não tem claim de tenant.
- A moeda da conta precisa ser a do tenant (422 `account.currency_not_allowed`).
- `GET /tenants/{id}/settings` é só para equipe (401 sem token, 403 para cliente).

## Keycloak

`make up-identity` sobe o Keycloak 26 com o realm `lab` importado de `infra/keycloak/lab-realm.json`.

- Cliente `lab-web`, mapeadores de protocolo para `tenant`, `role` (lista plana) e `aud=lab`, mais o escopo `basic` para o `sub`.
- Usuários de demonstração (senha `demo-password-123`): `ana-uk`, `bruno-us`, `carla-br` (clientes), `ops-uk` (operador), `admin`.
- Os serviços aceitam os dois emissores ao mesmo tempo. Um esquema de política escolhe o validador pelo `iss` do token: Keycloak (JWKS) ou o interno (HS256, usado entre serviços). Token malformado cai no interno e recebe 401, nunca 500.
- Ligar nos containers: preencher `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` e `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` no `.env`.

## Como foi provado

- Teste de isolamento por tenant em Accounts, Identity e Transfers (`TenantIsolationTests`, `IdentityTenantTests`, `TransferTenantTests`).
- 5 testes contra o Keycloak real (`KeycloakTests`) e 1 de papéis de equipe (`KeycloakStaffTests`), ativados por `LAB_KEYCLOAK_URL`.
- Nos containers: um token do Keycloak abre uma conta GBP (201) e um token lixo recebe 401.

## O que não está provado

- Checkout e Orders continuam isolados por dono do cliente, não por tenant.
- Não há stream por tenant. O isolamento é de aplicação e de read model, não de armazenamento.
- Os usuários e o realm são de demonstração. Não houve rotação de chave, MFA no Keycloak nem federação.
