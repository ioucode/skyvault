# 在仓库根目录构建:docker build -f server/Dockerfile .
# 编译阶段跑在构建机本身的架构上,Go 靠 GOOS/GOARCH 交叉编译,不需要 QEMU(以前 arm64 在 QEMU 里编要 7 分钟以上)。
# 依赖下载在 ARG TARGETARCH 之前，两个架构共用这一层。
FROM --platform=$BUILDPLATFORM golang:1.27-alpine AS build
WORKDIR /src
COPY server/go.mod server/go.sum ./
RUN go mod download
COPY server/ .
ARG TARGETOS TARGETARCH
RUN CGO_ENABLED=0 GOOS=$TARGETOS GOARCH=$TARGETARCH go build -trimpath -ldflags="-s -w" -o /out/cs2sync-server .

FROM gcr.io/distroless/static-debian12:nonroot
COPY --from=build /out/cs2sync-server /cs2sync-server
USER nonroot:nonroot
EXPOSE 8080
ENTRYPOINT ["/cs2sync-server"]
