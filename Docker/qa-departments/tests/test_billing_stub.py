"""Unit tests for the local QA stack stub Billing API (stack/billing_stub.py)."""
from __future__ import annotations

import datetime as dt
import json
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from pathlib import Path

from seeder.billing_stub import BillingStubState, create_server


class BillingStubTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmpdir = tempfile.TemporaryDirectory()
        self.manifest = Path(self.tmpdir.name) / 'docs-departments.json'
        self._write_manifest([42, 43])
        self.api_key = 'test-internal-billing-key'
        self.state = BillingStubState(manifest_path=self.manifest, api_key=self.api_key)
        self.server = create_server(('127.0.0.1', 0), self.state)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self) -> None:
        self.server.shutdown()
        self.server.server_close()
        self.tmpdir.cleanup()

    def _write_manifest(self, dept_ids: list[int]) -> None:
        data = {'version': 1, 'departments': [{'departmentId': d, 'scenario': f'doc-{d}'} for d in dept_ids]}
        self.manifest.write_text(json.dumps(data), encoding='utf-8')

    def _req(self, method: str, path: str, body: dict | None = None, api_key: str | None = 'USE_DEFAULT') -> tuple[int, object]:
        url = f'http://127.0.0.1:{self.port}{path}'
        headers = {'Content-Type': 'application/json'}
        if api_key == 'USE_DEFAULT':
            headers['X-API-Key'] = self.api_key
        elif api_key is not None:
            headers['X-API-Key'] = api_key
        data = json.dumps(body).encode('utf-8') if body is not None else None
        req = urllib.request.Request(url, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=5) as resp:
                return resp.status, json.loads(resp.read().decode('utf-8'))
        except urllib.error.HTTPError as err:
            try:
                raw = err.read().decode('utf-8')
                code = err.code
            finally:
                err.close()
            try:
                parsed = json.loads(raw) if raw else None
            except json.JSONDecodeError:
                parsed = raw
            return code, parsed

    def test_api_key_enforcement(self) -> None:
        status, _ = self._req('GET', '/api/Billing/GetCurrentPlanForDepartment?departmentId=42', api_key=None)
        self.assertEqual(status, 401)
        status2, _ = self._req('GET', '/api/Billing/GetCurrentPlanForDepartment?departmentId=42', api_key='wrong')
        self.assertEqual(status2, 401)

    def test_paid_dept_returns_entity_plan_36_and_all_requested_addons(self) -> None:
        status, body = self._req('GET', '/api/Billing/GetCurrentPlanForDepartment?departmentId=42')
        self.assertEqual(status, 200)
        self.assertEqual(body['Status'], 'OK')
        plan = body['Data']
        self.assertEqual(plan['PlanId'], 36)
        self.assertGreater(plan['Cost'], 0)
        self.assertFalse(plan['IsFree'])
        self.assertEqual(plan['PlanLimits'][0]['LimitType'], 6)
        self.assertGreaterEqual(plan['Quantity'], 50)

        requested_ids = [
            '6f4c5f8b-584d-4291-8a7d-29bf97ae6aa9',  # PTT
            '65516545-bf65-47ce-9e3a-abaf18409d88',  # WorkforcePro
            '7d4e2b91-3c58-4f0a-9e16-5b8a2c4d7f93',  # LMS
            'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',  # Arbitrary DB-seeded ReadinessPro GUID
        ]
        status, addon_body = self._req(
            'POST',
            '/api/Billing/GetCurrentPaymentAddonsForDepartmentPost',
            {'DepartmentId': 42, 'PlanAddonIds': requested_ids},
        )
        self.assertEqual(status, 200)
        self.assertEqual(addon_body['Status'], 'OK')
        addons = addon_body['Data']
        self.assertEqual([a['PlanAddonId'] for a in addons], requested_ids)
        now = dt.datetime.now(dt.timezone.utc)
        for addon in addons:
            self.assertEqual(addon['DepartmentId'], 42)
            self.assertNotEqual(addon['TransactionId'].upper(), 'SYSTEM')
            self.assertFalse(addon['IsCancelled'])
            self.assertGreaterEqual(addon['Quantity'], 20)
            ending = dt.datetime.fromisoformat(addon['EndingOn'].replace('Z', '+00:00'))
            self.assertGreater(ending, now + dt.timedelta(days=30))
            self.assertLess(ending.year, 9999)

    def test_free_dept_returns_empty_addons_http_200(self) -> None:
        # CRITICAL: Must be HTTP 200 with Data: [], NEVER 404 (otherwise Core marks EntitlementUnavailable).
        status, body = self._req(
            'POST',
            '/api/Billing/GetCurrentPaymentAddonsForDepartmentPost',
            {'DepartmentId': 1, 'PlanAddonIds': ['65516545-bf65-47ce-9e3a-abaf18409d88']},
        )
        self.assertEqual(status, 200)
        self.assertEqual(body, {'Status': 'OK', 'Data': []})

        plan_status, _ = self._req('GET', '/api/Billing/GetCurrentPlanForDepartment?departmentId=1')
        self.assertEqual(plan_status, 404)

    def test_get_all_addon_plans_by_type_never_404s(self) -> None:
        for addon_type in range(1, 10):
            status, body = self._req('GET', f'/api/Billing/GetAllAddonPlansByType?type={addon_type}')
            self.assertEqual(status, 200, f'type={addon_type}')
            self.assertEqual(body['Status'], 'OK')
            self.assertTrue(len(body['Data']) >= 1, f'empty catalog for type={addon_type}')
            self.assertEqual(body['Data'][0]['AddonType'], addon_type)

    def test_raw_addon_billing_proxies(self) -> None:
        for ctrl in ('ReadinessProBilling', 'BusinessOperationsBilling', 'IncidentBackOfficeBilling', 'AiBilling'):
            st, data = self._req('GET', f'/api/{ctrl}/Status?departmentId=42')
            self.assertEqual(st, 200, ctrl)
            self.assertNotIn('Data', data)
            self.assertTrue(data['Active'])
            self.assertGreater(data['MonthlyAmount'], 0)

            st_free, data_free = self._req('GET', f'/api/{ctrl}/Status?departmentId=1')
            self.assertEqual(st_free, 200, ctrl)
            self.assertFalse(data_free['Active'])

        st, dn = self._req('GET', '/api/DedicatedNumberBilling/Status?departmentId=42')
        self.assertEqual(st, 200)
        self.assertTrue(dn['Active'])
        self.assertTrue(dn['HasEntityPlan'])
        self.assertEqual(dn['Currency'], 'USD')

        st, adp = self._req('GET', '/api/AdpBilling/Status?departmentId=42')
        self.assertEqual(st, 200)
        self.assertTrue(adp['Active'])
        self.assertIn('YearlyAmount', adp)
        self.assertGreater(adp['YearlyAmount'], 0)

        for ctrl in ('LmsBilling', 'WorkforceProBilling'):
            st, pack = self._req('GET', f'/api/{ctrl}/Status?departmentId=42')
            self.assertEqual(st, 200, ctrl)
            self.assertTrue(pack['Active'])
            self.assertTrue(pack['HasEntityPlan'])
            self.assertEqual(pack['Currency'], 'USD')
            self.assertEqual(pack['PackSize'], 25)
            self.assertTrue(len(pack['Tiers']) >= 1)
            self.assertGreaterEqual(pack['Packs'], 20)

            st_q, quote = self._req('GET', f'/api/{ctrl}/Quote?departmentId=42&packs=20&minimumForSeats=5')
            self.assertEqual(st_q, 200, ctrl)
            self.assertEqual(quote['Packs'], 20)
            self.assertEqual(quote['Seats'], 500)

            st_f, pack_f = self._req('GET', f'/api/{ctrl}/Status?departmentId=1')
            self.assertEqual(st_f, 200, ctrl)
            self.assertFalse(pack_f['Active'])
            self.assertEqual(pack_f['Packs'], 0)

    def test_manifest_hot_reload(self) -> None:
        st_before, _ = self._req('GET', '/api/Billing/GetCurrentPlanForDepartment?departmentId=99')
        self.assertEqual(st_before, 404)
        self._write_manifest([42, 43, 99])
        # Bump mtime explicitly so same-second filesystem granularity still triggers reload
        import os
        t = self.manifest.stat().st_mtime + 2
        os.utime(self.manifest, (t, t))
        st_after, body = self._req('GET', '/api/Billing/GetCurrentPlanForDepartment?departmentId=99')
        self.assertEqual(st_after, 200)
        self.assertEqual(body['Data']['PlanId'], 36)


if __name__ == '__main__':
    unittest.main()
