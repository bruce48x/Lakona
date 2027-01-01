"""Counterexamples for the process-test evidence checks. No database required."""

import unittest

from actor_shutdown_processes import audit_requests, views_match


class EvidenceTests(unittest.TestCase):
    def test_same_name_cannot_hide_old_incarnation_in_either_view(self):
        current = {"Node": "a", "Incarnation": "new"}
        stale = {**current, "Incarnation": "old"}
        target = [("a", "new")]
        table = [{**current, "Status": "Active"}, {**stale, "Status": "Dead"}]
        self.assertTrue(views_match(target, [[current]], table))
        self.assertFalse(views_match(target, [[current], [stale]], table))
        self.assertFalse(views_match(target, [[current]], [{**stale, "Status": "Active"}]))
        self.assertFalse(views_match(target, [[current, current]], table))

    def test_matching_counts_do_not_prove_per_request_execution_identity(self):
        first = {"Node": "a", "Incarnation": "one", "Activation": "alpha", "Pid": 7}
        second = {**first, "Incarnation": "two", "Activation": "beta", "Pid": 8}

        def event(owner, kind, request):
            return {"Kind": "execute-" + kind, "Pid": owner["Pid"],
                    "Value": {**owner, "RequestId": request}}

        expected = {"x": (first, "completed"), "y": (second, "completed-no-reply"),
                    "z": (first, "interrupted"), "w": (second, "rejected")}
        log = [event(first, "enter", "x"), event(first, "exit", "x"),
               event(second, "enter", "y"), event(second, "exit", "y"), event(first, "enter", "z")]
        audit_requests(log, expected)
        for invalid in (
                [event(second, "enter", "x"), event(second, "exit", "x"), *log[2:]],
                [{**log[0], "Pid": 8}, *log[1:]],
                [*log, event(first, "exit", "z")],
                [*log, event(second, "enter", "w")],
                [*log, event(first, "enter", "x")],
                [*log, event(first, "enter", "unknown")],
                log[:-1]):
            with self.subTest(invalid=invalid), self.assertRaises(AssertionError):
                audit_requests(invalid, expected)
