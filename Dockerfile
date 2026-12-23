FROM mcr.microsoft.com/dotnet/sdk:10.0.402 AS build
WORKDIR /src
COPY . .
# O chmod: clonado com umask 077, o publicado sairia ilegível para o usuário sem root.
RUN dotnet publish src/IdentityService/IdentityService.csproj -c Release -o /app && chmod -R a+rX /app
FROM mcr.microsoft.com/dotnet/aspnet:10.0.13
WORKDIR /app
COPY --from=build /app .
# Utilitario minimo de saude, sem pacotes extras (nenhuma superficie nova para o Trivy). A infra testa /health de
# dentro do container com curl, wget ou python3, que a imagem aspnet nao traz: curl e wget apontam para este script.
COPY src/IdentityService/healthcheck/healthcheck.sh /usr/local/bin/healthcheck
RUN sed -i 's/\r$//' /usr/local/bin/healthcheck \
 && chmod 0755 /usr/local/bin/healthcheck \
 && ln -s /usr/local/bin/healthcheck /usr/local/bin/curl \
 && ln -s /usr/local/bin/healthcheck /usr/local/bin/wget
# Usuário app da imagem aspnet: o serviço não grava em disco e a porta 8080 não pede root.
USER $APP_UID
ENTRYPOINT ["dotnet", "IdentityService.dll"]
