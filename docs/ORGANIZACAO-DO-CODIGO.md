# Organização do código: achados

Este documento lista o que confunde quem chega ao repositório pela primeira vez, como alguém avaliando o projeto, com o caminho de cada achado e uma sugestão curta. É o resultado de uma auditoria somente de leitura feita em 11 de dezembro de 2026, em que nada foi refatorado, e os achados estão ordenados pela confusão que causam.

## 1. O README não conduz o leitor

- Oito documentos ficam fora do índice do `README.md`: `docs/DEMO.md`, `docs/DEPLOY.md`, `docs/DESIGN-REFERENCES.md`, `docs/HARDENING.md`, `docs/OPERACOES.md`, `docs/ORQUESTRACAO-VS-COREOGRAFIA.md`, `docs/ROADMAP.md` e `docs/SAGA-CHECKOUT.md`. O `DEPLOY.md` descreve o laboratório público, que o README cita só numa legenda de figura. A sugestão é incluir as linhas que faltam na tabela "Documentation" e pôr no topo um caminho de leitura de cinco passos ("1. a matriz, 2. `make demo-product`, 3. razão, 4. multi-tenant, 5. agentes").
- O README tem 152 linhas e mistura quatro papéis: matriz de prova, diagrama, serviços e seções longas de cadastro e tempo real. As seções "Sign-up and e-mail confirmation" e "Realtime" são detalhe de um serviço e pertencem a `docs/SEGURANCA-IDENTIDADE.md` e `docs/TEMPO-REAL.md`, que já existem. A sugestão é deixar no README só a matriz, o diagrama, o início rápido e o índice.
- O `README.md` (inglês) e o `README.pt-BR.md` divergem em tamanho (152 linhas contra 116), o que indica conteúdo que só existe numa das versões. Não comparei linha a linha, então isso não foi verificado.
- Não há `CLAUDE.md`, embora o repositório seja trabalhado com agentes. O `AGENTS.md` existe e serve, mas um arquivo de uma linha apontando para ele garante que o Claude Code o leia.

## 2. Documentos duplicados ou desatualizados

- O `docs/RAZAO.md` e o `docs/LEDGER.md` falam do mesmo conceito com modelos diferentes. O `RAZAO.md` descreve o razão como projeção dos eventos da conta (`accounts-journal`, 35 linhas), enquanto o `LEDGER.md` descreve o serviço de razão em Postgres como fonte da verdade (63 linhas), e o README lista os dois lado a lado. A sugestão é marcar no topo do `RAZAO.md` que ele é o "razão derivado, anterior à fase 14", ou fundir os dois.
- O `docs/ROADMAP.md` (fases 0 a 7) está desatualizado. Ele diz "Sem load balance, sem cluster, sem Kubernetes por enquanto" e que o CI está "validado como YAML, ainda nao executado no GitHub", quando hoje existem k3s e CI executado. O `docs/ROADMAP-PRODUTO.md` o substitui em parte, ou seja, há dois roteiros e nenhum diz qual vale. A sugestão é uma linha no topo do `ROADMAP.md`: "histórico, ver ROADMAP-PRODUTO".
- O `docs/DEMO.md` (50 linhas) e o `docs/DEMO-EN.md` (53 linhas) são o mesmo roteiro em dois idiomas, e a paridade entre eles não foi verificada.
- Há quatro documentos sobre autenticação e segurança web, `docs/AUTENTICACAO.md` (62), `docs/SEGURANCA-IDENTIDADE.md` (207), `docs/SEGURANCA-WEB.md` (78) e `docs/BFF.md` (133), sem um mapa de qual cobre o quê. A sugestão é uma tabela de três linhas no topo do `AUTENTICACAO.md`.
- Há três documentos de design: o `docs/DESIGN.md` (guia de design da documentação), o `docs/FRONT-DESIGN.md` (que diz que "o front não é um app de banco", o que o roadmap de produto contradiz) e o `docs/DESIGN-REFERENCES.md`, além do `PRODUCT.md` na raiz, que declara o produto. A frase do `FRONT-DESIGN.md` está velha.
- Há também um espalhamento geral: 41 arquivos em `docs/`, mais o `docs-site/` (portal Docusaurus com `content/pt-BR` e `content/en`) e o `docs/diagramas` com `hashes.json`. O mesmo conteúdo existe em `docs/` e no portal, sem uma fonte declarada. Não verifiquei qual é gerado de qual, então isso não foi verificado.

## 3. Arquivos mortos ou fora de lugar

- O `scripts/load/load.mjs.bak` foi removido do git (era uma cópia de segurança sem referência).
- O `docs/prototype/index.html` é um protótipo estático, sem referência no README nem em outro documento. Não verifiquei se ele ainda reflete o console, então isso não foi verificado.
- O `assets/prompts/IMAGENS.md` guarda prompts de imagem numa pasta de recursos, sem relação com o código.
- As pastas de build locais `clients/web/dist`, `clients/web/test-results` e `docs-site/build` não estão versionadas (conferido com `git ls-files`), então só poluem a árvore local. O `.gitignore` as cobre.
- As pastas `src/BuildingBlocks/*/bin` e `obj` existem localmente e não estão versionadas, o que está correto.

## 4. Nomes inconsistentes

- Os nomes de arquivos em `docs/` misturam idiomas: português (`RAZAO`, `ENTREGA`, `MENSAGERIA`, `CARGA`), inglês (`LEDGER`, `DEPLOY`, `HARDENING`, `DESIGN`, `BFF`) e os dois juntos (`DEMO` e `DEMO-EN`, `ROADMAP` e `ROADMAP-PRODUTO`). A regra implícita parece ser "português, exceto quando o termo é técnico", mas `LEDGER` e `RAZAO` mostram que ela não é seguida.
- O mesmo conceito tem dois nomes: o serviço é "Ledger" no código e nos documentos novos, e "Razão" nos antigos. O console fala "razão".
- As pastas de serviço seguem três formas de dividir um serviço. O `src/Services/Checkout` guarda seis serviços (`Lab.Orders`, `Lab.Inventory`, `Lab.Payments`, `Lab.Invoices`, `Lab.Notifications`, `Lab.Antifraud`) com um `Dockerfile` único escolhido por argumento, enquanto os outros têm projetos `.Api`, `.Application`, `.Domain` e `.Infrastructure` (Accounts, Ledger) ou `.Host` e `.Contracts` (Transfers, Identity). O teste de arquitetura trata isso, mas quem lê a árvore não tem como adivinhar.
- Os sufixos `Api` e `Host` nomeiam a mesma coisa: `Lab.Accounts.Api`, `Lab.Ledger.Api` e `Lab.AgentTools.Api` contra `Lab.Transfers.Host`, `Lab.Orders.Host`, `Lab.Identity.Host` e `Lab.Bff.Host`.
- Nos pacotes de teste, o `tests/Unit/Lab.BuildingBlocks.Tests` concentra o teste de muitas bibliotecas (por exemplo, `TenancyTests.cs` para `Lab.Tenancy`), enquanto `Lab.Providers` e `Lab.AgentTools` têm projeto próprio, sem regra de quando separar.

## 5. Arquivos grandes

Os maiores arquivos de produção em `src` (em linhas) são `src/Services/Identity/Lab.Identity/IdentityService.cs` 380, `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` 334, `src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` 318, `src/Services/Ledger/Lab.Ledger.Application/Handlers.cs` 238 e `src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs` 230. Nenhum é grande demais, mas o `IdentityService.cs` junta cadastro, confirmação de e-mail, sessão e emissão de token, e o `AccountEndpoints.cs` mistura rotas de escrita, leitura e fluxo em tempo real.

Entre os arquivos de teste, os maiores são `tests/Integration/Lab.Identity.IntegrationTests/EmailConfirmationHttpTests.cs` 707, `tests/Unit/Lab.Ledger.Tests/ReconciliationTests.cs` 483 e `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` 454. O primeiro merece ser dividido por cenário.

## 6. Conceitos duplicados no código

- Existem duas máquinas de tenant. O `TenantCatalog` (configuração por tenant) é lido por Accounts e Identity, enquanto o Ledger tem a própria regra de tenant embutida no nome da conta (`AccountCode.Of`), sem consultar o catálogo. São duas fontes de "o que um tenant pode fazer", e isso também é um buraco funcional.
- Existem dois mecanismos de limite. O limitador por chamador em `Lab.Web/RateLimiting.cs` e o bulkhead em `Lab.Web/WriteCapacity.cs` usam a mesma noção de "escrita" (`LabRateLimiting.IsWrite`), mas são configurados por chaves diferentes (`RateLimit:*` e `Capacity:*`). O conjunto está coerente, só vale uma tabela única de configuração.
- Existem duas portas de banco. O `Lab.Banking` (saída de dinheiro, singleton) e o `Lab.Providers` (KYC, agregação, pagamento) seguem o mesmo padrão de porta com adaptador, em bibliotecas diferentes, cada uma com as próprias exceções neutras (`BankRejectedException` contra `ProviderExceptions.cs`). Elas poderiam compartilhar a base de erros.
- Existem dois emissores de identidade, o interno e o Keycloak, aceitos juntos. Isso é uma decisão documentada em [MULTITENANCY.md](MULTITENANCY.md), mas o código que escolhe pelo `iss` está em `Lab.Auth` e o de emissão em `Lab.Identity`, sem um documento que ligue os dois.
- A mensageria se espalha por `Lab.Messaging`, `Lab.Broker`, `Lab.Kafka`, `Lab.ServiceBus.Simulated`, `Lab.Choreography` e `Lab.InMemory`. São seis projetos para um assunto, e o `Lab.InMemory` guarda também o armazenamento de sagas e de eventos, que nada têm de mensageria, ou seja, o nome esconde o conteúdo.

## 7. O que está bem organizado

- As dependências entre camadas estão travadas por 29 testes de arquitetura.
- O `AGENTS.md`, o `docs/REVIEW-RULES.md` e o `docs/AGENTES.md` formam um conjunto coerente.
- A matriz "provado, simulado, não provado" no README é o ponto mais forte para quem avalia o projeto.
- O `.gitignore` e a varredura de segredos mantêm lixo e credenciais fora do repositório.
