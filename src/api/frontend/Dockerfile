# The vPole web console: ghcr.io/vpole-cloud/vpole-console.
# Build from the repository root, like the other vPole images:
#   docker build -f src/api/frontend/Dockerfile -t vpole-console .
# The image serves the static console with nginx as an unprivileged user on port 8080. At start-up
# it writes /config.js from VPOLE_* variables (container/40-vpole-config.sh), so one image serves
# any domain. Route /api and the realtime hub to vpole-server on the same origin.
FROM docker.io/library/node:24-alpine AS build
WORKDIR /src
COPY src/api/frontend/package.json src/api/frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/api/frontend/ ./
RUN npm run build

FROM docker.io/nginxinc/nginx-unprivileged:1.29-alpine AS final
COPY src/api/frontend/container/nginx.conf /etc/nginx/conf.d/default.conf
COPY --chmod=0755 src/api/frontend/container/40-vpole-config.sh /docker-entrypoint.d/40-vpole-config.sh
COPY --from=build /src/dist /usr/share/nginx/html
EXPOSE 8080
