FROM node:22-alpine AS build
WORKDIR /app
COPY docs-site/package.json docs-site/package-lock.json docs-site/
RUN cd docs-site && npm ci --no-audit --no-fund
COPY docs-site docs-site
COPY docs docs
COPY contracts contracts
COPY tools/docs-visual/icones tools/docs-visual/icones
ARG DOCS_BASE_URL=/docs/
ARG DOCS_URL=https://lab.mocktstudio.com
ENV DOCS_BASE_URL=${DOCS_BASE_URL} DOCS_URL=${DOCS_URL}
RUN cd docs-site && npm run build

FROM caddy:2-alpine
ARG DOCS_DIR=docs
ENV DOCS_DIR=${DOCS_DIR}
COPY docs-site/deploy/Caddyfile /etc/caddy/Caddyfile
COPY --from=build /app/docs-site/build /srv/${DOCS_DIR}
RUN CSP="$(cat /srv/${DOCS_DIR}/csp.txt)" && sed -i "s|__CSP__|$CSP|; s|/docs|/${DOCS_DIR}|g" /etc/caddy/Caddyfile && caddy validate --config /etc/caddy/Caddyfile
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s CMD wget -q -O /dev/null http://127.0.0.1:8080/${DOCS_DIR}/ || exit 1
