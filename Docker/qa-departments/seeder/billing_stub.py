#!/usr/bin/env python3
"""Local stub Billing API for Core's QA Docker stack.

Unlocks Entity Plan (PlanId=36) and all paid add-ons exclusively for the department IDs
listed in the doc-showcase manifest (default: /out/docs-departments.json), while returning
clean Free-plan / empty-addon responses for all other departments so the 15 QA regression
scenarios stay completely unaffected.
"""
from __future__ import annotations

import datetime as dt
import json
import os
import sys
import threading
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

# Fixed PlanAddonIds from Core/Resgrid.Config (and a deterministic fallback for ReadinessPro,
# which is DB-seeded in M0190; POST GetCurrentPaymentAddonsForDepartmentPost also echoes every
# requested PlanAddonId so DB-seeded GUIDs always match).
ADDON_CATALOG: dict[int, dict[str, Any]] = {
    1: {'id': '6f4c5f8b-584d-4291-8a7d-29bf97ae6aa9', 'name': 'PTT 10-User Pack', 'cost': 25.0, 'ext': 'price_stub_ptt'},
    2: {'id': '6d1f0c3a-9b7e-4e52-8a1d-3f2c7b9e5a61', 'name': 'Advanced Data Protection', 'cost': 500.0, 'ext': 'price_stub_adp'},
    3: {'id': '9a4b7c12-3e5f-4a8d-9c21-1f6e8d4b2a90', 'name': 'Readiness Pro', 'cost': 150.0, 'ext': 'price_stub_readiness'},
    4: {'id': '8c2f0d6e-5b1a-4f2e-9d3c-7a6b5e4d3c2b', 'name': 'Business Operations', 'cost': 150.0, 'ext': 'price_stub_bizops'},
    5: {'id': 'e8bb4e6a-d61b-4654-844f-1afb25b60e93', 'name': 'Enhanced AI', 'cost': 100.0, 'ext': 'price_stub_ai'},
    6: {'id': '4e7b2c19-6d3a-4f85-b1c0-9a2e5d7f3b61', 'name': 'Incident Back Office', 'cost': 200.0, 'ext': 'price_stub_ibo'},
    7: {'id': '3b1c7f0e-5d2a-4c86-9a4e-7f2d1e6b8c40', 'name': 'Dedicated Inbound Number', 'cost': 25.0, 'ext': 'price_stub_number'},
    8: {'id': '65516545-bf65-47ce-9e3a-abaf18409d88', 'name': 'Workforce Pro Pack', 'cost': 50.0, 'ext': 'price_stub_workforce'},
    9: {'id': '7d4e2b91-3c58-4f0a-9e16-5b8a2c4d7f93', 'name': 'LMS Pack', 'cost': 50.0, 'ext': 'price_stub_lms'},
}
ADDON_BY_ID = {v['id'].lower(): (k, v) for k, v in ADDON_CATALOG.items()}
ADDON_BY_EXT = {v['ext']: (k, v) for k, v in ADDON_CATALOG.items()}

FLAT_ADDON_AMOUNTS: dict[str, float] = {
    'ReadinessProBilling': 150.0,
    'BusinessOperationsBilling': 150.0,
    'IncidentBackOfficeBilling': 200.0,
    'AiBilling': 100.0,
}

PACK_TIERS = [
    {'FirstPack': 1, 'LastPack': 4, 'UnitAmount': 50.0},
    {'FirstPack': 5, 'LastPack': None, 'UnitAmount': 40.0},
]


def _iso_utc(delta_days: int) -> str:
    ts = dt.datetime.now(dt.timezone.utc).replace(microsecond=0) + dt.timedelta(days=delta_days)
    return ts.isoformat().replace('+00:00', 'Z')


def _entity_plan() -> dict[str, Any]:
    return {
        'PlanId': 36,
        'Name': 'Entity Plan (Yearly)',
        'Cost': 2400.0,
        'Frequency': 3,
        'Quantity': 50,
        'IsCancelled': False,
        'IsFree': False,
        'EndingOn': _iso_utc(365),
        'PlanLimits': [
            {'PlanLimitId': 100, 'PlanId': 36, 'LimitType': 6, 'LimitValue': 10},
        ],
    }


def _plan_addon_dto(addon_type: int, item: dict[str, Any]) -> dict[str, Any]:
    return {
        'PlanAddonId': item['id'],
        'PlanId': 36,
        'AddonType': addon_type,
        'Cost': item['cost'],
        'ExternalId': item['ext'],
        'TestExternalId': f'{item["ext"]}_test',
        'IsCancelled': False,
        'EndingOn': _iso_utc(365),
    }


def _payment_dto(dept_id: int) -> dict[str, Any]:
    return {
        'PaymentId': 10000 + dept_id,
        'DepartmentId': dept_id,
        'PlanId': 36,
        'Method': 1,
        'IsTrial': False,
        'IsUpgrade': False,
        'Description': 'Entity Plan (Yearly)',
        'PurchaseOn': _iso_utc(-30),
        'EffectiveOn': _iso_utc(-30),
        'EndingOn': _iso_utc(365),
        'Amount': 2400.0,
        'TransactionId': f'stub_plan_{dept_id}',
        'Successful': True,
        'Cancelled': False,
        'SubscriptionId': f'sub_stub_{dept_id}',
        'Quantity': 50,
        'Plan': _entity_plan(),
    }


def _payment_addon_dto(dept_id: int, plan_addon_id: str) -> dict[str, Any]:
    info = ADDON_BY_ID.get(plan_addon_id.lower())
    desc = info[1]['name'] if info else 'Resgrid Add-on'
    cost = info[1]['cost'] if info else 50.0
    short = plan_addon_id.replace('-', '')[:8]
    return {
        'PaymentAddonId': f'pa_stub_{dept_id}_{short}',
        'DepartmentId': dept_id,
        'PlanAddonId': plan_addon_id,
        'PurchaseOn': _iso_utc(-30),
        'EffectiveOn': _iso_utc(-30),
        'EndingOn': _iso_utc(365),
        'Amount': cost,
        'Description': desc,
        'TransactionId': f'stub_txn_{dept_id}_{short}',
        'SubscriptionId': f'sub_stub_{dept_id}_{short}',
        'IsCancelled': False,
        'Quantity': 20,
    }


class BillingStubState:
    def __init__(self, manifest_path: Path, api_key: str = '', extra_paid_ids: set[int] | None = None) -> None:
        self.manifest_path = manifest_path
        self.api_key = api_key
        self.extra_paid_ids = set(extra_paid_ids or set())
        self._lock = threading.Lock()
        self._mtime: float | None = None
        self._manifest_ids: set[int] = set()
        self._reload_locked()

    def _reload_locked(self) -> None:
        try:
            stat = self.manifest_path.stat()
        except OSError:
            self._mtime = None
            self._manifest_ids = set()
            return
        if self._mtime == stat.st_mtime:
            return
        try:
            payload = json.loads(self.manifest_path.read_text(encoding='utf-8'))
            self._manifest_ids = {
                int(d['departmentId'])
                for d in payload.get('departments', [])
                if 'departmentId' in d
            }
            self._mtime = stat.st_mtime
        except (OSError, ValueError, KeyError, TypeError):
            pass

    def is_paid(self, department_id: int) -> bool:
        with self._lock:
            self._reload_locked()
            return department_id in self._manifest_ids or department_id in self.extra_paid_ids


def _pack_monthly(packs: int) -> float:
    total = 0.0
    for i in range(1, max(packs, 0) + 1):
        total += 50.0 if i <= 4 else 40.0
    return total


def create_server(address: tuple[str, int], state: BillingStubState) -> ThreadingHTTPServer:
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt: str, *args: Any) -> None:  # noqa: A002
            if os.environ.get('BILLING_STUB_QUIET') != '1':
                sys.stderr.write(f'[billing-stub] {self.address_string()} - {fmt % args}\n')

        def _send_json(self, status: int, payload: Any) -> None:
            raw = json.dumps(payload).encode('utf-8')
            self.send_response(status)
            self.send_header('Content-Type', 'application/json; charset=utf-8')
            self.send_header('Content-Length', str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def _send_not_found(self) -> None:
            self.send_response(404)
            self.send_header('Content-Length', '0')
            self.end_headers()

        def _check_auth(self) -> bool:
            if not state.api_key:
                return True
            got = self.headers.get('X-API-Key') or ''
            if got != state.api_key:
                self._send_json(401, {'error': 'invalid api key'})
                return False
            return True

        def _read_json(self) -> dict[str, Any]:
            length = int(self.headers.get('Content-Length') or '0')
            if length <= 0:
                return {}
            try:
                return json.loads(self.rfile.read(length).decode('utf-8'))
            except (ValueError, UnicodeDecodeError):
                return {}

        def _dept_id(self, query: dict[str, list[str]], body: dict[str, Any] | None = None) -> int:
            for k in ('departmentId', 'DepartmentId'):
                if k in query and query[k]:
                    try:
                        return int(query[k][0])
                    except ValueError:
                        return 0
            if body:
                for k in ('DepartmentId', 'departmentId'):
                    if k in body:
                        try:
                            return int(body[k])
                        except (ValueError, TypeError):
                            return 0
            return 0

        def do_GET(self) -> None:  # noqa: N802
            parsed = urllib.parse.urlsplit(self.path)
            if parsed.path == '/health':
                self._send_json(200, {'status': 'ok'})
                return
            if not self._check_auth():
                return
            query = urllib.parse.parse_qs(parsed.query)
            self._route('GET', parsed.path, query, None)

        def do_POST(self) -> None:  # noqa: N802
            parsed = urllib.parse.urlsplit(self.path)
            if not self._check_auth():
                return
            query = urllib.parse.parse_qs(parsed.query)
            body = self._read_json()
            self._route('POST', parsed.path, query, body)

        def _route(self, method: str, path: str, query: dict[str, list[str]], body: dict[str, Any] | None) -> None:
            parts = [p for p in path.split('/') if p]
            if len(parts) < 3 or parts[0].lower() != 'api':
                self._send_not_found()
                return
            ctrl, action = parts[1], parts[2]
            dept_id = self._dept_id(query, body)
            paid = state.is_paid(dept_id)

            if ctrl == 'Billing':
                self._handle_billing(method, action, query, body, dept_id, paid)
                return

            if ctrl in FLAT_ADDON_AMOUNTS:
                self._handle_flat_addon(ctrl, action, dept_id, paid, FLAT_ADDON_AMOUNTS[ctrl])
                return

            if ctrl == 'DedicatedNumberBilling':
                self._handle_dedicated_number(action, dept_id, paid)
                return

            if ctrl == 'AdpBilling':
                self._handle_adp(action, dept_id, paid)
                return

            if ctrl in ('LmsBilling', 'WorkforceProBilling'):
                self._handle_pack_addon(ctrl, action, query, body, dept_id, paid)
                return

            self._send_not_found()

        def _ok(self, data: Any) -> None:
            self._send_json(200, {'Status': 'OK', 'Data': data})

        def _handle_billing(self, method: str, action: str, query: dict[str, list[str]], body: dict[str, Any] | None, dept_id: int, paid: bool) -> None:
            if action == 'GetCurrentPlanForDepartment':
                if paid:
                    self._ok(_entity_plan())
                else:
                    self._send_not_found()
                return
            if action == 'GetPlanCountsForDepartment':
                self._ok({'UsersCount': 0, 'GroupsCount': 0, 'UnitsCount': 0})
                return
            if action in ('GetCurrentPaymentForDepartment', 'GetPreviousNonFreePaymentForDepartment', 'GetUpcomingPaymentForDepartment'):
                if paid:
                    self._ok(_payment_dto(dept_id))
                else:
                    self._send_not_found()
                return
            if action in ('GetAllPaymentsForDepartment', 'GetAllNonFreePaymentsForDepartment'):
                self._ok([_payment_dto(dept_id)] if paid else [])
                return
            if action in ('GetPaymentById', 'GetPaymentByTransactionId'):
                self._send_not_found()
                return
            if action == 'GetPlanById':
                pid = int((query.get('planId') or ['0'])[0])
                if pid == 36:
                    self._ok(_entity_plan())
                else:
                    self._send_not_found()
                return
            if action == 'GetPlanByExternalId':
                self._ok(_entity_plan())
                return
            if action == 'GetAllAddonPlansByType':
                addon_type = int((query.get('type') or ['0'])[0])
                item = ADDON_CATALOG.get(addon_type)
                if item:
                    self._ok([_plan_addon_dto(addon_type, item)])
                else:
                    self._ok([])
                return
            if action == 'GetCurrentPaymentAddonsForDepartmentPost' and method == 'POST':
                if not paid:
                    # CRITICAL: Return HTTP 200 with empty Data list, never 404.
                    self._ok([])
                    return
                raw_ids = (body or {}).get('PlanAddonIds') or (body or {}).get('planAddonIds') or []
                if not raw_ids:
                    raw_ids = [item['id'] for item in ADDON_CATALOG.values()]
                self._ok([_payment_addon_dto(dept_id, str(aid)) for aid in raw_ids])
                return
            if action == 'GetPlanAddonById':
                aid = ((query.get('planAddonId') or [''])[0]).lower()
                found = ADDON_BY_ID.get(aid)
                if found:
                    self._ok(_plan_addon_dto(found[0], found[1]))
                else:
                    self._send_not_found()
                return
            if action == 'GetPlanAddonByExternalId':
                ext = (query.get('externalId') or [''])[0]
                found = ADDON_BY_EXT.get(ext)
                if found:
                    self._ok(_plan_addon_dto(found[0], found[1]))
                else:
                    self._send_not_found()
                return
            if action == 'GetCurrentPlanAddonsForDepartmentFromStripe':
                if paid:
                    self._ok([_plan_addon_dto(t, item) for t, item in ADDON_CATALOG.items()])
                else:
                    self._ok([])
                return
            if action == 'GetHasActiveSubForDepartmentFromStripe':
                self._ok(paid)
                return
            if action in ('GetPTTAddonPlanForDepartmentFromStripe', 'GetPTTAddonForCurrentSub'):
                if paid:
                    self._ok(_plan_addon_dto(1, ADDON_CATALOG[1]))
                else:
                    self._send_not_found()
                return
            if action == 'GetCanceledPlanFromStripe':
                self._send_not_found()
                return
            if action == 'CreateStripeSessionForCustomerPortal':
                self._ok({'SessionId': f'bps_stub_{dept_id}', 'CustomerId': f'cus_stub_{dept_id}', 'Url': 'https://localhost:5442/User/Subscription'})
                return
            self._send_not_found()

        def _handle_flat_addon(self, ctrl: str, action: str, dept_id: int, paid: bool, monthly: float) -> None:
            if action == 'Status':
                self._send_json(200, {
                    'Provider': 'Stripe',
                    'Currency': 'USD',
                    'MonthlyAmount': monthly,
                    'CheckoutAvailable': True,
                    'Active': paid,
                    'CanCancel': paid,
                    'Cancelled': False,
                    'PaidThroughUtc': _iso_utc(365) if paid else None,
                })
                return
            if action == 'Checkout':
                self._send_json(200, {'Provider': 'Stripe', 'Url': 'https://localhost:5442/User/Subscription', 'TransactionId': f'stub_chk_{ctrl}_{dept_id}'})
                return
            if action == 'CancelRenewal':
                self._send_json(200, True)
                return
            self._send_not_found()

        def _handle_dedicated_number(self, action: str, dept_id: int, paid: bool) -> None:
            if action == 'Status':
                self._send_json(200, {
                    'Provider': 'Stripe',
                    'Currency': 'USD',
                    'MonthlyAmount': 25.0,
                    'CheckoutAvailable': True,
                    'Active': paid,
                    'CanCancel': paid,
                    'Cancelled': False,
                    'PaidThroughUtc': _iso_utc(365) if paid else None,
                    'QuoteRevision': 'stub-rev-1',
                    'CurrentPeriodPaidAmount': 25.0 if paid else None,
                    'CurrentPeriodPaidCurrency': 'USD' if paid else None,
                    'ContractedRenewalAmount': 25.0,
                    'ContractedRenewalCurrency': 'USD',
                    'RenewalTermsUnknown': False,
                    'IsManualGrant': False,
                    'HasEntityPlan': paid,
                })
                return
            if action == 'Checkout':
                self._send_json(200, {'Provider': 'Stripe', 'Url': 'https://localhost:5442/User/Subscription', 'TransactionId': f'stub_chk_dn_{dept_id}'})
                return
            if action == 'CancelRenewal':
                self._send_json(200, True)
                return
            self._send_not_found()

        def _handle_adp(self, action: str, dept_id: int, paid: bool) -> None:
            if action == 'Status':
                self._send_json(200, {
                    'Provider': 'Stripe',
                    'Currency': 'USD',
                    'YearlyAmount': 500.0,
                    'CheckoutAvailable': True,
                    'Active': paid,
                    'CanCancel': paid,
                    'Cancelled': False,
                    'PaidThroughUtc': _iso_utc(365) if paid else None,
                })
                return
            if action == 'Checkout':
                self._send_json(200, {'Provider': 'Stripe', 'Url': 'https://localhost:5442/User/Subscription', 'TransactionId': f'stub_chk_adp_{dept_id}'})
                return
            if action == 'CancelRenewal':
                self._send_json(200, True)
                return
            self._send_not_found()

        def _handle_pack_addon(self, ctrl: str, action: str, query: dict[str, list[str]], body: dict[str, Any] | None, dept_id: int, paid: bool) -> None:
            packs = 20 if paid else 0
            monthly = _pack_monthly(packs)
            if action == 'Status':
                self._send_json(200, {
                    'Provider': 'Stripe',
                    'Currency': 'USD',
                    'PackSize': 25,
                    'MinimumPacks': 1,
                    'MaximumPacks': 100,
                    'Tiers': PACK_TIERS,
                    'HasEntityPlan': paid,
                    'CheckoutAvailable': True,
                    'Active': paid,
                    'CanCancel': paid,
                    'Cancelled': False,
                    'PaidThroughUtc': _iso_utc(365) if paid else None,
                    'Packs': packs,
                    'ScheduledPacks': None,
                    'MonthlyAmount': monthly,
                    'NextMonthlyAmount': monthly,
                })
                return
            if action == 'Quote':
                req_packs = int((query.get('packs') or [str(max(packs, 1))])[0])
                next_monthly = _pack_monthly(req_packs)
                self._send_json(200, {
                    'Packs': req_packs,
                    'CurrentPacks': packs,
                    'Seats': req_packs * 25,
                    'Currency': 'USD',
                    'CurrentMonthly': monthly,
                    'NextMonthly': next_monthly,
                    'MonthlyChange': next_monthly - monthly,
                    'ProratedNow': 0.0,
                    'EffectiveOnUtc': _iso_utc(365),
                    'IsIncrease': req_packs > packs,
                    'IsDecrease': req_packs < packs,
                    'Refusal': None,
                })
                return
            if action == 'Checkout':
                self._send_json(200, {'Provider': 'Stripe', 'Url': 'https://localhost:5442/User/Subscription', 'TransactionId': f'stub_chk_{ctrl}_{dept_id}'})
                return
            if action == 'ChangePacks':
                self._send_json(200, {'Succeeded': True, 'AmountChargedNow': 0.0})
                return
            if action == 'CancelRenewal':
                self._send_json(200, True)
                return
            self._send_not_found()

    return ThreadingHTTPServer(address, Handler)


def main() -> None:
    port = int(os.environ.get('BILLING_STUB_PORT', '8090'))
    api_key = os.environ.get('BILLING_STUB_API_KEY', '')
    manifest = Path(os.environ.get('BILLING_STUB_MANIFEST', '/out/docs-departments.json'))
    extra_raw = os.environ.get('BILLING_STUB_PAID_DEPARTMENTS', '')
    extra = {int(x.strip()) for x in extra_raw.split(',') if x.strip().isdigit()}
    state = BillingStubState(manifest_path=manifest, api_key=api_key, extra_paid_ids=extra)
    server = create_server(('0.0.0.0', port), state)
    print(f'billing-stub listening on :{port}, watching {manifest}', flush=True)
    server.serve_forever()


if __name__ == '__main__':
    main()
