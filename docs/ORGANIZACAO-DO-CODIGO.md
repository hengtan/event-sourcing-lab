# Organização do código: achados

Auditoria somente de leitura feita em 11 de dezembro de 2026. Nada foi refatorado. Cada achado tem o caminho e uma sugestão curta. A ordem é pela confusão que causa em quem chega ao repositório pela primeira vez, como um entrevistador.

## 1. O README não conduz o leitor

- **Dez documentos ficam fora do índice do `README.md`**: `docs/DEMO.md`, `docs/DEPLOY.md`, `docs/DESIGN-REFERENCES.md`, `docs/ENTREVISTA.md`, `docs/HARDENING.md`, `docs/OPERACOES.md`, `docs/ORQUESTRACAO-VS-COREOGRAFIA.md`, `docs/ROADMAP.md`, `docs/SAGA-CHECKOUT.md` e o novo `docs/JOB-FIT-EN.md`. `DEPLOY.md` descreve o laboratório público, que o README cita só numa legenda de figura. Sugestão: incluir as linhas que faltam na tabela "Documentation" e um caminho de leitura de cinco passos no topo ("1. a matriz, 2. `make demo-product`, 3. razão, 4. multi-tenant, 5. agentes").
- **O README tem 152 linhas e mistura quatro papéis**: matriz de prova, diagrama, serviços e seções longas de cadastro e tempo real. As seções "Sign-up and e-mail confirmation" e "Realtime" são detalhe de um serviço e pertencem a `docs/SEGURANCA-IDENTIDADE.md` e `docs/TEMPO-REAL.md`, que já existem. Sugestão: deixar o README em matriz, diagrama, início rápido e índice.
- **`README.md` (inglês) e `README.pt-BR.md` (116 linhas contra 152) divergem em tamanho**, o que indica conteúdo que só existe em uma das versões. Não comparei linha a linha: não verificado.
- **Não há `CLAUDE.md`**, embora o repositório seja trabalhado com agentes. O `AGENTS.md` existe e serve, mas um arquivo de uma linha apontando para ele garante que o Claude Code o leia.

## 2. Documentos duplicados ou desatualizados

- **`docs/RAZAO.md` e `docs/LEDGER.md` falam do mesmo conceito com modelos diferentes.** `RAZAO.md` descreve o razão como projeção dos eventos da conta (`accounts-journal`, 35 linhas). `LEDGER.md` descreve o serviço de razão em Postgres como fonte da verdade (63 linhas). O README lista os dois lado a lado. Sugestão: marcar `RAZAO.md` como "razão derivado, anterior à fase 14" no topo ou fundi-lo.
- **`docs/ROADMAP.md` (fases 0 a 7) está desatualizado.** Diz "Sem load balance, sem cluster, sem Kubernetes por enquanto" e que o CI está "validado como YAML, ainda nao executado no GitHub", e hoje existem k3s e CI executado. `docs/ROADMAP-PRODUTO.md` o substitui em parte. Há dois roteiros e nenhum diz qual vale. Sugestão: uma linha no topo de `ROADMAP.md`: "histórico, ver ROADMAP-PRODUTO".
- **`docs/VAGA-FINTECH.md`** era o terceiro documento desatualizado e foi reescrito junto com este achado.
- **`docs/INTERVIEW-EN.md` contradiz `docs/CARGA.md`**: o primeiro afirma "Performance numbers. None were measured", o segundo traz uma medição.
- **`docs/DEMO.md` (50 linhas) e `docs/DEMO-EN.md` (53 linhas)** são o mesmo roteiro em dois idiomas, com paridade não verificada. O mesmo vale para `ENTREVISTA.md` (94 linhas, português) e `INTERVIEW-EN.md` (71 linhas, inglês): o inglês é mais curto e os dois não são traduções um do outro.
- **Quatro documentos sobre autenticação e segurança web**: `docs/AUTENTICACAO.md` (62), `docs/SEGURANCA-IDENTIDADE.md` (207), `docs/SEGURANCA-WEB.md` (78), `docs/BFF.md` (133). Sem um mapa de qual cobre o quê. Sugestão: uma tabela de três linhas no topo de `AUTENTICACAO.md`.
- **Três documentos de design**: `docs/DESIGN.md` (guia de design da documentação), `docs/FRONT-DESIGN.md` (diz que "o front não é um app de banco", o que o roadmap de produto contradiz) e `docs/DESIGN-REFERENCES.md`. Mais `PRODUCT.md` na raiz, que declara o produto. A frase de `FRONT-DESIGN.md` está velha.
- **Sprawl geral**: 41 arquivos em `docs/`, mais `docs-site/` (portal Docusaurus com `content/pt-BR` e `content/en`) e `docs/diagramas` com `hashes.json`. O mesmo conteúdo existe em `docs/` e no portal, sem uma fonte declarada. Não verifiquei qual é gerado de qual: não verificado.

## 3. Arquivos mortos ou fora de lugar

- **`scripts/load/load.mjs.bak`** está versionado ao lado de `load.mjs`. É cópia de segurança, não deve estar no git.
- **`docs/prototype/index.html`** é um protótipo estático, sem referência no README nem em outro documento. Não verifiquei se ainda reflete o console: não verificado.
- **`assets/prompts/IMAGENS.md`** são prompts de imagem em uma pasta de recursos, sem relação com o código.
- **Pastas de build locais** `clients/web/dist`, `clients/web/test-results`, `docs-site/build`: não estão versionadas (conferido com `git ls-files`), então só poluem a árvore local. O `.gitignore` as cobre.
- **`src/BuildingBlocks/*/bin` e `obj`** existem localmente e não estão versionados, correto.

## 4. Nomes inconsistentes

- **Idioma dos nomes de arquivos em `docs/`**: português (`RAZAO`, `ENTREGA`, `MENSAGERIA`, `CARGA`), inglês (`LEDGER`, `DEPLOY`, `HARDENING`, `DESIGN`, `BFF`) e mistura (`DEMO` e `DEMO-EN`, `ROADMAP` e `ROADMAP-PRODUTO`). A regra implícita parece ser "português, exceto quando o termo é técnico", mas `LEDGER` e `RAZAO` mostram que não é seguida.
- **Mesmo conceito, dois nomes no código**: o serviço é "Ledger" no código e nos documentos novos, "Razão" nos antigos. O console fala "razão".
- **Pastas de serviço**: `src/Services/Checkout` guarda seis serviços (`Lab.Orders`, `Lab.Inventory`, `Lab.Payments`, `Lab.Invoices`, `Lab.Notifications`, `Lab.Antifraud`) com um `Dockerfile` único escolhido por argumento, enquanto os outros serviços têm projetos `.Api`, `.Application`, `.Domain` e `.Infrastructure` (Accounts, Ledger) ou `.Host` e `.Contracts` (Transfers, Identity). Três formas de dividir um serviço. O teste de arquitetura trata isso, mas quem lê a árvore não tem como adivinhar.
- **Sufixos `Api` e `Host`** para a mesma coisa: `Lab.Accounts.Api`, `Lab.Ledger.Api`, `Lab.AgentTools.Api` contra `Lab.Transfers.Host`, `Lab.Orders.Host`, `Lab.Identity.Host`, `Lab.Bff.Host`.
- **Pacotes de teste**: `tests/Unit/Lab.BuildingBlocks.Tests` concentra o teste de muitas bibliotecas (por exemplo `TenancyTests.cs` para `Lab.Tenancy`), enquanto `Lab.Providers` e `Lab.AgentTools` têm projeto próprio. Sem regra de quando separar.

## 5. Arquivos grandes

Maiores arquivos de produção em `src` (linhas): `src/Services/Identity/Lab.Identity/IdentityService.cs` 380, `src/Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs` 334, `src/Services/Transfers/Lab.Transfers.Host/TransfersService.cs` 318, `src/Services/Ledger/Lab.Ledger.Application/Handlers.cs` 238, `src/Services/Ledger/Lab.Ledger.Api/LedgerEndpoints.cs` 230. Nenhum é grande demais, mas `IdentityService.cs` junta cadastro, confirmação de e-mail, sessão e emissão de token, e `AccountEndpoints.cs` mistura rotas de escrita, leitura e fluxo em tempo real.

Maiores arquivos de teste: `tests/Integration/Lab.Identity.IntegrationTests/EmailConfirmationHttpTests.cs` 707, `tests/Unit/Lab.Ledger.Tests/ReconciliationTests.cs` 483, `tests/Integration/Lab.Identity.IntegrationTests/RefreshTests.cs` 454. O primeiro merece ser dividido por cenário.

## 6. Conceitos duplicados no código

- **Duas máquinas de tenant**: `TenantCatalog` (configuração por tenant) é lido por Accounts e Identity, e o Ledger tem a própria regra de tenant embutida no nome da conta (`AccountCode.Of`) sem consultar o catálogo. Duas fontes de "o que um tenant pode fazer". É também um buraco funcional (ver o item 3 de [VAGA-FINTECH.md](VAGA-FINTECH.md)).
- **Dois mecanismos de limite**: o limitador por chamador em `Lab.Web/RateLimiting.cs` e o bulkhead em `Lab.Web/WriteCapacity.cs` usam a mesma noção de "escrita" (`LabRateLimiting.IsWrite`) mas são configurados por chaves diferentes (`RateLimit:*` e `Capacity:*`). Está coerente, só vale uma tabela única de configuração.
- **Duas portas de banco**: `Lab.Banking` (saída de dinheiro, singleton) e `Lab.Providers` (KYC, agregação, pagamento) são o mesmo padrão de porta com adaptador, em bibliotecas diferentes, com exceções neutras próprias em cada uma (`BankRejectedException` contra `ProviderExceptions.cs`). Poderiam compartilhar a base de erros.
- **Dois emissores de identidade**: o interno e o Keycloak, aceitos juntos. Isto é uma decisão documentada em [MULTITENANCY.md](MULTITENANCY.md), mas o código de escolha por `iss` está em `Lab.Auth` e o de emissão em `Lab.Identity`, sem um documento que ligue os dois.
- **Mensageria**: `Lab.Messaging`, `Lab.Broker`, `Lab.Kafka`, `Lab.ServiceBus.Simulated`, `Lab.Choreography`, `Lab.InMemory`. Seis projetos para um assunto, com `Lab.InMemory` guardando também o armazenamento de sagas e de eventos, que nada têm de mensageria. O nome `Lab.InMemory` esconde o conteúdo.

## 7. O que está bem organizado

- Dependências entre camadas travadas por 29 testes de arquitetura.
- `AGENTS.md`, `docs/REVIEW-RULES.md` e `docs/AGENTES.md` formam um conjunto coerente.
- A matriz "provado, simulado, não provado" no README é o ponto mais forte para um entrevistador.
- `.gitignore` e a varredura de segredos mantêm lixo e credenciais fora do repositório.
