# Agentes de IA: regras, ferramentas e auditoria

Esta página junta três coisas: as **regras** que um agente segue quando escreve código neste repositório, as **barreiras** que impedem um segredo de entrar e as **ferramentas** que um agente usa para consultar o razão sem poder alterá-lo.

## Regras para quem escreve código

| Arquivo | Para quem | O que traz |
|---|---|---|
| [AGENTS.md](../AGENTS.md) | o agente que altera o repositório | como compilar e testar, regras de dinheiro, segurança, estilo, commits, quando parar e perguntar |
| [REVIEW-RULES.md](REVIEW-RULES.md) | quem revisa, humano ou agente | 10 regras que bloqueiam, e as que pedem justificativa, cada uma com o comando que verifica |

## Barreiras contra segredo

- O `scripts/secret-scan.sh --staged|--all` procura 14 padrões: chave privada, chaves de nuvem e de pagamento, tokens do GitHub e do Slack, cadeia de conexão com chave, JWT e atribuição de credencial longa entre aspas.
- O **gancho de pré-commit** (`.githooks/pre-commit`) roda a varredura nos arquivos em stage, recusa o commit em que a fonte de uma página pública mudou sem a página ser reconhecida (`scripts/docs-check.sh --staged`) e confere o formato com `dotnet format`. Para ativar, rode `make hooks`.
- No **CI**, o primeiro passo do job `guardrails` roda `--all`, e o job que constrói e publica as imagens espera por ele. Um segredo que passe pelo gancho (ou por quem o desligou) para na integração antes de qualquer imagem ser publicada, como explica o [PIPELINE-DE-CI.md](PIPELINE-DE-CI.md).
- Valores de desenvolvimento curtos como `lab` não disparam, porque não são credenciais. O que dispara é a forma de um segredo de verdade.

## Ferramentas para agentes: servidor MCP somente leitura

O serviço `Lab.AgentTools.Api` (porta 5092, `make up-agents`) fala o protocolo MCP sobre HTTP, em `POST /mcp`, com JSON-RPC.

| Ferramenta | Escopo exigido | O que devolve |
|---|---|---|
| `get_wallet_balance` | `ledger:balance:read` | saldo da carteira de um cliente |
| `get_wallet_statement` | `ledger:statement:read` | lançamentos que compõem a carteira |
| `get_trial_balance` | `ledger:reconciliation:read` | se o razão do tenant fecha, e o saldo de cada conta |
| `get_ops_summary` | `ledger:reconciliation:read` | quantos itens de conciliação e operações estão abertos |
| `explain_divergence` | `ledger:reconciliation:read` | uma divergência entre razão e banco reconstruída numa data ou revisão, com o lançamento ou a falta dele, a linha do banco e a causa provável, com limites e máscara ([EXPLICAR-DIVERGENCIA.md](EXPLICAR-DIVERGENCIA.md)) |

### Como o acesso é restrito

1. Quem entrega o token é uma pessoa. Um operador do tenant chama `POST /agent-tokens` com o agente, o tenant, os escopos e a duração, e o serviço recusa escopo desconhecido, escopo vazio, duração maior que 60 minutos e o operador que tenta emitir para outro tenant.
2. O token do agente não vale em outro lugar. Ele tem audiência própria (`lab-agent`) e papel `agent`, por isso os demais serviços o recusam, e o `/mcp` recusa qualquer token de plataforma (cliente, serviço, operador ou administrador).
3. O tenant vem do token. Nenhuma ferramenta usa tenant de argumento, então um agente do tenant `us` não consegue pedir dados do `uk`, nem passando o campo escondido. A `explain_divergence` vai além e nega a chamada que traz um tenant diferente do token.
4. A lista de ferramentas mostra só o que o escopo permite. Quem chama mesmo assim, sem escopo, recebe `forbidden`, e a chamada não chega ao Ledger.
5. Tudo é só leitura. Todas as ferramentas começam com `get_` ou `explain_` e declaram `readOnlyHint`, e o leitor do Ledger passa por um filtro que lança exceção em qualquer método que não seja GET, antes de a requisição sair do processo. Um teste de arquitetura (`ReadOnlyRules`) lê o IL da `explain_divergence`, do leitor e do servidor e falha se algum caminho alcançar um método HTTP de escrita.
6. O serviço não sobe sem chave de assinatura. Sem `Auth:SigningKey`, ele falha na inicialização em vez de abrir sem autenticação.

### Auditoria

Toda requisição deixa uma entrada com quem chamou (agente ou operador), de qual tenant, qual método e ferramenta, com quais argumentos, qual desfecho (`ok`, `denied`, `error`) e o motivo. Uma tentativa sem token entra como `anonymous`, e a emissão de token também fica registrada.

As entradas formam uma cadeia em que cada uma guarda o hash da anterior. Assim, alterar, remover ou trocar a ordem de uma entrada quebra a verificação (`GET /agent-audit` devolve `chainIntact`). O registro vai para `/data/audit.jsonl`, num volume, e a cadeia continua depois de um reinício.

O resultado da ferramenta (o saldo, por exemplo) **não** é gravado, só o tamanho dele. Dessa forma o registro diz quem olhou o quê sem virar uma segunda cópia do dado.

## O que os testes provam

- Os **57 testes unitários** cobrem o protocolo (inicialização, notificação sem resposta, erro de parse, método desconhecido), o filtro de ferramentas por escopo, o tenant sempre vindo do token, argumentos inválidos recusados antes do Ledger, falha do Ledger sem vazar interno, uma entrada por requisição, as três formas de adulterar a cadeia, o arquivo reaberto, token expirado, chave errada, audiência errada e o scanner de segredos contra arquivos de verdade num repositório temporário. Outros 25 cobrem a `explain_divergence`: a causa provável de cada tipo de divergência, a máscara, o tenant, os limites e a auditoria.
- Nos **17 testes de ponta a ponta**, o serviço lê de um Ledger real, em processo e com autenticação ligada. O agente com escopo lê um saldo de verdade e a chamada fica na auditoria, enquanto o agente sem escopo é recusado e o Ledger não recebe requisição nenhuma. O agente do outro tenant lê zero, e não o dinheiro do `uk`. As cinco ferramentas só emitem GET, a `explain_divergence` lê o Ledger real e responde `not_found` para um item que o tenant não vê, o leitor se recusa a escrever, nenhum token de plataforma entra no `/mcp` e o token do agente não entra no Ledger.
- Nos testes de **mutação**, remover a checagem de escopo derruba o teste de escopo, e permitir qualquer método HTTP derruba o do leitor. As duas mutações foram feitas e revertidas.
- **Em container**, o serviço subiu contra o Ledger em container. O saldo de 77,77 voltou, a chamada sem escopo foi negada, as chamadas sem token e com token de operador deram 401, e as 8 entradas sobreviveram a um reinício com a cadeia íntegra.

## O que não está provado

- Não houve teste com um cliente MCP de verdade. O protocolo foi implementado à mão, só no subconjunto necessário (`initialize`, `ping`, `tools/list`, `tools/call`, notificações). Não há sessão, SSE, lote, recursos nem prompts, e não testei com o Claude Code nem com outro cliente.
- A cadeia denuncia edição, mas não a impede. Quem consegue reescrever o arquivo inteiro e recalcular todos os hashes não é detectado, e para isso faltaria ancorar o último hash fora do serviço ou gravar num armazenamento que não permite alteração.
- O token não é revogável: ele vale até expirar, no máximo 60 minutos, e não há lista de revogação.
- O serviço usa o papel de operador por dentro. Para ler o resumo de operações e o balancete, ele emite, a cada chamada, um token de operador de 1 minuto limitado ao tenant. O que impede esse token de escrever é o filtro de GET, e não o papel, então uma falha nesse filtro daria ao serviço mais poder do que o desenho quer. Um papel de leitura próprio no Ledger seria mais seguro.
- Não há limite de taxa nem proteção contra um agente que pergunta sem parar.
- O dado sai do seu controle. O que a ferramenta devolve vai para o contexto do modelo, e como saldo e extrato são dado financeiro de cliente, a decisão de enviá-los a um provedor de modelo é do dono.
- O scanner é de padrões, mais simples que o gitleaks, e não varre o histórico do git. Ou seja, ele pega a forma de um segredo, não um segredo qualquer.
- O gancho só vale onde `make hooks` foi rodado, e por isso o CI é a rede de segurança.
- A varredura já deixou passar o que deveria recusar. Com `pipefail` ligado, o `grep` de um arquivo com milhares de ocorrências morria quando o `head -1` fechava o pipe, e o script lia essa saída como nada encontrado, então um arquivo com 20.000 linhas no formato de chave saía como limpo, no gancho e no CI. No macOS, um conteúdo que não é UTF-8 válido também escapava, porque o `grep` de lá para de casar depois de um byte inválido. Os dois casos hoje são recusados, e os testes `A_file_with_thousands_of_hits_is_refused_like_a_file_with_one` e `Content_that_is_not_valid_text_is_scanned_all_the_same`, em `tests/Unit/Lab.AgentTools.Tests/SecretScanTests.cs`, falham se o defeito voltar. O histórico do git anterior à correção não foi varrido de novo. No modo `--staged`, um arquivo posto em stage e depois apagado do disco também era pulado, porque o script conferia a árvore de trabalho e não o índice, que é o que vai para o commit. Hoje o modo `--staged` lê o índice sempre, e o teste `A_file_staged_and_then_deleted_from_disk_is_read_from_the_index` falha se a conferência voltar.
- As regras de revisão são um texto, e nada verifica sozinho que um revisor as aplicou. Só o que tem comando (testes de arquitetura, scanner, contratos) é imposto de verdade.
