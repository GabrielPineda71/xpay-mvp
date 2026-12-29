#!/usr/bin/env bash
# Disposable SQL on the exact GitHub-hosted QA branch only. No Azure target,
# provider credentials, API server, customer records or deployment commands.
set -euo pipefail

[[ "${GITHUB_ACTIONS:-}" == "true" ]] || { echo "REFUSED: GitHub Actions requerido"; exit 2; }
[[ "${RUNNER_ENVIRONMENT:-}" == "github-hosted" ]] || { echo "REFUSED: runner efimero requerido"; exit 2; }
[[ "${GITHUB_REPOSITORY:-}" == "GabrielPineda71/xpay-mvp" ]] || { echo "REFUSED: repositorio incorrecto"; exit 2; }
[[ "${GITHUB_REF:-}" == "refs/heads/qa/continuidad-financiera-20261130" ]] || { echo "REFUSED: rama QA incorrecta"; exit 2; }
[[ "${XPAY_CONTINUIDAD_QA_TESTS:-}" == "true" ]] || { echo "REFUSED: flag QA requerido"; exit 2; }
[[ "${ASPNETCORE_ENVIRONMENT:-}" == "QA" && "${DOTNET_ENVIRONMENT:-}" == "QA" ]] || { echo "REFUSED: ambiente QA requerido"; exit 2; }
[[ "${MIDECISOR_PRODUCTION_ENABLED:-}" == "false" ]] || { echo "REFUSED: MiDecisor produccion debe estar cerrado"; exit 2; }
[[ -n "${XPAY_QA_SQL_PASSWORD:-}" ]] || { echo "REFUSED: credencial SQL efimera ausente"; exit 2; }

# Validate without echoing a connection string. Refuse inherited real-provider
# credentials even though selected services use closed in-memory test clients.
python3 - <<'PY'
import os, sys
expected = ('Server=127.0.0.1,1433;Database=XPAY_CONTINUIDAD_QA;User Id=sa;Password='
    + os.environ['XPAY_QA_SQL_PASSWORD'] + ';TrustServerCertificate=True;Pooling=False;')
if os.environ.get('ConnectionStrings__XpayConnection') != expected:
    sys.exit('REFUSED: cadena SQL debe apuntar exactamente al contenedor QA local')
for key in ('MIDECISOR_CLIENT_ID','MIDECISOR_CLIENT_SECRET','MIDECISOR_USERNAME','MIDECISOR_PASSWORD',
    'VERIFF_API_KEY','VERIFF_SHARED_SECRET','PASSPORT_API_KEY','PASSPORT_API_SECRET',
    'AZURE_CLIENT_SECRET','AZURE_CLIENT_CERTIFICATE_PATH'):
    if os.environ.get(key):
        sys.exit('REFUSED: credencial externa innecesaria presente')
print('QA guard OK: SQL loopback efimero, sin credenciales de proveedores')
PY

sqlcmd_bin="$(command -v sqlcmd)"
export SQLCMDPASSWORD="${XPAY_QA_SQL_PASSWORD}"
readonly qa_host='127.0.0.1,1433'
readonly qa_database='XPAY_CONTINUIDAD_QA'

# This is a fresh container. An existing database is rejected rather than reused.
"$sqlcmd_bin" -S "$qa_host" -U sa -d master -b -C -Q "
SET NOCOUNT ON;
IF CONVERT(int,SERVERPROPERTY('EngineEdition')) NOT IN (2,3,4)
    THROW 59100, 'El motor no es SQL Server de prueba local.', 1;
IF DB_ID('XPAY_CONTINUIDAD_QA') IS NOT NULL
    THROW 59101, 'La base de continuidad ya existe; no se reutiliza.', 1;
CREATE DATABASE XPAY_CONTINUIDAD_QA;"

# The already deployed account/destination schemas must coexist with the new
# merchant schemas; do not validate only a historical pre-066 database order.
migration_files=()
for migration in database/[0-9][0-9][0-9]_*.sql; do
    case "${migration##*/}" in
        063_comercio_pasarela_qr.sql|064_pasarela_integraciones.sql|065_pasarela_piloto_privado.sql|068_pasarela_factura_pos_unica.sql|069_comercio_tarifas_cobro.sql|070_tesoreria_gastos.sql|071_tesoreria_control_cuenta.sql|072_tesoreria_cuentas_ledger.sql|073_tesoreria_aportes_empresa.sql|074_tesoreria_proteccion.sql) ;;
        *) migration_files+=("$migration") ;;
    esac
done
migration_files+=(database/063_comercio_pasarela_qr.sql database/064_pasarela_integraciones.sql database/065_pasarela_piloto_privado.sql database/068_pasarela_factura_pos_unica.sql database/069_comercio_tarifas_cobro.sql database/070_tesoreria_gastos.sql database/071_tesoreria_control_cuenta.sql database/072_tesoreria_cuentas_ledger.sql database/073_tesoreria_aportes_empresa.sql database/074_tesoreria_proteccion.sql)
for migration in "${migration_files[@]}"; do
    if [[ "${migration##*/}" == '008_seed_qa_dataset.sql' ]]; then
        echo 'Aplicando fixture CI sintetico en lugar del seed QA historico'
        "$sqlcmd_bin" -S "$qa_host" -U sa -d "$qa_database" -b -C -i scripts/ci/ci_admin_xpay_fixture.sql
    elif [[ "${migration##*/}" == '065_pasarela_piloto_privado.sql' ]]; then
        # Explicit context, same sqlcmd connection. Only this synthetic CI loader opts in.
        pilot_ci_script="$(mktemp)"
        trap 'rm -f "$pilot_ci_script"' EXIT
        printf "EXEC sys.sp_set_session_context @key=N'XPAY_PRIVATE_PILOT_DDL', @value=N'XPAY_CONTINUIDAD_QA';\n:r %s\n" "$migration" > "$pilot_ci_script"
        "$sqlcmd_bin" -S "$qa_host" -U sa -d "$qa_database" -b -C -i "$pilot_ci_script"
        rm -f "$pilot_ci_script"
        trap - EXIT
    else
        echo "Aplicando ${migration##*/} en contenedor QA"
        "$sqlcmd_bin" -S "$qa_host" -U sa -d "$qa_database" -b -C -i "$migration"
    fi
done

"$sqlcmd_bin" -S "$qa_host" -U sa -d "$qa_database" -b -C -Q "
SET NOCOUNT ON;
IF DB_NAME() <> 'XPAY_CONTINUIDAD_QA'
    THROW 59102, 'Catalogo QA incorrecto.', 1;
IF (SELECT COUNT(*) FROM dbo.ledger_cuentas WHERE id_unidad_negocio=1
    AND codigo IN ('210101','210204','110102') AND estado='ACTIVA') <> 3
    THROW 59103, 'Faltan cuentas ledger para continuidad QA.', 1;
PRINT 'SQL QA sintetico preparado; sin datos de produccion ni proveedores.';"
unset SQLCMDPASSWORD
