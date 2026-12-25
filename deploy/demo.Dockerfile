# The Vue reference application, built from the locked package-lock.json and served by a non-root web server.
# Build context: the repository root (filtered by /.dockerignore).
FROM node:24-bookworm-slim AS build
WORKDIR /repo
COPY package.json package-lock.json tsconfig.base.json ./
COPY packages/client/package.json packages/client/
COPY apps/demo/package.json apps/demo/
RUN npm ci --no-audit --no-fund
COPY packages/client/ packages/client/
COPY apps/demo/ apps/demo/
RUN npm run build --workspace @moav/client && npm run build --workspace @moav/demo

FROM nginxinc/nginx-unprivileged:1.29-alpine AS demo
COPY deploy/nginx/default.conf /etc/nginx/conf.d/default.conf
COPY --from=build /repo/apps/demo/dist/ /usr/share/nginx/html/
USER 101
EXPOSE 8080
