"""Effective case plan and record checks shared by the runner and report."""
import math


def measurement(args):
    if (args.repeats <= 0 or not math.isfinite(args.seconds) or args.seconds <= 0 or
            not math.isfinite(args.warmup) or args.warmup < 0):
        raise ValueError("Use positive repeats and seconds, and a finite nonnegative warmup")
    if args.suite == "pilot":
        return dict(suite="pilot", seconds=3, warmupSeconds=1, repeats=1)
    return dict(suite=args.suite, seconds=args.seconds, warmupSeconds=args.warmup, repeats=args.repeats)


def plan(policy):
    suite = policy["suite"]
    def case(version, transport, size, concurrency, repeat, mode="small"):
        return dict(version=version, transport=transport, size=size, concurrency=concurrency,
                    repeat=repeat, mode=mode, seconds=policy["seconds"] if mode == "small" else 0,
                    warmup=policy["warmupSeconds"])

    if suite == "pilot":
        for version in ("baseline", "current"):
            for transport in ("kcp", "tcp"):
                yield case(version, transport, 256, 1, 0)
        return
    rounds = range(1, policy["repeats"] + 1)
    if suite in ("small", "all", "tcp-stress"):
        stress = suite == "tcp-stress"
        dimensions = ((1024, 32), (1024, 128)) if stress else ((256, 1), (256, 32), (1024, 1), (1024, 32))
        for repeat in rounds:
            for transport in (("tcp",) if stress else ("kcp", "tcp")):
                for size, concurrency in dimensions:
                    for version in (("baseline", "current") if repeat % 2 else ("current", "baseline")):
                        yield case(version, transport, size, concurrency, repeat)
    if suite in ("large", "all"):
        for repeat in rounds:
            for transport in ("kcp", "tcp"):
                for mode in ("upload", "download"):
                    yield case("current", transport, 12 * 1024**2, 1, repeat, mode)
        for mode in ("upload", "download"):
            yield case("current", "kcp", 24 * 1024**2, 1, 1, mode)


def case_name(case):
    return "{mode}-{transport}-{size}-c{concurrency}-r{repeat}-{version}".format(**case)


def clean(result):
    def finite(value):
        return type(value) in (float, int) and math.isfinite(value) and value >= 0

    def resources(side):
        return (isinstance(side, dict) and finite(side.get("cpuSeconds")) and
                finite(side.get("allocatedBytes")) and
                all(isinstance(side.get(key), list) and len(side[key]) >= 3 and all(map(finite, side[key]))
                    for key in ("start", "peak", "collections")))

    return (result.get("phase") == "result" and result.get("errors") == 0 and
            type(result.get("count")) is int and result["count"] > 0 and
            all(finite(result.get(key)) and result[key] > 0 for key in ("rps", "elapsed")) and
            all(finite(result.get(key)) for key in ("p50Us", "p95Us", "p99Us", "maxUs")) and
            isinstance(result.get("environment"), dict) and bool(result["environment"]) and
            all(resources(result.get(key)) for key in ("resources", "serverResources")))
