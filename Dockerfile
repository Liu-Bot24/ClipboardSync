FROM node:22-alpine AS base

WORKDIR /app

COPY package.json package-lock.json ./
RUN npm ci --omit=dev

COPY src ./src

ENV NODE_ENV=production
EXPOSE 8787

CMD ["npm", "start"]

FROM base AS mobile
RUN apk add --no-cache openssl
COPY mobile-hub/package*.json ./mobile-hub/
RUN npm ci --prefix mobile-hub --omit=dev --ignore-scripts
COPY mobile-hub/*.js ./mobile-hub/
EXPOSE 8788

FROM base AS desktop

