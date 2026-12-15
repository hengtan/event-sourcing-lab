# Strangler Fig: tirar rotas de um monolito atrás do gateway YARP

Com esta página você entende como o lab migra um pedaço de um monolito legado para um serviço novo sem parar o tráfego e sem mudar o contrato que os clientes já usam. Ela mostra como escolher a costura pelos contextos delimitados do DDD, como a camada anticorrupção protege o modelo novo, como o gateway leva cada rota do modo sombra ao corte total e à aposentadoria, como funciona o botão de rollback e o que os testes provam, ou não, sobre cada passo.

English version: [en/STRANGLER-FIG.md](en/STRANGLER-FIG.md).

## O desenho

```mermaid
flowchart LR
    C[Cliente] --> G[Gateway YARP<br/>StranglerFacade]
    G -->|X-Strangler-Target: legacy| L[Monolito legado<br/>Lab.LegacyMonolith]
    G -->|X-Strangler-Target: modern| M[Serviço Movements<br/>Lab.Movements]
    G -.->|cópia sombra só de leitura| L
    G -.->|cópia sombra só de leitura| M
    M -->|ACL: exporta e traduz| L
    M -->|ACL: grava de volta enquanto WriteBack=true| L
```

São três processos. O monolito (`src/Services/LegacyMonolith/Lab.LegacyMonolith`) guarda contas, movimentos e transferências em três tabelas compartilhadas e serve as rotas publicadas `GET /accounts/{id}/statement`, `GET /accounts/{id}/transfers` e `POST /transfers`. O serviço novo (`src/Services/Movements/Lab.Movements`) tem modelo próprio em `long` de unidade menor, traduz o legado na borda e serve exatamente as mesmas rotas com o mesmo contrato. O gateway (`src/Services/Gateway/Lab.Gateway`) decide, pedido a pedido, qual dos dois responde.

O contrato publicado fica congelado durante toda a migração, e é isso que torna a troca invisível para o cliente. O monolito sempre mandou valores como texto com duas casas e ponto (`"1374.55"`) e datas com o fuso de Brasília (`"2026-12-15T10:30:00-03:00"`), por isso o serviço novo renderiza igual a partir do seu modelo interno, que nunca usa texto nem ponto flutuante para dinheiro.

## Como escolher a costura: um contexto delimitado por vez

A pergunta que decide a costura é quem é dono de qual dado, e não quais rotas parecem pequenas. No monolito, o extrato, o histórico de transferências e a transferência leem e escrevem as mesmas linhas de movimento: uma transferência grava um débito e um crédito, o extrato soma esses movimentos e o histórico lista as transferências que os geraram. Os três pertencem ao mesmo contexto delimitado, que o lab chama de Movements, e a mesma invariante (o saldo não fica negativo) atravessa os três.

Por isso a unidade de migração no gateway é a costura (`Seam`), não a rota. Uma costura agrupa todas as rotas de um contexto e todas andam juntas, no mesmo estágio. Se a transferência fosse para o serviço novo enquanto o extrato ficasse no monolito, o cliente faria uma transferência e não a veria no extrato, ou veria um saldo que não bate com o que foi debitado. Mover por contexto evita esse tipo de divergência, e a validação do plano garante que uma rota pertença a uma costura só.

Na prática, três sinais ajudam a achar o contorno de um contexto dentro de um monolito:

- As tabelas que um conjunto de rotas escreve. Se duas rotas escrevem a mesma tabela, elas migram juntas ou uma delas passa a escrever pelo dono.
- A invariante que precisa ficar numa transação só. O saldo que não pode ficar negativo amarra a transferência ao extrato.
- A linguagem. O monolito fala `CD_EMPRESA`, `NR_CONTA` e `TP_MOV`, e o contexto novo fala tenant, conta e movimento com sinal. Onde a linguagem muda, a tradução fica numa camada só, e essa camada é a fronteira.

Contextos diferentes migram de forma independente. Os testes de unidade do plano (`StranglerPlanTests`) mostram duas costuras, `movements` em canário e `customers` já aposentada, cada uma casando só as próprias rotas. O lab implementa apenas a costura de Movements de ponta a ponta.

## A camada anticorrupção

A camada anticorrupção fica em `Lab.Movements/LegacyAcl` e é o único código do serviço novo que conhece o legado. Ela tem uma cópia própria do formato de fio do monolito (`LegacyWire.cs`), de propósito, sem referenciar o projeto legado, então uma mudança no monolito quebra essa camada e nada atrás dela. O teste de arquitetura `The_movements_domain_never_sees_the_legacy_model_and_the_new_service_never_links_the_monolith` trava que o namespace `Lab.Movements.Domain` não depende dela, nem de ASP.NET, nem de HTTP, e que os dois códigos não se referenciam.

| Legado | Modelo novo | Regra da tradução |
|---|---|---|
| `VL_MOV` `"1234,56"` com `TP_MOV` `C` ou `D` | `AmountMinor` `123456` ou `-123456` | Exatamente duas casas depois da vírgula, sem sinal no texto, sem estouro de `long`; tipo desconhecido é recusado |
| `DT_MOV` `"15/12/2026 10:30:00"` | `DateTimeOffset` em UTC | Hora de parede de Brasília, UTC-3 fixo, já que o Brasil não tem horário de verão desde 2019 |
| `NR_CONTA` `"0000000042"` | `AccountId` `"42"` | Dez dígitos exatos; na volta, o id é completado com zeros |

O id de conta que o cliente manda também passa por essa regra. O monolito completa com zeros o que recebe, então para ele `42`, `042` e `0000000042` são a mesma conta, e o serviço novo lê o id do mesmo jeito (`PublicContract.CanonicalAccountId`) no extrato, no histórico e na transferência. Sem isso, um cliente que manda `0042` receberia o extrato do monolito e um 404 do serviço novo, e uma repetição da mesma `Idempotency-Key` com o id escrito de outro jeito viraria 409 só de um lado.
| `CD_EMPRESA` | `TenantId` | Linha sem tenant é recusada |

A camada recusa a linha que não consegue ler em vez de adivinhar. A importação traduz tudo antes de gravar qualquer coisa, então uma linha ruim faz a importação inteira responder 422 `import_rejected` e nada entra pela metade. A importação também confere que cada linha exportada pertence ao tenant pedido e grava por upsert com as chaves do legado, por isso rodar a mesma importação duas vezes não muda nada.

A tradução também vale no sentido contrário. Enquanto `Legacy:WriteBack` está ligado, o serviço novo valida a transferência, traduz o pedido para o formato nativo (`VL` `"12,05"`, contas com dez dígitos) e só a aceita depois que o monolito a gravou pela rota nativa `POST /legacy/transferir`. A resposta do monolito, com o id da transferência, os números de sequência e o horário, é traduzida e gravada no modelo novo, e assim os ids que o cliente vê são os mesmos dos dois lados.

## Os cinco estágios

O estágio de cada costura é configuração (`Strangler:Seams:{nome}:Stage`) e muda com um reload, sem deploy.

| Estágio | Quem responde | Cópia sombra | Escritas |
|---|---|---|---|
| `Legacy` | Monolito | Nenhuma | Monolito |
| `Shadow` | Monolito | Leituras copiadas para o serviço novo | Monolito, nunca espelhadas |
| `Canary` | Serviço novo para os tenants do canário, monolito para os outros | Leituras copiadas para o outro lado | Do lado que responde ao tenant; no serviço novo, gravadas de volta no monolito |
| `Cutover` | Serviço novo | Leituras copiadas para o monolito (sombra reversa) | Serviço novo, gravadas de volta no monolito |
| `Retired` | Serviço novo | Nenhuma | Só no serviço novo, com `Legacy:WriteBack=false` |

O facade (`StranglerFacade`) roda antes do roteamento. Ele apaga do pedido qualquer `X-Strangler-Target` que o cliente tenha mandado, casa o método e o caminho com as costuras, decide o lado e escreve o cabeçalho interno. As rotas YARP `strangler-legacy` e `strangler-modern` casam nesse cabeçalho, com ordem mais alta que a rota padrão, e o removem antes de repassar. Assim o cliente nunca escolhe o lado, e o teste `A_client_cannot_pick_the_side_with_the_internal_header` prova isso nos dois sentidos. Rotas fora das costuras seguem para o cluster de sempre, sem custo além da comparação do caminho.

## Sombra e paridade

No modo sombra, o cliente recebe a resposta do lado primário, e o gateway manda uma cópia da mesma leitura para o outro lado ao mesmo tempo. A cópia sai junto com o pedido primário, para que os dois lados leiam o mesmo instante, e a comparação acontece depois que o cliente já tem a resposta, fora do caminho do pedido. Uma sombra lenta ou quebrada aparece só na métrica e no log, nunca na latência nem no erro do cliente. A cópia carrega `X-Strangler-Shadow: true`, e um cliente não consegue forjar esse cabeçalho porque o facade também o apaga na entrada.

Só `GET` e `HEAD` vão para a sombra, e um `HEAD` segue a rota `GET` da sua costura, para não cair no cluster de sempre. Espelhar um `POST /transfers` moveria dinheiro duas vezes, então as escritas nunca são copiadas, e o teste `Shadow_mode_never_mirrors_a_write_and_catches_the_new_service_falling_behind` confere que a transferência feita em modo sombra não existe no serviço novo.

O `ParityComparer` compara status e corpo. Para JSON, a ordem das propriedades não importa, a ordem dos arrays importa, números comparam por valor e campos listados em `IgnoreFields` são pulados em qualquer nível. O relatório lista os caminhos que divergem, como `$.balance` ou `$.entries[2].amount`, até dez, e nunca os valores, por isso o log de divergência não vaza saldo. Respostas maiores que `MaxCompareBytes` (256 KiB) não são comparadas e contam como `skipped`.

As métricas saem no meter `Lab`, que o gateway agora registra no OpenTelemetry:

| Métrica | Tags | Significado |
|---|---|---|
| `lab.strangler.routed` | `seam`, `stage`, `target` | Pedidos numa rota estrangulada e o lado que respondeu; durante o rollback, `stage` vale `rollback` |
| `lab.strangler.parity` | `seam`, `route`, `primary`, `outcome` | Comparações de sombra, com `outcome` igual a `match`, `mismatch`, `error` ou `skipped` |
| `lab.strangler.config_rejected` | nenhuma | Reloads de configuração recusados pela validação |

A divergência mais comum numa migração real é o serviço novo ficar para trás, e a sombra existe para mostrar isso. No teste, uma transferência feita no monolito em modo sombra deixa o serviço novo desatualizado, e a leitura seguinte conta um `mismatch` enquanto o cliente recebe o saldo certo do monolito. Uma nova importação traz o serviço novo de volta, e a próxima leitura conta `match`. A regra prática que sai daí é só avançar de `Shadow` para `Canary` quando a taxa de `mismatch` da costura ficar em zero por uma janela que você escolher.

## Canário por tenant

O canário escolhe por tenant, e não por pedido, porque um tenant com as escritas de um lado e as leituras do outro veria dados que não batem. Um tenant entra no canário se estiver em `CanaryTenants` ou se o seu balde for menor que `CanaryPercent`. O balde é o FNV-1a do id do tenant módulo 100, o mesmo em qualquer processo e em qualquer réplica do gateway, e subir a porcentagem nunca devolve ao monolito um tenant que já tinha migrado. Os testes de unidade provam a estabilidade do balde, com valores fixos para `acme` e `globex`, e que, em 2.000 tenants sintéticos, a fração migrada fica a até 4 pontos da porcentagem pedida e só cresce. Um pedido sem tenant fica no monolito.

O tenant vem do cabeçalho configurado em `Strangler:TenantHeader` (`X-Tenant-Id` por padrão). No teste de canário, `acme` lê e escreve no serviço novo enquanto `globex` continua no monolito, a transferência do `acme` aparece no histórico do monolito com o mesmo id graças à gravação de volta, repetir a mesma `Idempotency-Key` devolve a mesma resposta, e as três leituras com sombra, duas delas reversas, terminam sem nenhuma divergência.

## Rollback sem restart

O botão de rollback é `Strangler:Seams:{nome}:Rollback`. Ligado, ele manda tudo da costura para o monolito e para de mandar sombra para o serviço novo, já que o motivo de um rollback costuma ser justamente o serviço novo estar com problema. A troca acontece num reload de configuração: `StranglerPlans` escuta o `IOptionsMonitor`, compila e valida o plano novo e o troca de forma atômica, sem reiniciar o gateway.

O rollback não perde escrita porque, até a aposentadoria, toda transferência aceita pelo serviço novo foi gravada antes no monolito. O teste `The_rollback_switch_sends_everything_back_without_a_restart_and_loses_no_write` faz uma transferência em `Cutover`, liga o rollback, lê o histórico pelo monolito e encontra a transferência com o mesmo id, confere que nenhuma comparação de sombra aconteceu durante o rollback e depois volta para o serviço novo.

Um reload inválido nunca derruba a costura. Se a configuração nova falha na validação, o gateway registra o erro, soma `lab.strangler.config_rejected` e mantém o plano anterior. Na partida, um plano inválido impede o gateway de subir, o que o teste `An_invalid_plan_stops_the_gateway_from_starting` prova.

## Corte total e aposentadoria

Em `Cutover`, o serviço novo responde tudo, e as leituras ainda são copiadas para o monolito como sombra reversa. Como a gravação de volta mantém o monolito completo, essa sombra continua medindo a paridade depois do corte, e é ela que dá confiança para aposentar.

Aposentar é um passo deliberado com três partes: colocar a costura em `Retired`, subir o serviço novo com `Legacy:WriteBack=false` e, só então, desligar as rotas do monolito. Em `Retired` o gateway nunca manda nada ao monolito, nem sombra, e recusa o rollback, porque não há mais para onde voltar. Pelo mesmo motivo, um reload que tira a costura de `Retired`, que a remove do plano ou que solta uma das suas rotas é recusado como um plano inválido: o monolito parou de receber as escritas quando a gravação de volta foi desligada, e mandar a costura para lá de novo serviria dados velhos. Na partida não existe plano anterior, então desfazer uma aposentadoria de propósito exige reiniciar o gateway com a configuração nova, o que fica como decisão explícita de quem opera. O teste `A_retired_seam_never_reaches_the_monolith_and_refuses_the_rollback_switch` para o processo do monolito, faz uma transferência que o serviço novo valida e grava sozinho, tenta ligar o rollback, vê o reload recusado, tenta voltar a costura para `Cutover`, vê esse reload recusado também e continua sendo atendido pelo serviço novo. Os ids de transferência e as sequências continuam as faixas que a importação trouxe, então um id que o cliente já viu nunca é reutilizado. Isso pressupõe que todos os tenants foram importados antes da aposentadoria.

Antes da aposentadoria, o serviço novo falha fechado para escrita. Se o monolito não responde, `POST /transfers` volta 503 `legacy_unavailable` e nada é gravado no modelo novo, como prova `A_write_on_the_new_service_fails_closed_while_the_monolith_cannot_record_it`. O cliente repete com a mesma `Idempotency-Key`, e o monolito, que também deduplica pela chave, não repete o efeito.

## Como rodar

A configuração de exemplo do gateway está em `src/Services/Gateway/Lab.Gateway/appsettings.Strangler.json`, com a costura `movements` em `Shadow`, o monolito em `localhost:5098` e o serviço novo em `localhost:5099`. O ambiente `Strangler` carrega esse arquivo:

```bash
Legacy__SeedDemo=true dotnet run --project src/Services/LegacyMonolith/Lab.LegacyMonolith --urls http://localhost:5098
Legacy__BaseAddress=http://localhost:5098 dotnet run --project src/Services/Movements/Lab.Movements --urls http://localhost:5099
ASPNETCORE_ENVIRONMENT=Strangler dotnet run --project src/Services/Gateway/Lab.Gateway --urls http://localhost:5095

curl -X POST -H 'X-Migration-Key: dev-migration-key' http://localhost:5099/migration/tenants/acme/import
curl -H 'X-Tenant-Id: acme' http://localhost:5095/accounts/42/statement
```

As chaves `dev-legacy-key` e `dev-migration-key` são padrões de desenvolvimento e devem vir de `Legacy:ApiKey` e `Migration:ApiKey` em qualquer outro ambiente. Nenhum desses serviços está no Compose nem no deploy.

## Como foi provado

- `tests/Unit/Lab.Gateway.Tests`: decisão por estágio, rollback, canário por lista e por porcentagem, estabilidade do balde, validação do plano (rollback em costura aposentada, estágio fora dos cinco, porcentagem fora de 0 a 100, rota em duas costuras, rota malformada), a recusa de um reload que tira, remove ou encolhe uma costura aposentada, o `HEAD` seguindo a rota `GET`, duas costuras independentes, comparação de paridade e a cópia limitada da resposta.
- `tests/Unit/Lab.Movements.Tests`: tradução de valores, datas, contas, tipos e tenant, as recusas da camada anticorrupção, a renderização do contrato publicado, a leitura do id de conta completado com zeros e o armazenamento do serviço novo (upsert idempotente, escopo por tenant, transferência local que soma zero, idempotência e recusa de saldo insuficiente).
- `tests/Integration/Lab.Strangler.IntegrationTests`: os três processos reais em portas livres. `Parity_holds_between_the_monolith_and_the_new_service_after_the_acl_import` é o teste de paridade: depois da importação, extrato e histórico de nove pares de tenant e conta, incluindo conta inexistente, conta de outro tenant e ids escritos com zeros à esquerda, saem iguais nos dois serviços, e uma transferência com id completado com zeros é repetida pela mesma chave com a mesma resposta no serviço novo e no monolito. Os outros cobrem sombra, escrita não espelhada e atraso, cabeçalho interno, canário, rollback, aposentadoria, falha fechada, plano inválido e o ambiente `Strangler` entregue no repositório.
- `tests/Architecture`: o gateway não conhece o código do monolito nem do serviço novo, e o domínio de Movements não vê o modelo legado.

## O que ainda não foi provado

- Os dois serviços guardam tudo em memória. Nada sobrevive a um restart, e não há teste com banco de verdade nem com concorrência entre réplicas do serviço novo.
- Os serviços de demonstração não têm autenticação. O tenant chega no cabeçalho `X-Tenant-Id`, em que o gateway e os serviços confiam. No resto do lab, o tenant vem de um token validado, e levar o canário para esse mundo exigiria que o gateway lesse o tenant de um token, o que não foi feito.
- A sincronização do legado para o serviço novo é uma importação disparada à mão, não captura de mudanças contínua. Entre duas importações, a sombra acusa divergência, como o teste mostra, mas não existe sincronização automática.
- A gravação de volta é síncrona, então até a aposentadoria a escrita no serviço novo depende da disponibilidade do monolito. A queda entre o monolito gravar e o serviço novo gravar localmente não foi testada. O desenho conta com a repetição pela mesma chave, que o monolito deduplica, mas nenhum teste derruba o processo nesse ponto.
- A sombra só compara leituras. As regras de escrita dos dois lados (formato do valor, saldo insuficiente, chave reutilizada) são comparadas só pelos testes de unidade de cada lado, e não por um teste diferencial que mande o mesmo pedido aos dois.
- A sombra dobra a carga de leitura no outro lado e não tem amostragem. Não houve teste de carga, e as comparações em segundo plano não são drenadas no desligamento do gateway.
- O canário por porcentagem só foi provado em teste de unidade. O teste de integração usa a lista de tenants.
- Foi testado um gateway só. A propagação de um reload para várias réplicas do gateway depende de como a configuração chega a cada uma e não foi testada, embora o balde do canário seja o mesmo em todas.
- As métricas foram verificadas com um `MeterListener` no processo de teste. A exportação para o coletor, um painel e um alerta de divergência não foram feitos.
- Os comandos de `Como rodar` não foram exercitados por teste. O teste do ambiente `Strangler` sobe o gateway com o arquivo entregue, mas com os outros dois serviços em portas livres.
- A escolha da costura pelos contextos delimitados é um argumento de desenho. O código só garante que uma rota pertence a uma costura e que o domínio novo não vê o legado.
