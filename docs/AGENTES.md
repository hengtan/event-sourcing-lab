# Agentes de IA: regras, ferramentas e auditoria

Três coisas se juntam aqui: as **regras** que um agente segue quando escreve código neste repositório, as **barreiras** que impedem um segredo de entrar, e as **ferramentas** que um agente usa para consultar o razão sem poder alterá-lo.

## Regras para quem escreve código

| Arquivo | Para quem | O que traz |
|---|---|---|
| [AGENTS.md](../AGENTS.md) | o agente que altera o repositório | como compilar e testar, regras de dinheiro, segurança, estilo, commits, quando parar e perguntar |
| [REVIEW-RULES.md](REVIEW-RULES.md) | quem revisa, humano ou agente | 10 regras que bloqueiam, e as que pedem justificativa, cada uma com o comando que verifica |

## Barreiras contra segredo

- `scripts/secret-scan.sh --staged|--all` procura 14 padrões: chave privada, chaves de nuvem e de pagamento, tokens do GitHub e do Slack, cadeia de conexão com chave, JWT e atribuição de credencial longa entre aspas.
- **Gancho de pré-commit** (`.githooks/pre-commit`): roda a varredura nos arquivos em stage e confere o formato com `dotnet format`. Ative com `make hooks`.
- **CI**: o primeiro passo do job `build-and-unit` roda `--all`. Um segredo que passe pelo gancho (ou por quem o desligou) para na integração.
- Valores de desenvolvimento curtos como `lab` não disparam, porque não são credenciais. O que dispara é a forma de um segredo de verdade.

## Ferramentas para agentes: servidor MCP somente leitura

Serviço `Lab.AgentTools.Api` (porta 5092, `make up-agents`). Fala o protocolo MCP sobre HTTP, em `POST /mcp`, com JSON-RPC.

| Ferramenta | Escopo exigido | O que devolve |
|---|---|---|
| `get_wallet_balance` | `ledger:balance:read` | saldo da carteira de um cliente |
| `get_wallet_statement` | `ledger:statement:read` | lançamentos que compõem a carteira |
| `get_trial_balance` | `ledger:reconciliation:read` | se o razão do tenant fecha, e o saldo de cada conta |
| `get_ops_summary` | `ledger:reconciliation:read` | quantos itens de conciliação e operações estão abertos |

### Como o acesso é restrito

1. **Quem entrega o token é uma pessoa.** Um operador do tenant chama `POST /agent-tokens` com o agente, o tenant, os escopos e a duração. O serviço recusa escopo desconhecido, escopo vazio e duração maior que 60 minutos, e recusa o operador que tenta emitir para outro tenant.
2. **O token do agente não vale em outro lugar.** Ele tem audiência própria (`lab-agent`) e papel `agent`. Os demais serviços o recusam, e o `/mcp` recusa qualquer token de plataforma (cliente, serviço, operador ou administrador).
3. **O tenant vem do token.** Nenhuma ferramenta recebe tenant como argumento, então um agente do tenant `us` não consegue pedir dados do `uk`, nem passando o campo escondido.
4. **A lista de ferramentas mostra só o que o escopo permite.** Chamar mesmo assim, sem escopo, devolve `forbidden` e não chega ao Ledger.
5. **Só lê.** Todas as ferramentas começam com `get_` e declaram `readOnlyHint`. O leitor do Ledger passa por um filtro que lança exceção em qualquer método que não seja GET, antes de a requisição sair do processo.
6. **O serviço não sobe sem chave de assinatura.** Sem `Auth:SigningKey` ele falha na inicialização, em vez de abrir sem autenticação.

### Auditoria

Toda requisição deixa uma entrada: quem (agente ou operador), de qual tenant, qual método e ferramenta, com quais argumentos, qual desfecho (`ok`, `denied`, `error`) e o motivo. Tentativa sem token entra como `anonymous`. A emissão de token também entra.

As entradas formam uma cadeia: cada uma guarda o hash da anterior. Alterar, remover ou trocar a ordem de uma entrada quebra a verificação (`GET /agent-audit` devolve `chainIntact`). O registro vai para `/data/audit.jsonl`, num volume, e a cadeia continua depois de um reinício.

O resultado da ferramenta (o saldo, por exemplo) **não** é gravado, só o tamanho. O registro diz quem olhou o quê, sem virar uma segunda cópia do dado.

## O que os testes provam

- **Unitários (32):** o protocolo (inicialização, notificação sem resposta, erro de parse, método desconhecido), o filtro de ferramentas por escopo, o tenant sempre vindo do token, argumentos inválidos recusados antes do Ledger, falha do Ledger sem vazar interno, uma entrada por requisição, as três formas de adulterar a cadeia, o arquivo reaberto, token expirado, chave errada, audiência errada, e o scanner de segredos contra arquivos de verdade num repositório temporário.
- **Ponta a ponta (15):** o serviço lê de um Ledger real, em processo e com autenticação ligada. O agente com escopo lê um saldo de verdade e a chamada fica na auditoria. O agente sem escopo é recusado, e o Ledger não recebe requisição nenhuma. O agente do outro tenant lê zero, não o dinheiro do `uk`. As quatro ferramentas só emitem GET. O leitor se recusa a escrever. Nenhum token de plataforma entra no `/mcp`, e o token do agente não entra no Ledger.
- **Mutação:** remover a checagem de escopo derruba o teste de escopo, e permitir qualquer método HTTP derruba o do leitor. Os dois foram feitos e revertidos.
- **Em container:** o serviço subiu contra o Ledger em container. O saldo de 77,77 voltou, a chamada sem escopo foi negada, sem token e com token de operador deram 401, e as 8 entradas sobreviveram a um reinício com a cadeia íntegra.

## O que não está provado

- **Cliente MCP de verdade.** O protocolo foi implementado à mão, só o subconjunto necessário (`initialize`, `ping`, `tools/list`, `tools/call`, notificações). Não há sessão, SSE, lote, recursos nem prompts, e não testei com o Claude Code nem com outro cliente.
- **A cadeia denuncia edição, não impede.** Quem consegue reescrever o arquivo inteiro e recalcular todos os hashes não é detectado. Para isso faltaria ancorar o último hash fora do serviço, ou gravar em armazenamento que não permite alterar.
- **Token não é revogável.** Vale até expirar, no máximo 60 minutos. Não há lista de revogação.
- **O papel de operador dentro do serviço.** Para ler o resumo de operações e o balancete, o serviço emite, a cada chamada, um token de operador de 1 minuto limitado ao tenant. O que impede esse token de escrever é o filtro de GET, não o papel. Uma falha nesse filtro daria ao serviço mais poder do que o desenho quer. Um papel de leitura próprio no Ledger seria mais seguro.
- **Sem limite de taxa** nem proteção contra um agente que pergunta sem parar.
- **O dado sai do seu controle.** O que a ferramenta devolve vai para o contexto do modelo. Saldo e extrato são dado financeiro de cliente, e a decisão de enviá-los a um provedor de modelo é do dono.
- **O scanner é de padrões**, mais simples que o gitleaks, e não varre o histórico do git. Ele pega a forma de um segredo, não um segredo qualquer.
- **O gancho só vale onde `make hooks` foi rodado.** O CI é a rede de segurança.
- **As regras de revisão são um texto.** Nada verifica sozinho que um revisor as aplicou. Só o que tem comando (testes de arquitetura, scanner, contratos) é imposto de verdade.
