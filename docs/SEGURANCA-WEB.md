# Segurança do front web

> **Mapa dos documentos de autenticação e segurança** (leia nesta ordem)
>
> | Documento | Responde a | Em uma linha |
> |---|---|---|
> | [AUTENTICACAO.md](AUTENTICACAO.md) | O que o serviço Identity oferece | Endpoints, senha, bloqueio, TOTP, token, refresh token |
> | [SEGURANCA-IDENTIDADE.md](SEGURANCA-IDENTIDADE.md) | Como o back-end resiste a ataques | Logout, revogação, limite de taxa, refresh rotativo, confirmação de e-mail |
> | [BFF.md](BFF.md) | Onde o navegador guarda o token | Em lugar nenhum: cookie HttpOnly, tokens no servidor |
> | [SEGURANCA-WEB.md](SEGURANCA-WEB.md) | O que a auditoria do front achou | Achados do SPA, CSRF, CSP, o que foi provado e o que não |
> | [MULTITENANCY.md](MULTITENANCY.md) | Quem pode ver o quê entre bancos | Tenant no token, papéis, Keycloak |
>
> English summary: [en/AUTH-AND-SECURITY.md](en/AUTH-AND-SECURITY.md).


Esta página reúne a auditoria e o endurecimento do SPA em `clients/web`: o que foi feito, o que um teste prova e o que continua aberto. Nada aqui promete "inviolável".

## O que protege e o que não protege

| Camada | Controle | Prova |
|---|---|---|
| Tokens | O navegador não tem nenhum. O token de acesso e o refresh token ficam no BFF (`docs/BFF.md`), cifrados em repouso. A página guarda só o perfil (`customerId`, `tenantId`, `email`, `roles`, `expiresAt`) em memória. | `e2e/security-bff.spec.ts`, `e2e/security.spec.ts`, `src/lib/security/security.test.ts` |
| Sessão | Cookie `HttpOnly; SameSite=Strict; Path=/`, sem `Domain`, `__Host-` e `Secure` sob HTTPS. O id é opaco (256 bits) e muda no login. A renovação é do BFF e a página nem fica sabendo. | `e2e/security-bff.spec.ts`, `e2e/refresh.spec.ts` (`make web-e2e-refresh`) |
| Prazos | 15 minutos sem uso e 8 horas no total, nos dois lados. A página sai sozinha após 15 min sem atividade (`IDLE_TIMEOUT_MS`) e revoga a sessão no servidor; o servidor encerra por conta própria se ninguém chamar. Um `GET /bff/session` a cada 4 minutos de atividade mantém o servidor acordado. Sair, 401 `session.expired` e expiração absoluta limpam a sessão e deixam o motivo em `lab.session.ended` (`idle`, `expired`, `unauthorized`). | `src/lib/security/security.test.ts`, `e2e/security.spec.ts` |
| CSRF | Todo método não seguro em `/bff/*` e `/api/*` exige `X-Lab-Csrf: 1` e um `Origin` permitido (ou `Referer`). Sem isso, 403 `csrf.rejected`. CORS desligado no BFF. | testes `CsrfTests`, `security-bff.spec.ts`, `make smoke` |
| CSP | `default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'` (a página só fala com a própria origem, o BFF); `object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'`. | `e2e/security.spec.ts` |
| Cabeçalhos | `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy: no-referrer`, `Permissions-Policy`, COOP e CORP `same-origin`. | idem |
| Ids em rota e caminho | `parseRoute` já exigia UUID. A camada de API recusa, antes de sair do navegador, qualquer segmento de caminho com caractere fora de `[A-Za-z0-9._~-]` e qualquer origem fora das configuradas. | `security.test.ts`, `security.spec.ts` |
| `localStorage` | Contas conhecidas, cliente e último pedido são validados na leitura. Locale e flag de engenharia já eram validados. | idem |

## Achados

| # | Severidade | Evidência | Estado |
|---|---|---|---|
| 1 | Alta | O token ficava em `sessionStorage["lab.session"]` o tempo todo: qualquer XSS lia com uma linha. | Corrigido na raiz pelo BFF: o navegador não tem token. Antes disso estava mitigado (só em memória e durante a recarga). Risco residual abaixo. |
| 2 | Alta | Sem CSP nem cabeçalhos no dev server, no preview ou em deploy. | Corrigido: `vite.config.ts` (dev com hash do único script inline, preview estrito) e `deploy/`. |
| 3 | Média | Sessão só expirava pelo `exp`; sem timeout por inatividade; nada derrubava a UI no instante da expiração. | Corrigido. |
| 4 | Média | `localStorage` lido sem validação (ids de contas, `lab.customer`, `lab.lastOrder`). | Corrigido. |
| 5 | Média | Caminhos de API montados com valores livres (ex.: SKU em `/stock/{sku}`). | Corrigido na camada de API. |
| 6 | Média | URLs de serviço vindas do ambiente sem validação; só `accounts` era configurável. | Deixou de existir: o console só chama a própria origem (`/bff` e `/api/<serviço>`), e as URLs internas ficam no BFF (`Bff:Upstreams`), validadas ao subir. |
| 7 | Baixa | `VITE_JAEGER_URL` sem checagem de esquema. | Corrigido (`safeHttpUrl`). |
| 8 | Baixa (back-end) | O Identity aceita marcação HTML no e-mail (`<img/src=x/onerror=...>@example.com` retorna 201). O front escapa, outros consumidores podem não escapar. | Corrigido no back-end: 422 (ver `SEGURANCA-IDENTIDADE.md`). |
| 9 | Alta (back-end) | Não há endpoint de logout nem revogação: "Sair" só apaga o token do navegador; o JWT segue válido até `exp`. | Mitigado: `DELETE /sessions/current` revoga e o Compose liga a mesma lista (Mongo `auth.revoked_tokens`) em Identity, Accounts, Transfers, Ledger e nos seis serviços do checkout; o `make smoke` prova 401 depois do logout em Transfers, Ledger, Orders e Accounts. Limite que fica: fora do Compose cada serviço precisa da variável `Auth__Revocation__ConnectionString` (`SEGURANCA-IDENTIDADE.md`). |
| 10 | Média (back-end) | O bloqueio de força bruta é por conta (5 falhas, depois `LockedUntil`). Não há limite por IP nem por rota no Identity. Isso permite negar acesso a uma conta alheia e não barra varredura de e-mails. | Parcial: limite por IP, login não enumerável, cadastro com resposta única e confirmação por e-mail (conta pendente até abrir o link; a enumeração por "cadastrar e entrar" deixou de existir); negação de acesso por conta segue possível (`SEGURANCA-IDENTIDADE.md`). |
| 11 | Baixa | `npm audit` (produção e dev): 0 vulnerabilidades. `package-lock.json` v3 com `integrity` em todos os 180 pacotes. | Sem ação. |

Sem `dangerouslySetInnerHTML`, `innerHTML`, `eval`, `new Function`, `javascript:` ou `postMessage` em `src`. Os dois `target="_blank"` têm `rel` com `noopener` ou `noreferrer`. Texto de erro do servidor nunca é renderizado: `messageFor` só devolve frases do dicionário local.

## Limite honesto: o que o BFF fecha e o que não fecha

O que o BFF fechou foi a presença do token no navegador. Antes, um XSS lia o token e o refresh token da memória, ou do `sessionStorage` durante a recarga, e podia usá-los de outro lugar por até 8 horas. Agora a sessão é um cookie `HttpOnly`, que o JavaScript não lê, e os tokens ficam cifrados no servidor. Ou seja, um XSS não consegue levar embora nada que sirva fora da aba.

O que continua aberto é que um XSS ainda consegue agir como o usuário enquanto a página está aberta. O script roda na origem, então chama `/api/*` com o cookie que o navegador anexa e com o cabeçalho `X-Lab-Csrf` que ele mesmo põe. A CSP estrita (sem script inline, sem `eval`, sem script de outra origem) continua sendo a defesa principal contra chegar a esse ponto, e a janela de dano passa a ser a da aba aberta, não a de um token roubado. Nada aqui diz que o XSS foi neutralizado.

Os detalhes e as provas estão em [BFF.md](BFF.md).

Há ainda outros limites:

- A CSP de desenvolvimento permite `'unsafe-inline'` em estilos (o Vite injeta `<style>`) e um hash para o preâmbulo do React Refresh. Em produção, `'unsafe-inline'` não é permitido. Como a biblioteca `sonner` 2.0.8 cria um `<style>` em runtime, o `style-src` de produção traz dois hashes fixos (`src/lib/security/styleHashes.ts`: o do elemento vazio e o do CSS do sonner). Atualizar o `sonner` muda o hash e o teste de CSP contra o build de produção acusa a diferença; nesse caso, recalcule e atualize os três lugares (`styleHashes.ts`, `Caddyfile`, `security-headers.conf`). Já os estilos de atributo escritos pelo React usam a API CSSOM, que a CSP não bloqueia.
- A CSP de produção foi exercitada com `vite build` e `vite preview` nas rotas carregadas pelo teste, e não com cada diálogo ou seletor aberto. Se outra biblioteca injetar estilo ao abrir um componente, o console vai acusar a violação.
- `vite.config.ts` importa arquivos `.ts` sem extensão e o Vite avisa que o `configLoader: 'native' ` (futuro padrão) não aceita isso, só que o `tsconfig` não permite extensão `.ts` em import.
- Recarregar a página mantém a sessão, porque ao abrir o console pergunta ao BFF (`GET /bff/session`) quem é o dono do cookie. O problema antigo, em que a recarga derrubava a renovação, sumiu junto com o token no navegador.
- O idle timeout da página é só uma conveniência, já que um script malicioso pode ignorá-lo. O limite que vale é o do servidor (15 minutos sem requisição, 8 horas no total).
- O cookie é um só por navegador, então as abas compartilham a sessão; sair em uma aba derruba as outras no próximo pedido.
- O console só chama a própria origem, e em desenvolvimento o Vite faz proxy de `/bff` e `/api` para o BFF (`BFF_URL`, padrão `http://localhost:5094`), com a resposta SSE sem buffer.
- O `COEP` não foi ativado, porque não traz ganho sem isolamento de origem cruzada e quebraria chamadas sem CORP.

## Produção

- `deploy/Caddyfile`, `deploy/nginx.conf` e `deploy/security-headers.conf` (snippet incluído pelo nginx) trazem a configuração de borda; troque `lab.example.com` e o `LAB_BFF_UPSTREAM` pelos valores reais. Os dois arquivos fazem proxy de `/bff/*` e `/api/*` para o BFF sem buffer (`flush_interval -1` no Caddy, `proxy_buffering off` no nginx) e sem compressão nessas rotas, o que o SSE exige. Um teste (`security.test.ts`) compara a CSP desses arquivos com `buildCsp`, então mudar uma sem a outra quebra o build. O Caddyfile foi validado com `caddy validate`, mas o nginx não estava instalado para validar a sintaxe.
- `upgrade-insecure-requests` e HSTS só fazem sentido em HTTPS e estão apenas nos arquivos de deploy.
- Não há `<meta>` CSP, porque os cabeçalhos podem ser definidos e a meta não suporta `frame-ancestors`.
- O BFF não usa CORS (`Cors:Disabled`), já que o console e o BFF têm a mesma origem, e os serviços internos não precisam de `Cors:Origins` quando só o BFF os chama. Em HTTPS, ligue `BFF_SECURE_COOKIES=true`, para o cookie virar `__Host-lab_session` com `Secure`.
- No CI, use `npm ci` (respeita o lockfile e falha se divergir), `npm audit --omit=dev` e `gitleaks`.

## Relógio do seed da demo pública

A demo pública tem histórico de cerca de 60 dias, e para isso o serviço Accounts aceita, num modo de seed, a hora do evento vinda do chamador. Escolher a hora de um lançamento financeiro é uma capacidade perigosa, por isso ela é cercada assim:

- `Seed:ClockEnabled` é falso por padrão, e falso significa que o cabeçalho `X-Seed-Clock` nem é lido.
- Em Production, ligá-lo exige `Seed:DemoMode=true` explícito; sem isso o host não sobe (testes `SeedClockTests`).
- O cabeçalho é recusado com 400 `seed_clock.rejected` se vier com `X-Forwarded-For`, de endereço fora de loopback e das faixas privadas, no futuro ou antes do último lançamento da mesma conta (a ordem dos eventos continua coerente com o tempo).
- O BFF só repassa cabeçalhos de uma lista fixa (`X-Seed-Clock` está coberto por teste) e o proxy da borda remove o cabeçalho, então um navegador não chega a ele. Além disso, o serviço não é publicado fora da rede interna.
- O deploy liga o modo só durante o seed e o desliga depois, e o `smoke-public` prova pela URL pública que o cabeçalho enviado de fora não muda a hora do evento.

O limite honesto é que, durante o seed, quem alcançar o Accounts pela rede interna com um token válido poderia escolher horas. Nessa janela, que dura poucos minutos, nada além do container de seed alcança o serviço. O histórico resultante é sintético, e a documentação da demo deixa isso claro.

## Onde o time de UI precisa agir

1. `App.tsx` deve usar `useSignOutReason()` de `lib/session` para mostrar o aviso certo (`idle`, `expired`, `unauthorized`). Hoje ele usa `wasSignedIn`, que some depois de uma recarga.
2. O `parseRoute` já valida UUID com `isAccountId`, e qualquer rota nova com id deve passar pelo mesmo validador (`isUuid` em `lib/security/ids`).
3. `strictIds` está **ligado por padrão** em `lib/lab.ts`: todo parâmetro de caminho `id` ou `*Id` precisa ser UUID, com `/tenants/{id}/settings` como única exceção declarada (o id é um slug como `uk`). O teste de `features/auth/auth.test.tsx` que usava `id: "x"` passou a usar um UUID.

## Como reproduzir

```bash
cd clients/web
npm run check && npm test
npx playwright test e2e/security.spec.ts
npx playwright test e2e/security-bff.spec.ts
npx vite build && npx vite preview --port 4173 &
SECURITY_BASE_URL=http://localhost:4173 npx playwright test e2e/security.spec.ts -g "strict CSP|no route violates|inline script"
```
