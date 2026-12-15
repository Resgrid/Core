"""Unit tests for anonymized documentation showcase scenarios (catalog/docs-scenarios/)."""
from __future__ import annotations

import datetime as dt
import re
import unittest

from seeder.build import Builder, RunContext
from seeder.catalog import load_catalog, resolve
from seeder.flags import Flag
from seeder.identity import USERNAME_CHARACTERS
from seeder.sqlgen import Row


def _sample_flags() -> list[Flag]:
    return [
        Flag(1, 'Records.System', False, False, 0, None, None, None, None, None, None, None, False),
        Flag(2, 'Workforce.Pro', False, False, 0, None, None, None, None, None, None, None, False),
        Flag(3, 'Training.Lms', False, False, 0, None, None, None, None, None, None, None, False),
        Flag(4, 'Maps.MapLibreWeb', False, False, 0, None, None, None, None, None, None, None, False),
    ]


class DocsCatalogTests(unittest.TestCase):
    def test_all_six_docs_scenarios_build_with_clean_anonymized_names(self) -> None:
        baseline, scenarios = load_catalog(scenarios_dir='docs-scenarios')
        ids = [s['id'] for s in scenarios]
        self.assertEqual(
            sorted(ids),
            ['apex-security', 'cedar-valley-adp', 'cedar-valley-fire', 'metro-fleet', 'summit-ems', 'tricounty-em'],
        )

        run = RunContext(
            'docs',
            dt.datetime(2026, 12, 13, 12, 0, 0),
            'hash',
            _sample_flags(),
            server_environment=3,
            clean_names=True,
        )
        departments = [Builder(run, resolve(baseline, s)).build() for s in scenarios]
        by_id = {d.id: d for d in departments}

        seen_names: set[str] = set()
        seen_users: set[str] = set()
        forbidden = re.compile(r'\bQA\b|\(QA\)|Shawn|Test Department|\(docs\)', re.IGNORECASE)

        for dept in departments:
            self.assertNotIn(dept.name, seen_names)
            seen_names.add(dept.name)
            self.assertIsNone(forbidden.search(dept.name), f'dirty dept name: {dept.name}')

            admins = [p for p in dept.people if p.persona == 'admin' and not p.spec.get('disabled')]
            self.assertEqual(len(admins), 1, dept.id)

            for p in dept.people:
                self.assertNotIn(p.username, seen_users, f'duplicate username {p.username}')
                seen_users.add(p.username)
                self.assertIsNotNone(USERNAME_CHARACTERS.match(p.username), p.username)
                self.assertFalse(p.username.startswith('qa-'), f'dirty username: {p.username}')
                full_name = f'{p.first} {p.last}'
                self.assertIsNone(forbidden.search(full_name), f'dirty person name: {full_name}')

            # Verify no forbidden strings leaked into seeded visible fields
            for stmt in dept.statements:
                if isinstance(stmt, Row) and stmt.table in ('Departments', 'DepartmentGroups', 'Calls', 'Contacts', 'Pois', 'Units', 'Documents'):
                    for col in ('Name', 'CompanyName', 'FirstName', 'LastName', 'Nature', 'Notes'):
                        val = stmt.values.get(col)
                        if isinstance(val, str):
                            self.assertIsNone(forbidden.search(val), f'{dept.id} {stmt.table}.{col}={val!r}')

            self.assertEqual(dept.scenario.get('flags', {}).get('profile'), 'all-on', dept.id)

        # Verify seat rows emitted for cedar-valley-fire
        cvf = by_id['cedar-valley-fire']
        wf_seats = [s for s in cvf.statements if isinstance(s, Row) and s.table == 'WorkforceProSeats']
        lms_seats = [s for s in cvf.statements if isinstance(s, Row) and s.table == 'LmsMemberSeats']
        self.assertGreaterEqual(len(wf_seats), 4)
        self.assertGreaterEqual(len(lms_seats), 4)

        # Verify ADP companion enables ADP while flagship cedar-valley-fire keeps ADP off
        self.assertIsNone(cvf.adp)
        self.assertIsNotNone(by_id['cedar-valley-adp'].adp)


if __name__ == '__main__':
    unittest.main()
