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

O catálogo também diz se o tenant está ligado e em que moedas ele lança:

- `Disabled: true` desliga o tenant. Os dados ficam, mas quem honra o catálogo recusa tudo dele.
- `AllowedCurrencies` é a lista de moedas em que o tenant pode lançar. Sem lista, não há restrição de moeda. Na demo, `uk` lança só em GBP, `us` só em USD e `br` só em BRL; `default` não tem lista.
- `TenantCatalog.Admit(tenant, moeda)` é a porta única e falha fechada: tenant desconhecido dá 403 `tenant.unknown`, desligado dá 403 `tenant.disabled`, moeda fora da lista dá 422 `tenant.currency_not_allowed`. Sempre em `application/problem+json`, com o código no `title`.

Por que um campo novo em vez de usar `Currency`: `Currency` é a moeda de casa do banco, usada para exibir e para abrir conta. A lista é a licença de lançamento. Separar as duas deixa um banco com carteira em mais de uma moeda ser configurado sem mudar o significado de `Currency`, e um tenant sem lista continua como era antes.

## Por onde o tenant passa

1. **Token:** claim `tenant`. O Keycloak o emite por atributo do usuário, e o emissor interno o grava no JWT.
2. **Comando e evento:** `AccountOpened` carrega `TenantId`. Eventos antigos sem o campo continuam legíveis (leitor tolerante), então não houve bump de versão.
3. **Read model:** `AccountView.TenantId`, filtrado em toda consulta.
4. **Chamadas entre serviços:** o `ServiceTokenHandler` usa o tenant do contexto (`TenantContext`, AsyncLocal), então um passo de saga do tenant `uk` não alcança uma conta do `us`.

## Regras de acesso

- Conta de outro tenant devolve **404 idêntico ao de conta inexistente**, com o mesmo código `aggregate.not_found`. Adivinhar um id não confirma nada.
- Dentro do tenant, cliente só age sobre a própria conta (403 `account.forbidden`). Operador e administrador veem o tenant inteiro. O serviço de plataforma não tem claim de tenant.
- A moeda da conta precisa ser a do tenant (422 `account.currency_not_allowed`).
- `GET /tenants/{id}/settings` é só para equipe (401 sem token, 403 para cliente). Um operador lê só o próprio tenant: outro tenant responde 404 `tenant.not_found`, igual a um tenant que não existe. Um administrador de plataforma, sem claim de tenant, lê qualquer um.

## Razão e catálogo

O `Lab.Ledger` admite o tenant em duas camadas:

1. **Toda rota do razão** (carteira, extrato, depósito a prazo, cartão, pagamento ao banco, operações e balancete) passa por um filtro que admite o tenant do token antes de rodar. Token de tenant desconhecido ou desligado recebe 403, na leitura e na escrita.
2. **Todo comando que abre movimento de dinheiro** (`FundWalletCommand`, `OpenDepositCommand`, `AuthorizeCardCommand`, `RequestPayoutCommand`) chama `Admit(tenant, moeda)` antes de qualquer lançamento. Isso cobre também a autorização que chega pela rede de cartão, que não passa por HTTP.

Um recurso lido pelo id (depósito, cartão, pagamento) continua respondendo 404 `aggregate.not_found` para outro tenant. Quando quem lê é um serviço de plataforma, o tenant do próprio recurso também é admitido, então um recurso de tenant desligado responde 403.

## Keycloak

`make up-identity` sobe o Keycloak 26 com o realm `lab` importado de `infra/keycloak/lab-realm.json`.

- Cliente `lab-web`, mapeadores de protocolo para `tenant`, `role` (lista plana) e `aud=lab`, mais o escopo `basic` para o `sub`.
- Usuários de demonstração (senha `demo-password-123`): `ana-uk`, `bruno-us`, `carla-br` (clientes), `ops-uk` (operador), `admin`.
- Os serviços aceitam os dois emissores ao mesmo tempo. Um esquema de política escolhe o validador pelo `iss` do token: Keycloak (JWKS) ou o interno (HS256, usado entre serviços). Token malformado cai no interno e recebe 401, nunca 500.
- Ligar nos containers: preencher `AUTH_AUTHORITY=http://keycloak:8080/realms/lab` e `AUTH_OIDC_ISSUER=http://localhost:8180/realms/lab` no `.env`.

## Como foi provado

- Teste de isolamento por tenant em Accounts, Identity e Transfers (`TenantIsolationTests`, `IdentityTenantTests`, `TransferTenantTests`).
- Razão: `LedgerTenantCatalogTests` (integração) prova 403 para tenant desconhecido e desligado em toda rota de escrita e de leitura, 422 para moeda fora da lista sem mover dinheiro, um tenant conhecido funcionando como antes, e que o tenant `us` não lê carteira, extrato, depósito, cartão nem balancete do `uk`. `TenantBankTests` prova o mesmo para o pagamento ao banco. `TenantCatalogTests` (unitário) prova a recusa nos quatro comandos e na rede de cartão.
- Configurações do tenant: `TenantSettingsAccessTests` prova que o operador do `uk` recebe 404 ao pedir o `us`.
- 5 testes contra o Keycloak real (`KeycloakTests`) e 1 de papéis de equipe (`KeycloakStaffTests`), ativados por `LAB_KEYCLOAK_URL`.
- Nos containers: um token do Keycloak abre uma conta GBP (201) e um token lixo recebe 401.

## O que não está provado

- Checkout e Orders continuam isolados por dono do cliente, não por tenant.
- Não há stream por tenant. O isolamento é de aplicação e de read model, não de armazenamento.
- `Disabled` só é honrado pelo razão e pela abertura de conta em Accounts. Login no Identity, transferências e as outras rotas de Accounts não consultam o campo.
- O razão não aplica `MaxOperation` nem `KycRequired` do catálogo.
- Um recurso de tenant desligado lido por serviço de plataforma: o caminho existe no código, mas nenhum teste cria o recurso antes de desligar o tenant.
- Os usuários e o realm são de demonstração. Não houve rotação de chave, MFA no Keycloak nem federação.
