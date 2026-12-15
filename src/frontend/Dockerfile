FROM node:26-alpine AS base
WORKDIR /app
ENV PNPM_HOME="/pnpm"
ENV PATH="$PNPM_HOME:$PATH"
# Node 25+ no longer bundles corepack; it provides the pnpm that package.json pins.
RUN npm install -g corepack@0.37.0 && corepack enable
COPY package.json pnpm-lock.yaml .npmrc ./

FROM base AS prod-deps
RUN --mount=type=cache,id=pnpm,target=/pnpm/store pnpm install --prod --frozen-lockfile

FROM base AS builder
RUN --mount=type=cache,id=pnpm,target=/pnpm/store pnpm install --frozen-lockfile
COPY . .

RUN pnpm run build

FROM node:26-alpine
WORKDIR /app
COPY --from=prod-deps /app/node_modules node_modules/
COPY --from=builder /app/build build/
COPY package.json .
EXPOSE 3000
ENV NODE_ENV=production
ENV PORT=3000
USER node
CMD [ "node", "build" ]
