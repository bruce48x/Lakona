"""Counterexamples for the process-test evidence checks. No database required."""

import unittest

from actor_shutdown_processes import audit_requests, views_match


class EvidenceTests(unittest.TestCase):
    def test_same_name_cannot_hide_old_incarnation_in_either_view(self):
        current = {"Node": "a", "Incarnation": "new",
                   "ProbeHost": {"Actor": "probe", "PolicyHash": "p", "HotfixVersion": "v"}}
        stale = {**current, "Incarnation": "old"}
        target = {("a", "new"): True}
        view = {"Cluster": "c", "View": 12, "Active": [current]}
        table = {"Cluster": "c", "View": 12, "Table": [
            {**current, "Status": "Active"}, {**stale, "Status": "Dead"}]}
        self.assertTrue(views_match(target, [view], table))
        self.assertFalse(views_match(target, [{**view, "Active": [stale]}], table))
        self.assertFalse(views_match(target, [view], {**table, "Table": [{**stale, "Status": "Active"}]}))
        self.assertFalse(views_match(target, [{**view, "Active": [current, current]}], table))

    def test_active_identity_is_insufficient_before_host_descriptor_publication(self):
        host = {"Actor": "probe", "PolicyHash": "p", "HotfixVersion": "v"}
        a = {"Node": "a", "Incarnation": "new", "ProbeHost": host}
        b = {"Node": "b", "Incarnation": "other", "ProbeHost": host}
        expected = {("a", "new"): True, ("b", "other"): True}
        view = {"Cluster": "c", "View": 12, "Active": [a, b]}
        table = {"Cluster": "c", "View": 12, "Table": [{**row, "Status": "Active"} for row in (a, b)]}
        self.assertTrue(views_match(expected, [view, view], table))
        for change in ({"View": 11}, {"Cluster": "different"},
                       {"Active": [{**a, "ProbeHost": None}, b]},
                       {"Active": [{**a, "ProbeHost": {**host, "PolicyHash": "old"}}, b]}):
            with self.subTest(change=change):
                self.assertFalse(views_match(expected, [{**view, **change}, view], table))
        # Even complete agreement on Active version 11 must wait for the worker to advertise.
        early = [{**a, "ProbeHost": None}, b]
        early_view = {**view, "View": 11, "Active": early}
        early_table = {**table, "View": 11, "Table": [{**row, "Status": "Active"} for row in early]}
        self.assertFalse(views_match(expected, [early_view, early_view], early_table))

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
