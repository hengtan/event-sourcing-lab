# Recuperação de senha e limpeza de contas pendentes

Com esta página você entende como um cliente que esqueceu a senha volta para a conta sem que ninguém descubra quais e-mails estão cadastrados, por que a troca de senha derruba todas as sessões abertas e como as contas que nunca foram confirmadas saem do banco e liberam o e-mail. Cada garantia aponta o teste que a prova, e o fim da página lista o que ainda não foi provado.

Versão em inglês: [en/PASSWORD-RESET.md](en/PASSWORD-RESET.md). O contexto de autenticação está em [AUTENTICACAO.md](AUTENTICACAO.md) e o modelo de ameaças em [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md).

## O fluxo

A recuperação tem dois passos, os dois sem login:

1. `POST /customers/password-reset` recebe `{ "email": "..." }` e responde sempre `202` com o mesmo corpo do cadastro. Se o endereço tem uma conta ativa, o Identity gera um token, guarda o hash e manda um e-mail com o link `{Auth:ConsoleUrl}/#/reset-password?token=...`. Se o endereço não existe ou a conta ainda está pendente, nada é enviado, mas a resposta é idêntica.
2. `POST /customers/password-reset/confirm` recebe `{ "token": "...", "newPassword": "..." }`, gasta o token e grava a senha nova. A resposta é `204`, e logo depois o dono recebe um aviso de que a senha mudou e de que todas as sessões foram encerradas.

Uma conta pendente fica de fora de propósito. Para o login ela não existe, e quem esqueceu a senha de uma conta que nunca confirmou resolve cadastrando de novo, já que o cadastro seguinte substitui a senha da conta pendente e manda um link novo de confirmação.

O token fica no fragmento da URL, assim como na confirmação de e-mail, porque o navegador nunca envia o fragmento a servidor nem a proxy. O console web ainda não tem a tela que lê esse fragmento, então hoje o fluxo é exercido pela API, pelos testes e pelo Mailpit.

## O token

O token de redefinição segue as mesmas regras do token de confirmação, por isso reaproveita o mesmo código:

- São 256 bits de um gerador criptográfico em base64url, e só o SHA-256 vai para o banco (no Mongo, coleção `password_resets`, com índice único no hash e índice TTL na expiração). Quem lê o banco não consegue redefinir senha nenhuma.
- Ele vale por `Auth:PasswordResetMinutes`, com padrão de 30 minutos e faixa aceita de 5 a 120. O prazo é curto porque, ao contrário da confirmação, este token dá acesso a uma conta que já tem dinheiro.
- O consumo é uma troca atômica (`findOneAndUpdate` no Mongo, comparação e troca em memória), ou seja, dezesseis pedidos simultâneos com o mesmo token têm exatamente um vencedor.
- Um pedido novo apaga os tokens anteriores da conta, e uma redefinição bem-sucedida apaga todos os que sobraram.
- Token desconhecido, expirado, já usado, de confirmação ou grande demais recebem a mesma resposta: `400 identity.invalid_reset_token`. Como as duas coleções são separadas, um token de confirmação nunca redefine senha e um token de redefinição nunca confirma e-mail.
- A senha nova é validada antes de o token ser gasto. Assim, quem digita uma senha curta recebe `400 identity.weak_password` e pode tentar de novo com o mesmo link.

## Por que a resposta não entrega quem tem conta

O pedido de redefinição é o endpoint clássico de enumeração: se ele responde "e-mail não encontrado", qualquer um descobre quem é cliente. Por isso o Identity responde `202` com o mesmo corpo para conta ativa, conta pendente e endereço desconhecido, e o teste de HTTP compara os corpos byte a byte.

O tempo também precisa ser parecido. No caminho de quem existe, o serviço apaga os tokens antigos, grava o novo e entrega o e-mail para a fila, que manda a mensagem fora do caminho da requisição. No caminho de quem não existe, ele faz o mesmo número de idas ao banco (uma remoção vazia e uma leitura vazia). O teste repete o método do teste de cadastro: alterna endereços conhecidos e desconhecidos, mede a mediana de nove amostras de cada lado e exige que a razão fique entre 0,4 e 2,5.

O teto por endereço também não pode virar um oráculo. Ele é contado para qualquer endereço, exista ou não, então o quarto pedido de um estranho na mesma hora recebe o mesmo `429 identity.password_reset_rate_limited` que o do dono.

## Limites de taxa

São duas camadas, uma por endereço e outra por IP:

- Por endereço, `Auth:PasswordResetMaxPerHour` (padrão 3, faixa de 1 a 100) limita quantos pedidos um e-mail pode receber por hora. Isso impede que alguém use o Identity para bombardear a caixa de entrada da vítima. Quando o teto estoura, a resposta é `429` com `Retry-After` em segundos.
- Por IP, `RateLimit:PasswordResetRequest` (padrão 3 por 60 s) protege o pedido, e `RateLimit:PasswordReset` (padrão 10 por 60 s) protege a confirmação. O segundo limite é o que torna inviável adivinhar um token de 256 bits por força bruta, que já seria inviável só pelo tamanho.

O IP vem do mesmo `ClientAddress` que os outros limites usam, ou seja, só um proxy confiável pode informar o IP real por `X-Forwarded-For`.

## O que a troca de senha derruba

Quem pede a redefinição normalmente suspeita que alguém tem a senha, então trocar a senha e deixar as sessões vivas não resolveria nada. Por isso a redefinição encerra tudo, nesta ordem:

1. Grava a senha nova, zera as falhas, tira o bloqueio e marca `PasswordChangedAt` com o instante da troca.
2. Apaga todos os refresh tokens do cliente, de todas as famílias, usados ou não.
3. Põe na lista de revogação compartilhada (`ITokenRevocationStore`) o `jti` de cada access token que ainda não expirou.
4. Manda o aviso de senha alterada.

O passo 3 precisa saber quais access tokens existem, e o JWT é validado pelos serviços sem consultar o Identity. A solução é o Identity anotar o `jti` e a expiração de cada access token que emite, no login e no refresh, numa coleção própria (`issued_access_tokens`, com índice TTL na expiração, sem o token em si). A redefinição lê só os tokens ainda vivos do cliente e revoga cada um. Assim, qualquer serviço que compartilha a lista, como o Accounts, passa a recusar o token antigo, e o BFF, ao receber 401 e ter o refresh recusado, apaga a sessão do navegador na chamada seguinte.

O segundo fator continua ligado depois da troca. A redefinição prova que a pessoa controla a caixa de e-mail, mas não que tem o celular, então o login com a senha nova ainda pede o código TOTP.

## As corridas que a troca fecha

Uma troca de senha concorre com outras escritas, e três casos foram tratados de propósito.

O primeiro é a escrita velha. O login, a contagem de falhas e o TOTP gravam o documento inteiro do cliente. Se um desses fluxos leu o cliente antes da troca e grava depois, ele traria o hash antigo de volta. Para impedir isso, `SaveAsync` só substitui o documento quando o `PasswordChangedAt` guardado é igual ao da cópia lida; uma cópia lida antes da troca carrega o valor antigo, e a escrita é descartada. A própria troca usa `ChangePasswordAsync`, que exige o valor anterior, então duas redefinições simultâneas não se atropelam. Além disso, ela grava só os campos da senha (hash, falhas, bloqueio e `PasswordChangedAt`) em vez do documento inteiro, por isso um segundo fator ligado enquanto a troca rodava continua ligado em vez de ser desligado em silêncio.

O segundo é o refresh no meio da troca. O refresh agora emite o par novo e só depois relê o cliente. Se a leitura acontece depois da troca, ele vê `PasswordChangedAt` maior ou igual ao momento em que o token apresentado foi emitido e desfaz o que acabou de emitir: apaga a família e revoga o access token novo. Se a leitura acontece antes da troca, a emissão também aconteceu antes, e a varredura da troca, que roda depois de gravar a senha, encontra e apaga o que foi emitido. O empate conta como anterior à troca, ou seja, na dúvida o serviço recusa.

O terceiro é o login com a senha antiga no meio da troca. O login também relê o cliente depois de emitir a sessão e, se o `PasswordChangedAt` mudou desde a verificação da senha, desfaz a sessão e responde o mesmo `401 identity.invalid_credentials`. O raciocínio é o mesmo do refresh.

## Limpeza das contas pendentes

Uma conta nasce pendente e só vira ativa quando o dono abre o link de confirmação. Antes desta mudança, a que nunca era confirmada ficava no banco para sempre. Agora cada conta pendente carrega `PendingSince`, gravado no cadastro e renovado quando o dono cadastra de novo ou pede outro link, e um serviço em segundo plano (`PendingAccountSweeper`) apaga as que passaram do prazo.

- O prazo é `Auth:PendingAccountDays`, com padrão de 7 dias e faixa de 1 a 365. O Identity recusa subir quando esse prazo não é maior que `Auth:EmailConfirmationHours`. Como todo link de confirmação renova o `PendingSince`, isso garante que uma conta apagada nunca tem um link que ainda funcionaria.
- A varredura roda ao subir e depois a cada `Auth:PendingCleanupMinutes` (padrão 60, faixa de 1 a 1440). Uma falha é registrada no log, sem e-mail nem dado pessoal, e a próxima rodada tenta de novo.
- A remoção filtra por `Pending = true` e `PendingSince` antigo no próprio `DeleteMany`, então uma conta confirmada ou renovada entre a leitura e a remoção não é apagada. Várias réplicas podem rodar a varredura ao mesmo tempo sem conflito.
- Apagar a conta libera o índice único do e-mail, e o próximo cadastro com o mesmo endereço cria uma conta nova, com id novo, que confirma normalmente.
- Uma conta pendente criada antes do campo existir recebe `PendingSince` igual ao momento da primeira varredura que a encontra e começa a contar a partir dali, em vez de ser apagada de surpresa.
- Uma renovação lida antes da confirmação não consegue desfazê-la. Cadastrar de novo e pedir outro link regravam a conta pendente, então `SaveAsync` não deixa uma cópia ainda pendente substituir uma conta que já foi confirmada. Sem essa trava, um reenvio que corresse com a confirmação deixaria a conta pendente de novo e a entregaria à varredura.
- Uma confirmação que chega depois da remoção não ressuscita a conta, porque gravar um cliente que não existe mais não faz nada: em memória o teste prova isso, e no Mongo a gravação é um `ReplaceOne` sem `upsert`.

No Mongo, `PendingSince` e `PasswordChangedAt` são guardados como texto ISO 8601, que é a convenção do lab para `DateTimeOffset`. A comparação de texto só ordena certo porque o serviço grava sempre em UTC, e o teste com Mongo real cobre um corte com frações de segundo.

## Configuração

| Chave | Padrão | Faixa | O que controla |
|---|---|---|---|
| `Auth:PasswordResetMinutes` | 30 | 5 a 120 | Validade do link de redefinição |
| `Auth:PasswordResetMaxPerHour` | 3 | 1 a 100 | Pedidos por endereço por hora |
| `RateLimit:PasswordResetRequest` | 3 por 60 s | | Pedidos por IP. No Compose, `RATE_LIMIT_PASSWORD_RESET_REQUEST_PERMIT` |
| `RateLimit:PasswordReset` | 10 por 60 s | | Confirmações por IP. No Compose, `RATE_LIMIT_PASSWORD_RESET_PERMIT` |
| `Auth:PendingAccountDays` | 7 | 1 a 365, acima da validade da confirmação | Idade máxima de uma conta pendente |
| `Auth:PendingCleanupMinutes` | 60 | 1 a 1440 | Intervalo da varredura |

## Os testes

- `tests/Unit/Lab.Identity.Tests/PasswordResetTests.cs` cobre o token opaco de 256 bits com só o hash guardado, o link no fragmento, a mesma resposta para conta ativa, desconhecida e pendente, o uso único, a expiração no segundo exato, a mesma resposta para token inválido, expirado, usado e de confirmação, a senha fraca que não gasta o token, o pedido novo que mata o link anterior, as dezesseis redefinições simultâneas com um vencedor, a revogação de todas as famílias e de todos os access tokens vivos só da conta certa, o refresh token antigo recusado mesmo que a varredura o tenha perdido, a escrita velha descartada, a troca que preserva o segundo fator ligado enquanto ela rodava, o login com a senha antiga e o refresh que cruzam a troca no meio do caminho e são desfeitos (a troca é disparada pelo próprio store entre a emissão e a releitura), o bloqueio desfeito com o TOTP mantido, o teto por endereço igual para estranhos, os e-mails no idioma do banco e o provedor de e-mail que falha sem mudar a resposta.
- O mesmo arquivo, em `PendingAccountCleanupTests`, prova que a conta pendente antiga sai e libera o e-mail, que contas jovens e confirmadas ficam, que cadastrar de novo ou pedir outro link renova o prazo, que a conta antiga sem o campo começa a contar na primeira varredura, que uma renovação lida antes da confirmação não deixa a conta pendente de novo e que uma confirmação atrasada não ressuscita nada.
- `tests/Integration/Lab.Identity.IntegrationTests/PasswordResetHttpTests.cs`, pelo HTTP: o caminho inteiro, com o token antigo recusado pelo Identity e pelo Accounts por meio da lista compartilhada, os dois refresh tokens recusados e o login com a senha nova; o mesmo `202` e o mesmo corpo para os três tipos de endereço; o token que sobrevive à senha fraca; o `429` com `Retry-After` por endereço, igual para o dono e para o estranho; o limite por IP nos dois endpoints, com outro IP passando. Em `PendingAccountSweepHttpTests`, o serviço em segundo plano registrado no host, a conta antiga apagada que recadastra e confirma, a varredura ao subir e a cada intervalo e a validação da configuração. O teste de tempo fica em `TimingParityTests.cs`, na categoria `TimingParity`, que roda num passo próprio do CI e no `make test-timing`, sem outro projeto de teste disputando a CPU.
- `tests/Integration/Lab.Identity.IntegrationTests/MongoPasswordResetTests.cs`, com Mongo real: o fluxo completo pelo HTTP, a coleção de tokens vazia depois do uso, os índices TTL, a coleção de access tokens sem o token em si, a escrita velha descartada num documento antigo sem o campo, a troca que não mexe nos campos do TOTP, a cópia pendente velha que não desfaz uma confirmação e a varredura com corte em frações de segundo, preenchimento dos documentos antigos e e-mail liberado.
- `tests/Integration/Lab.Bff.IntegrationTests/RealIdentityTests.cs`: depois de uma redefinição, a sessão do navegador guardada no BFF responde 401 na chamada seguinte e some do armazenamento.

## O que ainda não foi provado

- A tela do console que lê `#/reset-password?token=` não existe. O link do e-mail aponta para uma rota que o console web ainda não trata.
- A semelhança de tempo foi medida só com os stores em memória. Com Mongo, os dois caminhos fazem o mesmo número de idas ao banco, mas uma escrita custa mais que uma leitura, e ninguém mediu essa diferença.
- O fechamento das corridas depende de leituras consistentes com as escritas no mesmo nó do Mongo e de um relógio único. Com várias réplicas do Identity e relógios desalinhados, a comparação entre a emissão do token e `PasswordChangedAt` pode errar por essa diferença, e isso não foi testado.
- Uma confirmação de TOTP cuja cópia foi lida antes de uma troca de senha é descartada como qualquer escrita velha, mas a chamada responde sucesso mesmo assim. O usuário ouve que o segundo fator está ligado quando não está, e nenhum teste cobre essa janela.
- As corridas foram provadas por testes que simulam a escrita velha, a intercalação e o token que escapou da varredura, não por execuções concorrentes de verdade contra o Mongo.
- A revogação dos access tokens só alcança os serviços que compartilham a lista de revogação. Um serviço com lista própria continua aceitando o token antigo até ele expirar, no máximo `Auth:SessionMinutes`.
- Access tokens emitidos antes desta mudança não estão na coleção `issued_access_tokens` e continuam válidos até expirar.
- O teto por endereço e o limite por IP ficam na memória do processo, ou seja, com várias réplicas cada uma conta o seu.
- Um token de 30 minutos que vaza do e-mail (caixa comprometida, encaminhamento automático) dá acesso à conta. Não há confirmação extra, como pedir o código TOTP na própria redefinição.
- Nenhum provedor SMTP real foi testado, só o Mailpit e o provedor falso.
