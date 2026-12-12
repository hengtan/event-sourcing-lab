# AGENTS.md

Regras para qualquer agente de IA (Claude, Codex ou outro) que altere este repositório. Valem também para quem revisa o que o agente escreveu.

## Antes de mexer

- Leia o `README.md` e o `docs/ARQUITETURA.md`. As dependências entre camadas estão travadas por teste em `tests/Architecture`. Se um teste de arquitetura quebra, o desenho está errado, não o teste.
- Mudança pequena e uma coisa por vez. Não reformate arquivos que você não precisa tocar.

## Como compilar e testar

```bash
dotnet build EventSourcingLab.sln -warnaserror
dotnet test EventSourcingLab.sln --nologo
```

- O build trata aviso como erro. Não suprima aviso para fazer passar: corrija a causa.
- Testes que dependem de EventStoreDB, Mongo, Postgres ou Kafka se pulam sozinhos quando a infraestrutura não está de pé. Um teste pulado não é um teste aprovado: diga qual foi pulado.
- Só afirme que algo funciona depois de rodar o teste que o prova. Se não rodou, diga que não rodou.

## Regras de dinheiro (não negociáveis)

- Valores monetários são `long` em unidade menor (centavos, pence). Nunca `double`, `float` nem `decimal` para saldo.
- Todo lançamento do razão soma zero. Quem cria `Journal` usa `Journal.Create`, que recusa o desbalanceado.
- Toda escrita que move dinheiro é idempotente: recebe `Idempotency-Key` e repetir não repete o efeito.
- O razão e o stream de eventos só crescem. Corrigir um erro é um lançamento novo que compensa, nunca editar nem apagar.
- Todo dado, comando e evento carrega o tenant. Uma consulta sem filtro de tenant é um defeito.

## Segurança

- Nenhum segredo no código, no teste, no log nem na mensagem de commit. Valores vêm de variável de ambiente (`.env`, que está no `.gitignore`).
- `scripts/secret-scan.sh --all` precisa passar. O gancho de pré-commit roda a mesma varredura nos arquivos em stage. Ative com `make hooks`.
- Não registre e-mail, documento, token nem saldo em log ou em atributo de trace.
- Não desligue autenticação, validação de assinatura de webhook ou checagem de tenant para um teste passar. Use o token de teste.
- Ferramentas dadas a agentes (`Lab.AgentTools`) são somente leitura, com escopo mínimo e auditadas. Uma ferramenta nova que escreve exige decisão explícita do dono, não entra por conveniência.

## Estilo

- Sem comentários de linha no código. O nome do tipo e do método explicam; o porquê vai no `docs/`. Comentário de documentação XML só onde a regra de negócio não é óbvia.
- Sem travessão longo nos textos, nos docs nem nas mensagens de commit.
- Contratos em `contracts/openapi/` e tipos em `clients/typescript/src/generated/` são gerados: rode `make openapi` e `make client`, nunca edite à mão.
- Arquivos de teste ficam em `tests/`, nunca em `src/`.

## Documentação: duas edições

- Toda mudança de comportamento ou de arquitetura atualiza os docs de estudo (`docs/` em pt-BR e o espelho em inglês) **e** a página pública cujas fontes mudaram (`docs-public/content/en` e `pt`, um arquivo por idioma, mesmos ids e mesmas fontes).
- Cada página pública declara `sources:` com arquivos do repositório. O CI falha quando uma fonte muda e a página não foi reconhecida de novo. Leia a página nos dois idiomas, edite se preciso, depois rode `make docs-public-ack`.
- `make docs-public` gera o site público, `make docs-public-check` roda a checagem de fontes e os testes, `make docs-study` abre a edição de estudo (Docusaurus). A edição pública não cita empresa, vaga, preparo de entrevista, credencial nem número sem fonte.

## Commits

- Mensagem no imperativo, em inglês, dizendo o que mudou e por quê.
- Commit sai no nome de quem pediu o trabalho. Sem linha de coautoria.
- Nunca faça push de segredo, de `.env` nem de dados de `infra/data/`.

## Quando parar e perguntar

- A tarefa pede apagar dados, reescrever histórico do git ou mexer em segredo.
- Um teste só passa se você enfraquecer uma regra deste arquivo.
- Você descobriu que uma garantia documentada não existe. Registre em `docs/` e avise, não esconda.
