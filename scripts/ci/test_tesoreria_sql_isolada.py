"""Offline guards only: the fake sqlcmd cannot connect to any database."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).with_name('tesoreria-sql-isolada.sh').resolve()


class IsolatedTreasuryGuardTests(unittest.TestCase):
    def run_guard(self, changes=None):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            fake = root / 'sqlcmd'
            fake.write_text('#!/bin/sh\nprintf "%s\\n" "$@" > "$QA_GUARD_ARGS"\nwhile [ "$#" -gt 0 ]; do\n if [ "$1" = "-i" ]; then shift; cat "$1" > "$QA_GUARD_CAPTURE"; exit 0; fi\n shift\ndone\nexit 2\n')
            fake.chmod(0o700)
            password = 'unit-only-ephemeral-not-a-credential'
            env = {'PATH': td + ':' + os.environ['PATH'], 'GITHUB_ACTIONS': 'true',
                'RUNNER_ENVIRONMENT': 'github-hosted', 'GITHUB_REPOSITORY': 'GabrielPineda71/xpay-mvp',
                'XPAY_QA_SQL_REQUIRED': 'true', 'SQLCMDPASSWORD': password, 'DB_NAME': 'XPAY_MVP',
                'ConnectionStrings__XpayConnection': 'Server=127.0.0.1,1433;Database=XPAY_MVP;User Id=sa;Password=' + password + ';TrustServerCertificate=True;',
                'ConnectionStrings__TesoreriaConnection': 'Server=127.0.0.1,1433;Database=XPAY_CONTINUIDAD_QA_TESORERIA;User Id=sa;Password=' + password + ';TrustServerCertificate=True;Pooling=False;',
                'QA_GUARD_CAPTURE': str(root / 'captured.sql'), 'QA_GUARD_ARGS': str(root / 'args.txt')}
            env.update(changes or {})
            result = subprocess.run(['bash', str(SCRIPT)], env=env, capture_output=True, text=True, timeout=10)
            called = (root / 'captured.sql').exists()
            text = (root / 'captured.sql').read_text() if called else ''
            args = (root / 'args.txt').read_text() if called else ''
            self.assertNotIn(password, result.stdout + result.stderr + text + args)
            return result, called, text, args

    def test_good_scope_passes_only_fixed_local_target_to_fake(self):
        result, called, text, args = self.run_guard()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(called)
        self.assertIn('127.0.0.1,1433', args)
        self.assertIn('SourceCatalog=XPAY_MVP', args)
        self.assertIn('DB_ID(N\'XPAY_CONTINUIDAD_QA_TESORERIA\') IS NOT NULL', text)
        self.assertIn('EngineEdition', text)
        self.assertIn('COPY_ONLY', text)

    def test_all_unapproved_inputs_stop_before_sql(self):
        cases = [ {'GITHUB_ACTIONS': 'false'}, {'RUNNER_ENVIRONMENT': 'self-hosted'},
            {'GITHUB_REPOSITORY': 'other/repo'}, {'XPAY_QA_SQL_REQUIRED': 'false'},
            {'SQLCMDPASSWORD': ''}, {'DB_NAME': 'production'},
            {'ConnectionStrings__XpayConnection': 'Server=external.example;Database=XPAY_MVP'},
            {'ConnectionStrings__TesoreriaConnection': 'Server=127.0.0.1;Database=XPAY_MVP'},
            {'PASSPORT_API_KEY': 'unit-unneeded-provider-setting'} ]
        for change in cases:
            with self.subTest(change=list(change)):
                result, called, _, _ = self.run_guard(change)
                self.assertNotEqual(0, result.returncode)
                self.assertFalse(called)


if __name__ == '__main__':
    unittest.main()
