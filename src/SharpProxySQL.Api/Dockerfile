# 请参阅 https://aka.ms/customizecontainer 以了解如何自定义调试容器，以及 Visual Studio 如何使用此 Dockerfile 生成映像以更快地进行调试。

# 前端构建阶段：编译 Vue 控制台，产物直接写入 API 的 wwwroot（供 API 自托管）
FROM node:22-alpine AS frontend
WORKDIR /src
COPY frontend/package.json frontend/package-lock.json ./frontend/
RUN cd frontend && npm ci
COPY frontend/ ./frontend/
# vite 的输出目录是 ../src/SharpProxySQL.Api/wwwroot，先建目录再构建
RUN mkdir -p src/SharpProxySQL.Api && cd frontend && npm run build

# 此阶段用于在快速模式(默认为调试配置)下从 VS 运行时
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
# 控制面 5080 + 代理 33060（Development 下代理为 33061，需另映射）
EXPOSE 5080 33060


# 此阶段用于生成服务项目
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["src/SharpProxySQL.Api/SharpProxySQL.Api.csproj", "src/SharpProxySQL.Api/"]
COPY ["src/SharpProxySQL.Core/SharpProxySQL.Core.csproj", "src/SharpProxySQL.Core/"]
COPY ["src/SharpProxySQL.Data/SharpProxySQL.Data.csproj", "src/SharpProxySQL.Data/"]
COPY ["src/SharpProxySQL.MySql/SharpProxySQL.MySql.csproj", "src/SharpProxySQL.MySql/"]
COPY ["src/SharpProxySQL.Proxy/SharpProxySQL.Proxy.csproj", "src/SharpProxySQL.Proxy/"]
RUN dotnet restore "./src/SharpProxySQL.Api/SharpProxySQL.Api.csproj"
COPY . .
# 用前端阶段产物覆盖 wwwroot，确保镜像内始终是最新前端构建
COPY --from=frontend /src/src/SharpProxySQL.Api/wwwroot /src/src/SharpProxySQL.Api/wwwroot
WORKDIR "/src/src/SharpProxySQL.Api"
RUN dotnet build "./SharpProxySQL.Api.csproj" -c $BUILD_CONFIGURATION -o /app/build

# 此阶段用于发布要复制到最终阶段的服务项目
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./SharpProxySQL.Api.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

# 此阶段在生产中使用，或在常规模式下从 VS 运行时使用(在不使用调试配置时为默认值)
FROM base AS final
# 运行期需要在 /app 下创建 data/secrets/logs；先把目录建好并交给非 root 用户，
# 否则以 APP_UID 启动会因 /app 归 root 所有而无法写入（设计 4.2 / 19.1）。
USER root
WORKDIR /app
COPY --from=publish /app/publish .
RUN mkdir -p /app/data /app/secrets /app/logs && chown -R $APP_UID:$APP_UID /app
USER $APP_UID
ENTRYPOINT ["dotnet", "SharpProxySQL.Api.dll"]
