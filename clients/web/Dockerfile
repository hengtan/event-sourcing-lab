FROM node:22-alpine AS build
RUN apk add --no-cache bash perl-utils
WORKDIR /app
COPY clients/typescript clients/typescript
COPY clients/web clients/web
COPY scripts/vps/build-console.sh scripts/vps/build-console.sh
RUN scripts/vps/build-console.sh

FROM scratch
COPY --from=build /app/clients/web/dist /dist
