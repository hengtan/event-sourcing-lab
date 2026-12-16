FROM node:22-alpine AS build
WORKDIR /app
COPY docs-public/package.json docs-public/package-lock.json docs-public/
RUN cd docs-public && npm ci --no-audit --no-fund
COPY docs-public docs-public
COPY docs-site/scripts docs-site/scripts
COPY docs-site/content docs-site/content
COPY docs-site/openapi-i18n docs-site/openapi-i18n
COPY docs-site/openapi-examples docs-site/openapi-examples
COPY contracts contracts
COPY docs/diagramas docs/diagramas
COPY docs/imagens/live-console-light.png docs/imagens/live-console-dark.png docs/imagens/
COPY docs/imagens/console docs/imagens/console
COPY tools/docs-visual/icones tools/docs-visual/icones
ENV DOCS_PUBLIC_BASE=/docs/ DOCS_PUBLIC_TRYIT=same-origin
RUN cd docs-public && node build/build.mjs

FROM caddy:2-alpine
COPY docs-public/deploy/Caddyfile /etc/caddy/Caddyfile
COPY docs-public/deploy/csp.txt /tmp/csp.txt
COPY --from=build /app/docs-public/dist /srv/docs
RUN CSP="$(cat /tmp/csp.txt)" && sed -i "s|__CSP__|$CSP|" /etc/caddy/Caddyfile && caddy validate --config /etc/caddy/Caddyfile
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s CMD wget -q -O /dev/null http://127.0.0.1:8080/docs/en/ || exit 1
