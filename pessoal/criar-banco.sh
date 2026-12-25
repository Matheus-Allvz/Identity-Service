#!/usr/bin/env bash
# A imagem do Postgres roda isto uma vez, ao criar o volume; o teste de restauração, no banco descartável dele.
# O serviço entra como identity, dono do banco e sem ser superusuário. O papel identity_app já nasce aqui: a migração o
# acharia pronto, e a restauração precisa dele antes do dump. Assim, identity não precisa de CREATEROLE.
set -euo pipefail
psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d postgres <<'SQL'
\getenv senha DB_PASSWORD
CREATE ROLE identity LOGIN PASSWORD :'senha';
CREATE ROLE identity_app NOLOGIN;
GRANT identity_app TO identity WITH ADMIN OPTION;
CREATE DATABASE identity OWNER identity;
SQL
