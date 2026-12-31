import importlib.util
from pathlib import Path
import unittest
from xml.etree import ElementTree as ET

spec=importlib.util.spec_from_file_location("guard",Path(__file__).with_name("verify-merchant-qr-sql.py"))
guard=importlib.util.module_from_spec(spec);spec.loader.exec_module(guard)
URI="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"


def sample():
    root=ET.Element("{"+URI+"}TestRun");rows=ET.SubElement(root,"{"+URI+"}Results");defs=ET.SubElement(root,"{"+URI+"}TestDefinitions")
    for cls,count in guard.REQUIRED.items():
        class_name="Xpay.Api.Tests."+(cls if "." in cls else "Services."+cls)
        for number in range(count):
            name=f"{class_name}.Synthetic{number}"
            ET.SubElement(rows,"{"+URI+"}UnitTestResult",testName=name,testId=name,outcome="Passed")
            d=ET.SubElement(defs,"{"+URI+"}UnitTest",id=name)
            ET.SubElement(d,"{"+URI+"}TestMethod",className=class_name,name=f"Synthetic{number}",codeBase="/home/runner/work/xpay-mvp/xpay-mvp/backend/Xpay.Api.Tests/bin/Release/net8.0/Xpay.Api.Tests.dll")
    return root


class GuardTests(unittest.TestCase):
    def test_all_reviewed_families_are_required(self):
        self.assertEqual(sum(guard.REQUIRED.values()),guard.validate(sample())["requiredSqlResults"])

    def test_missing_old_breb_case_cannot_be_hidden_by_new_gateway_cases(self):
        root=sample();rows=root.find("t:Results",guard.NS)
        rows.remove(next(r for r in rows if ".BrebDestinoOperacionSqlTests." in r.get("testName")))
        with self.assertRaises(ValueError):guard.validate(root)

    def test_each_new_financial_family_is_mandatory(self):
        for cls in ("ComercioPasarelaTarifasSqlTests","ComercioTarifaConfiguracionSqlTests","ComercioTarifaMigracionSqlTests","BrebLlaveAutomaticaSqlTests","PasarelaAdministradoresAprobadosSqlTests","WalletRecargaBrebSqlTests","WalletQrVigenciaSqlTests"):
            root=sample();rows=root.find("t:Results",guard.NS)
            rows.remove(next(r for r in rows if f".{cls}." in r.get("testName")))
            with self.assertRaises(ValueError):guard.validate(root)

    def test_skip_or_failure_is_not_success(self):
        for outcome in ("NotExecuted","Failed"):
            root=sample();root.find("t:Results",guard.NS)[0].set("outcome",outcome)
            with self.assertRaises(ValueError):guard.validate(root)

    def test_local_early_return_trx_cannot_attest_sql(self):
        root=sample();root.find("t:TestDefinitions",guard.NS)[0][0].set("codeBase","/private/tmp/local-tests.dll")
        with self.assertRaises(ValueError):guard.validate(root)

    def test_duplicate_cannot_replace_a_missing_case(self):
        root=sample();rows=root.find("t:Results",guard.NS);rows[1].set("testName",rows[0].get("testName"));rows[1].set("testId",rows[0].get("testId"))
        with self.assertRaises(ValueError):guard.validate(root)


if __name__=="__main__":unittest.main()
