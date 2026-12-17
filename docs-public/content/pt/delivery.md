---
title: Do commit à produção
lead: Acompanhe uma mudança do commit até a demo pública, veja que portão barra o quê, como uma release ruim volta sozinha e que partes ainda esperam a primeira execução de verdade.
sources:
  - docs/en/CI-PIPELINE.md
  - docs/PIPELINE-DE-CI.md
  - docs/DEPLOY.md
  - .github/workflows/deploy.yml
  - scripts/cd-deploy.sh
  - scripts/vps/deploy-hook
  - docs/diagramas/fontes/delivery-pipeline.json
  - docs/diagramas/fontes/delivery-deploy.json
links:
  - Pipeline de CI em inglês | repo:docs/en/CI-PIPELINE.md
  - Pipeline de CI em português | repo:docs/PIPELINE-DE-CI.md
  - Guia de deploy em inglês | repo:docs-site/translations/en/deploy.md
  - Guia de deploy em português | repo:docs/DEPLOY.md
  - Decisões | decisions
  - Falhas | failures
---
Com esta página você entende como uma mudança mesclada chega à demo pública e que garantia cada passo acrescenta. Em resumo: cada imagem é construída uma vez por commit, os testes rodam contra esses mesmos digests, um passo de promoção no `main` registra o que passou e o servidor implanta esse registro sozinho, voltando pelo digest quando a release nova falha no smoke. O deploy automático no fim desse caminho está pronto, mas ainda não foi ligado, e a tabela abaixo diz com precisão o que já rodou e o que só está escrito.

## O que já rodou e o que só está escrito {#status}

Uma página de pipeline só vale o quanto ela é honesta sobre o que de fato executou, por isso aqui vai o estado atual, com o run que prova cada parte quando ele existe.

| Parte | Estado |
|---|---|
| Guardrails, um build por commit, jobs de pilha pelo digest, assinaturas e `ci-ok` | rodam em todo push e pull request |
| Promoção no `main`, com a conferência das assinaturas, a tag `promoted-<commit>` e a release buscada só pelo commit | rodou no `main` no run 49911782714 |
| O hook do servidor, que só aceita `deploy <sha>` e `status` | testado contra um servidor falso no CI, ainda não instalado no servidor |
| Deploy pelo digest no servidor, o smoke e o rollback | testados contra um servidor falso no CI, nunca rodaram contra o servidor |
| O workflow que entrega cada `main` verde | escrito, vigiado por uma guarda e testado, inerte até o dono terminar a preparação única |

Até a primeira execução de verdade, o deploy está pronto, não ligado, e a demo pública pode ficar atrás do `main`.

## O caminho, portão por portão {#path}

@figure delivery-pipeline

Cada portão espera o anterior, então um erro para o run o mais cedo e o mais barato possível. Os guardrails levam segundos e recusam um segredo vazado, um pipeline afrouxado, uma action sem pin ou um workflow de deploy que perdeu alguma regra, antes de existir qualquer imagem. Só depois disso um único bake constrói todas as imagens do commit e as publica como `sha-<commit>`, e todo job que sobe os serviços puxa esses mesmos digests em vez de construir os seus.

O `ci-ok` transforma o grafo inteiro num veredito só: ele fica verde apenas quando todos os jobs antes dele passaram, então um job que falhou, foi cancelado ou pulado não se passa por verde. Num push no `main`, a promoção roda por último, confere que cada digest foi assinado por este workflow para este commit e que o registro da release lista exatamente o que foi testado, e só então marca os digests como `main` e a imagem `release` como `promoted-<commit>`. No run 49911782714 esse grafo inteiro levou cerca de 19 minutos, do push até a release promovida.

## O workflow de deploy {#workflow}

O workflow `deploy` roda quando o `ci` termina no `main`, e o único job dele só segue quando aquele run passou e veio de um push neste repositório. Como a promoção depende de todos os outros jobs, um run verde de push no `main` já é uma release promovida, então não sobra nada a conferir sobre o commit em si. Você também pode dispará-lo à mão a partir do `main`, com um commit opcional.

O job é curto de propósito. Ele lê três secrets do environment `production`, que só o `main` pode usar: a chave de deploy, o host key do servidor e o alvo. Grava a chave e o host key em arquivos que só existem durante aquele passo, manda `deploy <sha>` por SSH com checagem estrita do host key contra o valor fixado e depois pede `status` para confirmar que o servidor roda o commit e o marcou como provado. Cada código de saída do hook vira uma anotação com nome no run, então "rolled back", "on hold" e "not promoted" aparecem como o que são, e não como um número solto.

O workflow tem a higiene que um job ao lado de uma chave de produção precisa. A única action dele é presa pelo SHA do commit, o checkout não guarda token, as permissões são `contents: read`, os valores chegam ao script pelo `env` e nunca por um `${{ }}` dentro dele, e um grupo de concorrência que nunca cancela um run em andamento garante que dois deploys não se sobreponham. Uma guarda no CI falha o build quando qualquer uma dessas regras é afrouxada, e o workflow inteiro fica inerte até a variável `LAB_CD` do repositório valer `on`, então o merge dele não disparou deploy nenhum.

## No servidor {#server}

@figure delivery-deploy

A chave que o workflow guarda é instalada no servidor com um comando forçado, então qualquer coisa que o cliente mande vai para o hook e para mais nenhum lugar. O hook aceita exatamente `deploy` seguido de um commit completo de 40 caracteres, ou `status`, e recusa todo o resto com 64, inclusive um comando encadeado. Num deploy, ele procura o arquivo de HOLD, pega uma trava do kernel, busca o `main` sem credencial e recusa um commit que não esteja nele, pula um commit mais velho que a release do ar, para que um run que termina fora de ordem não volte a produção, e busca sem credencial a imagem da release promovida daquele commit. Um commit que o CI nunca promoveu é recusado com 66.

O deploy em si roda destacado da sessão SSH, a partir do commit que está sendo implantado, então um runner cancelado não o interrompe entre a troca e o rollback. Ele puxa os digests testados, sobe a stack sem construir nada, confere o endurecimento de cada contêiner e roda o smoke público completo contra o endereço público.

## Rollback pelo digest {#rollback}

Quando um health check ou o smoke falha depois da troca, o deploy devolve os digests e os arquivos da release anterior, sobe essa release, roda o smoke dela e sai com 2. O run no GitHub mostra "Rolled back" e fica vermelho, enquanto o servidor continua servindo a release que estava no ar. Se nem a anterior conseguir voltar, o deploy sai com 3 e o run avisa que é preciso uma pessoa.

O alvo do rollback só anda depois que uma release passa nos health checks e no smoke, então uma release que ninguém conferiu nunca vira o lugar para onde voltar. Voltar de propósito continua sendo uma operação da estação de trabalho, porque a chave de automação só consegue fazer os dois pedidos acima.

## Modelo de segurança {#security}

A fronteira que protege o servidor de uma mudança ruim é a proteção do `main`, não a chave. O deploy roda o código do commit que implanta, com um usuário que usa o Docker, então quem consegue fazer merge no `main` consegue mudar o que roda no servidor. Isso vale para qualquer entrega contínua, e é por isso que o workflow de deploy se recusa a rodar para um fork, para um run que falhou ou para outro branch.

O que o comando forçado limita é uma chave vazada. Quem a tiver só consegue pedir ao servidor que implante de novo um commit que o CI promoveu no `main`, ou perguntar o status, e não consegue abrir um shell, redirecionar uma porta nem levar a produção de volta a um commit mais velho. O host key vem fixado a partir de um valor conferido no próprio servidor, então o runner nunca confia num servidor na primeira conexão, e o repositório e os pacotes são públicos, então o servidor não precisa de credencial nenhuma para buscar o que implanta.

## O que continua manual {#manual}

Alguns passos ficam com uma pessoa, de propósito:

- A preparação única: instalar o hook, gerar a chave de deploy, acrescentá-la ao servidor com o comando forçado, criar o environment `production` com os três secrets e ligar o `LAB_CD`. O primeiro deploy automático é um disparo manual, porque o workflow precisa estar no `main` antes de poder disparar sozinho.
- Voltar de propósito, devolver uma release guardada e o build de emergência no servidor, que pedem uma chave com shell.
- Rotacionar a chave de deploy, que termina com o mesmo teste negativo da preparação: a chave não pode rodar nada além do hook.
- Publicar só a documentação, que ainda constrói no servidor sob a mesma trava.

A lista completa da preparação e da primeira execução está na [página de deploy](repo:docs/DEPLOY.md).
