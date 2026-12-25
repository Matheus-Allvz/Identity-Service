# O contexto é a raiz do repositório: docker build -f src/AuthGateway/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0.402 AS build
WORKDIR /src
COPY . .
# O chmod: clonado com umask 077, o publicado sairia ilegível para o usuário sem root.
RUN dotnet publish src/AuthGateway/AuthGateway.csproj -c Release -o /app && chmod -R a+rX /app
FROM mcr.microsoft.com/dotnet/aspnet:10.0.13
# É a pasta publicada: fora dela, o wwwroot não é achado e as telas saem sem estilo.
WORKDIR /app
COPY --from=build /app .
COPY src/IdentityService/healthcheck/healthcheck.sh /usr/local/bin/healthcheck
RUN sed -i 's/\r$//' /usr/local/bin/healthcheck && chmod 0755 /usr/local/bin/healthcheck
USER $APP_UID
ENTRYPOINT ["dotnet", "AuthGateway.dll"]
