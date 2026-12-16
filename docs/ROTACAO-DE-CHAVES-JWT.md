# Tokens ES256, JWKS e rotação de chave

Com esta página você liga a assinatura ES256 no Identity, faz todos os serviços validarem pela chave pública publicada num JWKS e troca a chave de assinatura sem derrubar nenhuma sessão em andamento. No fim estão os testes que provam cada passo e o que eles ainda não cobrem.

Versão em inglês: [en/JWT-KEY-ROTATION.md](en/JWT-KEY-ROTATION.md).

## O problema da chave compartilhada

Até aqui o token de acesso era um JWT HS256, e todos os serviços recebiam a mesma `AUTH_SIGNING_KEY` para validar. Como HMAC usa a mesma chave para assinar e para conferir, qualquer serviço que valida também conseguiria emitir um token de cliente ou de administrador. Ou seja, vazar a configuração de um serviço de leitura bastava para se passar por qualquer pessoa da plataforma.

Com ES256, quem assina usa uma chave privada P-256 que só o Identity tem, e quem valida usa a chave pública correspondente. Por isso um serviço comprometido continua sabendo conferir tokens, mas não consegue mais fabricar um token de cliente.

## Como funciona

O Identity guarda um anel de chaves (`Es256KeyRing`, em `src/BuildingBlocks/Lab.Auth/Es256KeyRing.cs`). Uma delas é a ativa e assina tudo o que o Identity emite, inclusive os tokens de serviço que ele mesmo usa, e o id dela vai no cabeçalho `kid` do JWT. Todas as chaves do anel, a ativa e as que estão chegando ou saindo, aparecem em `GET /.well-known/jwks.json` com `kty`, `crv`, `x`, `y`, `kid`, `use: sig` e `alg: ES256`. O escalar privado `d` nunca sai do processo, e um teste confere isso no JSON publicado.

Os outros serviços recebem `Auth:JwksUrl` e passam a validar ES256 por um cache em memória (`JwksKeyCache`, em `src/BuildingBlocks/Lab.Auth/JwksKeyCache.cs`). Antes de validar, o serviço lê o `kid` do cabeçalho e pede ao cache a chave com esse id. O cache busca o JWKS de novo em dois casos: quando a cópia passou de `Auth:Jwks:CacheSeconds` (padrão 300) ou quando chega um `kid` que ele não conhece. Só que nenhuma busca acontece antes de `Auth:Jwks:MinRefreshSeconds` (padrão 30) desde a anterior, então uma enxurrada de tokens com `kid` inventado custa ao Identity no máximo uma busca por intervalo. Já dentro do próprio Identity o cache lê o anel direto, sem passar por HTTP.

A chave de verificação é escolhida pelo algoritmo que o cabeçalho declara. Um token ES256 só é conferido contra a chave do JWKS com o mesmo `kid`, e um token HS256 só contra a chave compartilhada. Assim, o ataque clássico de confusão de algoritmo, que assina um HS256 usando a chave pública como segredo, nunca chega a encontrar essa chave pública, e `alg: none` não está na lista de algoritmos aceitos.

A chave compartilhada não sumiu, porque cada serviço ainda emite o próprio token de serviço (`ServiceTokenHandler`) com ela. Por outro lado, com ES256 ligado, um token HS256 só passa se todos os papéis que ele declara estiverem na lista `Auth:Es256:SharedKeyRoles`, que por padrão tem só `service`. Por isso um token de cliente, operador ou administrador assinado com a chave compartilhada recebe 401, e o mesmo vale para um token que junta `service` com outro papel, já que a claim `role` aceita uma lista e um `["service", "admin"]` passaria por uma checagem que só olhasse a presença de `service`.

A única exceção que o compose liga é no Ledger, onde a lista vira `service,operator`. Isso porque o `Lab.AgentTools` lê o Ledger com um token de operador que ele mesmo assina com a chave compartilhada (`HttpLedgerReader`), e sem essa exceção todas as ferramentas dos agentes deixariam de responder assim que o ES256 fosse ligado. A lista só aceita `service` e `operator`, e o serviço não sobe com qualquer outro valor, de modo que cliente e administrador nunca vêm da chave compartilhada. O preço é que, no Ledger, quem tem a chave compartilhada continua podendo agir como operador.

Se a busca do JWKS falha, o cache segue com as chaves que já tinha e tenta de novo depois do intervalo mínimo. Se ele nunca conseguiu buscar nada, não há chave, e todo token ES256 recebe 401.

## Configuração

Tudo é opcional e, sem as variáveis abaixo, o comportamento é exatamente o de antes, com HS256 em todo lugar.

| Variável no `.env` | Chave de configuração | Quem lê | O que faz |
|---|---|---|---|
| `AUTH_ES256_KEYS` | `Auth:Es256:Keys` | Identity | Chaves publicadas, no formato `kid:base64-pkcs8`, separadas por vírgula |
| `AUTH_ES256_ACTIVE_KID` | `Auth:Es256:ActiveKid` | Identity | A chave que assina; vazio usa a primeira |
| `AUTH_JWKS_URL` | `Auth:JwksUrl` | Demais serviços | Endereço do JWKS, no compose `http://identity:8080/.well-known/jwks.json` |
| | `Auth:Jwks:CacheSeconds` | Todos | Validade da cópia do JWKS (padrão 300) |
| | `Auth:Jwks:MinRefreshSeconds` | Todos | Intervalo mínimo entre buscas (padrão 30) |
| | `Auth:Es256:SharedKeyRoles` | Quem valida | Papéis aceitos num token HS256 com ES256 ligado, só `service` e `operator` (padrão `service`; o Ledger usa `service,operator`) |

`make jwt-key` gera uma entrada pronta, `es-AAAAMMDDhhmm:base64`, com uma chave P-256 nova em PKCS#8. Já `make key` continua gerando o pepper e as outras chaves simétricas, e `AUTH_SIGNING_KEY` continua obrigatória. Ligue as duas pontas juntas: um serviço com `AUTH_JWKS_URL` e um Identity sem anel recusaria todo token de cliente, já que esse Identity ainda assinaria HS256.

O Identity se recusa a subir se uma chave não for P-256 em PKCS#8, se um `kid` se repetir ou fugir de letras, dígitos, ponto, hífen e sublinhado, ou se a chave ativa não estiver no anel. Os serviços também não sobem com uma `Auth:JwksUrl` que não seja http ou https absoluta.

## Rotação sem queda

A troca acontece em três implantações do Identity, e nenhuma delas exige mexer nos outros serviços.

1. Publique a próxima chave. Acrescente `kid-novo:...` em `AUTH_ES256_KEYS` sem mudar `AUTH_ES256_ACTIVE_KID`. A chave nova aparece no JWKS, mas ainda não assina nada. Espere pelo menos `Auth:Jwks:CacheSeconds` para que todo validador tenha uma cópia com ela.
2. Troque a assinatura. Mude `AUTH_ES256_ACTIVE_KID` para o `kid` novo. Daqui em diante os tokens novos saem com a chave nova, enquanto os antigos continuam válidos porque a chave velha segue publicada. Mesmo que você pule a espera do passo 1, um validador que receba o `kid` novo busca o JWKS de novo e aceita o token, desde que o intervalo mínimo desde a última busca já tenha passado.
3. Aposente a chave velha. Depois do maior tempo de vida de um token assinado por ela, que é `Auth:SessionMinutes` mais os 30 segundos de tolerância de relógio, tire a chave de `AUTH_ES256_KEYS`. Os validadores deixam de aceitá-la quando a cópia deles vence, ou seja, em até `Auth:Jwks:CacheSeconds`.

Numa emergência, com a chave velha comprometida, faça os passos 2 e 3 de uma vez. Nesse caso os tokens assinados por ela passam a receber 401. Como o BFF renova e repete uma vez a chamada que levou 401, o console deveria seguir com um token da chave nova, mas esse caminho com rotação não tem teste. A chave comprometida ainda vale em cada validador até a cópia dele vencer.

## Como está provado

Os testes de unidade ficam em `tests/Unit/Lab.BuildingBlocks.Tests/Es256JwksTests.cs`:

- O anel lê os pares `kid:pkcs8`, assina com o `kid` ativo e recusa chave malformada, chave em outra curva, `kid` repetido ou inválido e `kid` ativo fora do anel.
- O JWKS publica todas as chaves e nenhum `d`, e a leitura do JWKS descarta RSA, `alg` diferente de ES256, `use` diferente de `sig`, outra curva, ponto com tamanho errado e chave simétrica.
- Um `kid` desconhecido força a busca e encontra a chave nova, e cem `kid` inventados seguidos custam uma única busca dentro do intervalo mínimo.
- Um `kid` conhecido vem da memória até a cópia vencer e, depois disso, a chave aposentada some. Uma busca que falha mantém as chaves em cache, e um cache que nunca buscou nada não valida nada.

Os testes de integração em `tests/Integration/Lab.Identity.IntegrationTests/JwksRotationTests.cs` sobem o Identity e o Accounts no mesmo processo, e o Accounts busca o JWKS por HTTP no servidor de teste do Identity:

- O Identity publica o anel, assina com o `kid` ativo, valida os próprios tokens pelo anel e continua revogando no logout. Sem anel, não existe JWKS e o token segue HS256.
- Na rotação, nenhuma requisição devolve 401 para um token vivo durante as etapas de publicar e trocar, e a troca não provoca busca nova porque a chave já estava publicada. Depois de aposentar e vencer o cache o token da chave velha recebe 401 enquanto o da nova passa.
- Quando a etapa de publicar é pulada, o `kid` novo provoca exatamente uma busca e é aceito. Um token de uma chave que o Identity nunca publicou recebe 401 e não gera busca extra dentro do intervalo.
- Um validador que nunca viu a chave aposentada recusa o token dela, e o próprio Identity também.
- O HS256 assinado com a chave pública (no formato do JWKS, em DER e em PEM), o `alg: none` e um token de cliente HS256 com a chave compartilhada recebem 401 no Accounts e no Identity, e um token de serviço HS256 continua passando.
- Um token HS256 que junta `service` com `admin`, `operator` ou `customer` recebe 401. Um token de operador HS256 recebe 401 no serviço com a lista padrão e passa no que admite `operator`, enquanto administrador e cliente continuam recusados ali. Uma lista com qualquer papel além de `service` e `operator` impede o serviço de subir.
- Um bearer cujo cabeçalho não é JSON recebe 401, e não um erro 500, tanto no Accounts quanto no Identity.

Em `tests/Integration/Lab.AgentTools.IntegrationTests/Es256LedgerTests.cs`, o Ledger valida por JWKS e o `Lab.AgentTools` consulta o balancete por ele. Com `service,operator` a ferramenta responde, e com a lista padrão ela devolve erro, que é exatamente a quebra que a exceção do compose evita.

Por fim, `tests/Integration/Lab.Bff.IntegrationTests/RealIdentityTests.cs` roda o fluxo do BFF contra um Identity real com ES256: cadastro, login, `GET /me` pelo proxy e logout funcionam, e o token que o BFF guarda tem `alg` ES256 e o `kid` configurado.

## O que ainda não foi provado

- O token de serviço continua HS256 com a chave compartilhada, e quem tem essa chave ainda consegue emitir um token `service`, que age por qualquer cliente. O ES256 fecha a falsificação direta de token de cliente, mas não esse caminho. Fechar isso pede que o Identity emita os tokens de serviço ou que cada serviço tenha a própria chave.
- O ES256 é opcional e vem desligado no `infra/docker-compose.yml`. Os manifestos de `deploy/k8s` e `deploy/vps` não foram alterados, e o smoke, o e2e do console e o demo não rodaram com ES256 ligado.
- As chaves privadas ficam em variável de ambiente, não num cofre ou HSM, e não há rotação automática nem agendada: as três etapas são feitas à mão.
- Uma busca que falha mantém as chaves antigas sem prazo, então, enquanto o JWKS estiver inalcançável, uma chave já aposentada continua valendo no validador que ainda a tem em cache. Não existe teste com várias réplicas do Identity, que precisam receber o mesmo anel.
- O endpoint `/.well-known/jwks.json` fica fora do contrato OpenAPI, os tokens de agente do `Lab.AgentTools` continuam HS256 com a chave própria deles e o caminho do Keycloak não mudou.
- O Identity só emite token de cliente, então, com ES256 ligado e sem Keycloak, ninguém consegue um token de operador ou administrador aceito fora do Ledger. Isso inclui o `POST /agent-tokens` do `Lab.AgentTools`, o `scripts/demo-product.sh` e os passos que repõem estoque como equipe, já que o `PUT /stock/{sku}` só aceita `operator` ou `admin`: o `staff_token` do `scripts/demo.sh`, o smoke, o `restockAsStaff` do e2e do console e o `clients/web/src/test/staff.ts` dos testes ao vivo. Todos assinam o token de equipe com a chave compartilhada e, com ES256 ligado, recebem 401 do Inventory, a menos que `Auth:Es256:SharedKeyRoles` do checkout inclua `operator`. Nenhum deles foi exercitado com ES256 ligado.
- O custo de CPU da verificação ECDSA comparada ao HMAC não foi medido sob carga.
