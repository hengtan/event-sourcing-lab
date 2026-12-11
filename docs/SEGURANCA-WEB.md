# Segurança do front web

Auditoria e endurecimento do SPA em `clients/web`. Nada aqui promete "inviolável": o texto diz o que foi feito, o que foi provado por teste e o que continua aberto.

## O que protege e o que não protege

| Camada | Controle | Prova |
|---|---|---|
| Token de acesso | Dura 5 minutos. Fica só em memória enquanto a página está viva. Vai para `sessionStorage` apenas no `pagehide` (ou ao ocultar a aba) e sai de lá assim que a página volta. | `e2e/security.spec.ts`, `src/lib/security/security.test.ts` |
| Refresh token | Só em memória, sempre: nunca em `sessionStorage`, `localStorage` nem cookie, nem mesmo no `pagehide`. O console renova o token de acesso sozinho cerca de 60 segundos antes de vencer (uma troca só por vez), repete uma vez a requisição que levou 401 e entra de novo no stream com o token novo. Se a troca é recusada, sai com o motivo `expired`. | `src/lib/renewal.test.ts`, `src/lib/client.test.ts`, `src/lib/stream.test.ts`, `e2e/refresh.spec.ts` |
| Sessão | Sem refresh token, expira em `expiresAt`; com ele, só termina quando a troca é recusada (8 horas depois do login, logout em outro lugar ou reuso) ou por inatividade; sai sozinha após 15 min sem uso (`IDLE_TIMEOUT_MS`); sai e limpa o storage em 401 e no "Sair". O motivo fica em `lab.session.ended` (`idle`, `expired`, `unauthorized`). | idem |
| CSP | `default-src 'self'; script-src 'self'; style-src 'self'; connect-src` só nos serviços configurados; `object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'`. | `e2e/security.spec.ts` |
| Cabeçalhos | `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy: no-referrer`, `Permissions-Policy`, COOP e CORP `same-origin`. | idem |
| Ids em rota e caminho | `parseRoute` já exigia UUID. A camada de API recusa, antes de sair do navegador, qualquer segmento de caminho com caractere fora de `[A-Za-z0-9._~-]` e qualquer origem fora das configuradas. | `security.test.ts`, `security.spec.ts` |
| `localStorage` | Contas conhecidas, cliente e último pedido são validados na leitura. Locale e flag de engenharia já eram validados. | idem |

## Achados

| # | Severidade | Evidência | Estado |
|---|---|---|---|
| 1 | Alta | O token ficava em `sessionStorage["lab.session"]` o tempo todo: qualquer XSS lia com uma linha. | Mitigado: só persiste durante a recarga. Risco residual abaixo. |
| 2 | Alta | Sem CSP nem cabeçalhos no dev server, no preview ou em deploy. | Corrigido: `vite.config.ts` (dev com hash do único script inline, preview estrito) e `deploy/`. |
| 3 | Média | Sessão só expirava pelo `exp`; sem timeout por inatividade; nada derrubava a UI no instante da expiração. | Corrigido. |
| 4 | Média | `localStorage` lido sem validação (ids de contas, `lab.customer`, `lab.lastOrder`). | Corrigido. |
| 5 | Média | Caminhos de API montados com valores livres (ex.: SKU em `/stock/{sku}`). | Corrigido na camada de API. |
| 6 | Média | URLs de serviço vindas do ambiente sem validação; só `accounts` era configurável. | Corrigido: `VITE_<SERVICO>_URL` para todos, https obrigatório fora de loopback, falha ao subir se inválida. |
| 7 | Baixa | `VITE_JAEGER_URL` sem checagem de esquema. | Corrigido (`safeHttpUrl`). |
| 8 | Baixa (back-end) | O Identity aceita marcação HTML no e-mail (`<img/src=x/onerror=...>@example.com` retorna 201). O front escapa, outros consumidores podem não escapar. | Corrigido no back-end: 422 (ver `SEGURANCA-IDENTIDADE.md`). |
| 9 | Alta (back-end) | Não há endpoint de logout nem revogação: "Sair" só apaga o token do navegador; o JWT segue válido até `exp`. | Mitigado: `DELETE /sessions/current` revoga e o Compose liga a mesma lista (Mongo `auth.revoked_tokens`) em Identity, Accounts, Transfers, Ledger e nos seis serviços do checkout; o `make smoke` prova 401 depois do logout em Transfers, Ledger, Orders e Accounts. Limite que fica: fora do Compose cada serviço precisa da variável `Auth__Revocation__ConnectionString` (`SEGURANCA-IDENTIDADE.md`). |
| 10 | Média (back-end) | O bloqueio de força bruta é por conta (5 falhas, depois `LockedUntil`). Não há limite por IP nem por rota no Identity. Isso permite negar acesso a uma conta alheia e não barra varredura de e-mails. | Parcial: limite por IP, login não enumerável e cadastro com resposta única (202 para e-mail novo ou existente; sem confirmação por e-mail a enumeração por "cadastrar e entrar" continua possível); negação de acesso por conta segue possível (`SEGURANCA-IDENTIDADE.md`). |
| 11 | Baixa | `npm audit` (produção e dev): 0 vulnerabilidades. `package-lock.json` v3 com `integrity` em todos os 180 pacotes. | Sem ação. |

Sem `dangerouslySetInnerHTML`, `innerHTML`, `eval`, `new Function`, `javascript:` ou `postMessage` em `src`. Os dois `target="_blank"` têm `rel` com `noopener` ou `noreferrer`. Texto de erro do servidor nunca é renderizado: `messageFor` só devolve frases do dicionário local.

## Limite honesto: o token ainda é legível por JavaScript

Enquanto o token viver no navegador, um XSS que consiga executar código na origem pode lê-lo da memória (por exemplo, trocando `fetch`) ou do DOM. Mover para memória e reduzir a janela no `sessionStorage` encarece o ataque, não o impede. A CSP estrita é a defesa principal contra chegar a esse ponto, porque bloqueia script inline, `eval` e script de outra origem.

O refresh token vale mais que o token de acesso (renova a sessão por até 8 horas) e vive na mesma memória: um XSS que lê um lê o outro. A rotação com detecção de reuso limita o estrago a uma sessão que o dono percebe (ele perde a sessão), mas não impede a leitura. A correção real é um BFF (backend for frontend): o Identity entrega o token a um servidor da mesma origem, que o guarda em cookie `HttpOnly; Secure; SameSite=Lax` e repassa aos serviços. O JavaScript nunca vê o token. Isso exige mudança de back-end, CSRF token ou checagem de `Origin` nas escritas, e não foi feito aqui. Nada neste front simula esse modelo.

Outros limites:

- A CSP de desenvolvimento permite `'unsafe-inline'` em estilos (o Vite injeta `<style>`) e um hash para o preâmbulo do React Refresh. Produção não permite `'unsafe-inline'`. A biblioteca `sonner` 2.0.8 cria um `<style>` em runtime; por isso `style-src` de produção traz dois hashes fixos (`src/lib/security/styleHashes.ts`: o do elemento vazio e o do CSS do sonner). Atualizar o `sonner` muda o hash e o teste de CSP contra o build de produção acusa; recalcule e atualize os três lugares (`styleHashes.ts`, `Caddyfile`, `security-headers.conf`). Estilos de atributo escritos pelo React usam a API CSSOM, que a CSP não bloqueia.
- A CSP de produção foi exercitada com `vite build` e `vite preview` nas rotas carregadas pelo teste, não com cada diálogo ou seletor aberto. Se outra biblioteca injetar estilo ao abrir um componente, o console acusa violação.
- `vite.config.ts` importa arquivos `.ts` sem extensão e o Vite avisa que o `configLoader: 'native' ` (futuro padrão) não aceita isso. O `tsconfig` não permite extensão `.ts` em import.
- **Recarregar a página perde a renovação.** O token de acesso volta do `sessionStorage` (como antes), mas o refresh token não, de propósito. Então, depois de uma recarga, a sessão vale só até o token de acesso que sobrou vencer (no máximo 5 minutos) e depois sai com `expired`. Antes eram 30 minutos. A fase seguinte (BFF com cookie `HttpOnly`) resolve isso sem expor o refresh token ao JavaScript. Ao sair por inatividade com o token de acesso ainda válido, o console tenta revogar a família do refresh token; se o token de acesso já venceu, a família fica viva no servidor até as 8 horas.
- Recarregar a página grava o token no `sessionStorage` por um instante. Se o navegador morrer sem disparar `pagehide`, a pessoa só precisa entrar de novo.
- O idle timeout é do cliente. Um script malicioso pode ignorá-lo; o limite que vale é o `exp` do token.
- Sessões não se compartilham entre abas (`sessionStorage` é por aba).
- `COEP` não foi ativado: não há ganho sem isolamento de origem cruzada e quebraria chamadas sem CORP.

## Produção

- `deploy/Caddyfile`, `deploy/nginx.conf` e `deploy/security-headers.conf` (snippet incluído pelo nginx). Troque `*.example.com` pelas origens reais; um teste (`security.test.ts`) compara a CSP desses arquivos com `buildCsp`, então mudar uma sem a outra quebra o build. O Caddyfile foi validado com `caddy validate`. O nginx não estava instalado para validar a sintaxe.
- `upgrade-insecure-requests` e HSTS só fazem sentido em HTTPS e estão apenas nos arquivos de deploy.
- Não há `<meta>` CSP: os cabeçalhos podem ser definidos, e a meta não suporta `frame-ancestors`.
- No Identity e nos serviços, `Cors:Origins` deve listar só a origem do front de produção.
- CI: use `npm ci` (respeita o lockfile e falha se divergir), `npm audit --omit=dev` e `gitleaks`.

## Onde o time de UI precisa agir

1. `App.tsx` deve usar `useSignOutReason()` de `lib/session` para mostrar o aviso certo (`idle`, `expired`, `unauthorized`). Hoje usa `wasSignedIn`, que some após recarga.
2. `parseRoute` já valida UUID com `isAccountId`. Qualquer rota nova com id deve passar pelo mesmo validador (`isUuid` em `lib/security/ids`).
3. `strictIds` está **ligado por padrão** em `lib/lab.ts`: todo parâmetro de caminho `id` ou `*Id` precisa ser UUID, com `/tenants/{id}/settings` como única exceção declarada (o id é um slug como `uk`). O teste de `features/auth/auth.test.tsx` que usava `id: "x"` passou a usar um UUID.

## Como reproduzir

```bash
cd clients/web
npm run check && npm test
npx playwright test e2e/security.spec.ts
npx vite build && npx vite preview --port 4173 &
SECURITY_BASE_URL=http://localhost:4173 npx playwright test e2e/security.spec.ts -g "strict CSP|no route violates|inline script"
```
