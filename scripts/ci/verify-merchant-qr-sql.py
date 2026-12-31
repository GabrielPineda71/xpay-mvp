#!/usr/bin/env python3
"""Fail closed if the real ephemeral CI run omitted a reviewed SQL family.

This is a CI coverage guard, not standalone deployment proof. Release evidence
must additionally pin GitHub run/jobs, exact checkout/tree and the raw artifact.
"""
import collections
import json
import os
import re
import sys
from xml.etree import ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
REQUIRED = {
    "WalletRecargaBrebSqlTests": 53,
    "WalletQrVigenciaSqlTests": 11,
    "LibranzaRecaudoGenerarQrTests": 18,
    "LibranzaRecaudoWebhookReferenciaTests": 19,
    "PasarelaCiudadQrSqlTests": 2,
    "TesoreriaRegistroSqlTests": 4,
    "TesoreriaMigracionSqlTests": 5,
    "TesoreriaContabilidadPagoSqlTests": 6,
    "TesoreriaCoberturaConcurrenciaSqlTests": 2,
    "TesoreriaRecuperacionSqlTests": 5,
    "TesoreriaAporteSqlTests": 14,
    "TesoreriaFlujosActivosSqlTests": 16,
    "TesoreriaPasarelaActivaSqlTests": 1,
    "TesoreriaProteccionSqlTests": 8,
    "TesoreriaInstalacionPreservacionSqlTests": 1,
    "AccesoNegocioInvitacionSqlTests": 21,
    "AccesoNegocioMigracionSqlTests": 18,
    "BrebDestinoOperacionSqlTests": 57,
    "BrebDestinoOperacionMigracionSqlTests": 13,
    "BrebLlaveAutomaticaSqlTests": 20,
    "ComercioPasarelaContinuidadSqlTests": 20,
    "ComercioPasarelaTarifasSqlTests": 17,
    "ComercioTarifaConfiguracionSqlTests": 9,
    "ComercioTarifaMigracionSqlTests": 14,
    "PasarelaApiSqlHttpTests": 3,
    "PasarelaFechasUtcSqlTests": 1,
    "PasarelaMigracionSqlTests": 9,
    "PasarelaPilotoSqlTests": 2,
    "PasarelaQrRecoveryWorkerSqlTests": 6,
    "PasarelaRecuperacionQrSqlTests": 6,
    "PasarelaPosSqlTests": 4,
    "PasarelaAccesoNegocioSqlTests": 5,
    "PasarelaAdministradoresAprobadosSqlTests": 20,
    "PasarelaActualizacionSqlTests": 9,
    "PasarelaNotificacionDeliverySqlTests": 4,
    "PrivatePilotTienda.PrivatePilotSqlTests": 11,
    "PrivatePilotTienda.PrivatePilotAccessSqlTests": 1,
    "PrivatePilotTienda.PrivatePilotInlineSqlTests": 8,
}


def validate(root):
    rows = root.findall("t:Results/t:UnitTestResult", NS)
    if not rows or any(r.get("outcome") != "Passed" for r in rows):
        raise ValueError("No failed, skipped or incomplete result is release evidence.")
    checked = {}
    names = set()
    definitions = {d.get("id"): d for d in root.findall("t:TestDefinitions/t:UnitTest", NS)}
    for short_name, count in REQUIRED.items():
        prefix = "Xpay.Api.Tests." + (short_name if "." in short_name else "Services." + short_name) + "."
        focused = [r for r in rows if r.get("testName", "").startswith(prefix)]
        if len(focused) != count:
            raise ValueError(f"Required SQL family {short_name}: expected {count}, observed {len(focused)}.")
        for result in focused:
            name = result.get("testName")
            if name in names:
                raise ValueError("Duplicate SQL case.")
            names.add(name)
            definition = definitions.get(result.get("testId"))
            method = definition.find("t:TestMethod", NS) if definition is not None else None
            if method is None or not method.get("codeBase", "").startswith("/home/runner/work/xpay-mvp/xpay-mvp/"):
                raise ValueError("SQL evidence must come from this GitHub Ubuntu checkout, not a local early-return run.")
            if method.get("className", "") + "." + method.get("name", "") != name.split("(", 1)[0]:
                raise ValueError("SQL result/definition mismatch.")
        checked[short_name] = len(focused)
    return {"state": "REQUIRED_SQL_FAMILIES_EXECUTED", "requiredSqlResults": sum(checked.values()),
            "passedTotal": len(rows), "skipped": 0, "families": checked,
            "proofBoundary": "CI-only coverage guard; exact source and official GitHub artifact are verified separately."}


def main():
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise ValueError("Actual GitHub CI is required; local tests cannot attest SQL execution.")
    connection = os.environ.get("ConnectionStrings__XpayConnection", "")
    if not re.search(r"(?:\A|;)\s*Server=(?:localhost|127\.0\.0\.1),1433\s*;", connection, re.I) or not re.search(
        r"(?:\A|;)\s*Database=(?:XPAY_MVP|XPAY_CONTINUIDAD_QA)\s*;", connection, re.I):
        raise ValueError("Only the disposable loopback CI database is permitted.")
    if len(sys.argv) != 2:
        raise ValueError("Supply one raw TRX path.")
    treasury = os.environ.get("ConnectionStrings__TesoreriaConnection", "")
    if not re.search(r"(?:\A|;)\s*Server=(?:localhost|127\.0\.0\.1),1433\s*;", treasury, re.I) or not re.search(
        r"(?:\A|;)\s*Database=XPAY_CONTINUIDAD_QA_TESORERIA\s*;", treasury, re.I):
        raise ValueError("Treasury SQL must use its separate disposable loopback catalog.")
    print(json.dumps(validate(ET.parse(sys.argv[1]).getroot()), sort_keys=True))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ET.ParseError, ValueError) as error:
        print("SQL coverage refused: " + str(error), file=sys.stderr)
        sys.exit(1)
