# Deliberately wrong: runs as root and installs npm packages without the lockfile.
FROM example.invalid/base:1 AS gateway
USER root

FROM example.invalid/base:1 AS demo
COPY . .
RUN npm install
