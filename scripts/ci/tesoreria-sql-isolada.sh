#!/usr/bin/env bash
# A separate disposable database is required: durable Treasury protection must
# not be weakened to hide its activation from unrelated historical fixtures.
set -euo pipefail
[[ "${GITHUB_ACTIONS:-}" == "true" && "${RUNNER_ENVIRONMENT:-}" == "github-hosted" ]] || { echo 'REFUSED: isolated GitHub runner required'; exit 2; }
[[ "${GITHUB_REPOSITORY:-}" == "GabrielPineda71/xpay-mvp" && "${XPAY_QA_SQL_REQUIRED:-}" == "true" ]] || { echo 'REFUSED: exact QA repository and SQL opt-in required'; exit 2; }
export SQLCMDPASSWORD="${SQLCMDPASSWORD:-${XPAY_QA_SQL_PASSWORD:-}}"
python3 - <<'PY'
import os, sys
source = os.environ.get('DB_NAME', 'XPAY_CONTINUIDAD_QA')
if source not in ('XPAY_MVP', 'XPAY_CONTINUIDAD_QA'):
    sys.exit('REFUSED: synthetic source catalog required')
password = os.environ.get('SQLCMDPASSWORD', '')
if not password:
    sys.exit('REFUSED: ephemeral credential missing')
prefix = 'Server=127.0.0.1,1433;Database='
suffix = ';User Id=sa;Password=' + password + ';TrustServerCertificate=True;'
expected = prefix + source + suffix + ('Pooling=False;' if source == 'XPAY_CONTINUIDAD_QA' else '')
treasury = prefix + 'XPAY_CONTINUIDAD_QA_TESORERIA' + suffix + 'Pooling=False;'
if os.environ.get('ConnectionStrings__XpayConnection') != expected or os.environ.get('ConnectionStrings__TesoreriaConnection') != treasury:
    sys.exit('REFUSED: exact disposable loopback connections required')
for key in ('PASSPORT_API_KEY', 'PASSPORT_API_SECRET', 'MIDECISOR_CLIENT_SECRET', 'VERIFF_SHARED_SECRET', 'AZURE_CLIENT_SECRET'):
    if os.environ.get(key):
        sys.exit('REFUSED: external credentials are unnecessary')
print('Treasury QA guard: isolated synthetic loopback catalogs verified')
PY
# Use a file: the reviewed container wrapper deliberately does not forward stdin.
# The only selected catalog names are fixed above; no credential enters SQL.
qa_treasury_input=$(mktemp)
trap 'rm -f "$qa_treasury_input"' EXIT
cat > "$qa_treasury_input" <<'SQL'
SET NOCOUNT ON;
IF CONVERT(int,SERVERPROPERTY('EngineEdition')) NOT IN(2,3,4)
 THROW 59770,'Disposable local SQL Server is required.',1;
DECLARE @source sysname=N'$(SourceCatalog)';
IF @source NOT IN(N'XPAY_MVP',N'XPAY_CONTINUIDAD_QA') OR DB_ID(@source) IS NULL
 THROW 59770,'Synthetic source catalog is unavailable.',1;
IF DB_ID(N'XPAY_CONTINUIDAD_QA_TESORERIA') IS NOT NULL
 THROW 59770,'Treasury QA catalog already exists; it must not be reused.',1;
IF (SELECT COUNT(*) FROM sys.master_files WHERE database_id=DB_ID(@source) AND type IN(0,1))<>2
 THROW 59770,'Unexpected synthetic source files.',1;
DECLARE @data sysname=(SELECT name FROM sys.master_files WHERE database_id=DB_ID(@source) AND type=0);
DECLARE @log sysname=(SELECT name FROM sys.master_files WHERE database_id=DB_ID(@source) AND type=1);
BACKUP DATABASE @source TO DISK=N'/var/opt/mssql/data/treasury-qa-only.bak' WITH COPY_ONLY, INIT;
DECLARE @restore nvarchar(max)=N'RESTORE DATABASE [XPAY_CONTINUIDAD_QA_TESORERIA]
 FROM DISK=N''/var/opt/mssql/data/treasury-qa-only.bak'' WITH MOVE '
 +QUOTENAME(@data,'''')+N' TO N''/var/opt/mssql/data/treasury-qa-only.mdf'', MOVE '
 +QUOTENAME(@log,'''')+N' TO N''/var/opt/mssql/data/treasury-qa-only_log.ldf'';';
EXEC sys.sp_executesql @restore;
IF DB_ID(N'XPAY_CONTINUIDAD_QA_TESORERIA') IS NULL THROW 59770,'Isolated Treasury catalog was not created.',1;
PRINT 'Treasury synthetic schema isolated; no production source or provider.';
SQL
sqlcmd -S 127.0.0.1,1433 -U sa -d master -b -C -v SourceCatalog="${DB_NAME:-XPAY_CONTINUIDAD_QA}" -i "$qa_treasury_input"
unset SQLCMDPASSWORD
