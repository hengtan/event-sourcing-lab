FROM node:22-alpine AS build
WORKDIR /app
COPY clients/typescript/package.json clients/typescript/package-lock.json clients/typescript/
COPY clients/web/package.json clients/web/package-lock.json clients/web/
RUN cd clients/typescript && npm ci --no-audit --no-fund
RUN cd clients/web && npm ci --no-audit --no-fund
COPY clients/typescript clients/typescript
COPY clients/web clients/web
ARG LAB_COMMERCE=off
ENV VITE_LAB_COMMERCE=${LAB_COMMERCE}
RUN cd clients/web && npm run build && test -f dist/index.html

FROM scratch
COPY --from=build /app/clients/web/dist /dist
