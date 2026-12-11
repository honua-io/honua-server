"""The 12:00-13:15 UTC runner quiet window that no dispatched run may overlap.

A dispatcher refuses a run whose budget, counted from now, reaches into the window; the scheduled
runs after the window catch up.
"""

from __future__ import annotations

import datetime as dt

QUIET_START = dt.time(12, 0)
QUIET_END = dt.time(13, 15)
# The slowest recent full ci.yml and Nightly Container Build runs finish within this budget.
RUN_BUDGET = dt.timedelta(minutes=90)


def overlaps(now: dt.datetime, budget: dt.timedelta = RUN_BUDGET,
             quiet_start: dt.time = QUIET_START, quiet_end: dt.time = QUIET_END) -> bool:
    start = now.astimezone(dt.timezone.utc)
    end = start + budget
    for day in (start.date() - dt.timedelta(days=1), start.date(), start.date() + dt.timedelta(days=1)):
        window_start = dt.datetime.combine(day, quiet_start, dt.timezone.utc)
        window_end = dt.datetime.combine(day, quiet_end, dt.timezone.utc)
        if start < window_end and window_start < end:
            return True
    return False


def refusal(budget: dt.timedelta = RUN_BUDGET) -> str:
    minutes = int(budget.total_seconds() // 60)
    return (f"a {minutes}-minute run started now would overlap the "
            f"{QUIET_START:%H:%M}-{QUIET_END:%H:%M} UTC runner quiet window")
