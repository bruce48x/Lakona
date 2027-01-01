"""Summarize only completed, validated runs; keep individual values and histograms."""
import html
import json
from pathlib import Path
import statistics
import sys

from run_plan import case_name, clean, plan

directory = Path(sys.argv[1]).resolve()
manifest = json.loads((directory / "manifest.json").read_text(encoding="utf-8-sig"))
policy = manifest.get("measurement", {})
pilot = policy.get("suite") == "pilot"
expected = list(plan(policy)) if {"suite", "repeats", "seconds", "warmupSeconds"} <= policy.keys() else []
verified_plan = manifest.get("runId") and manifest.get("cases") == expected
failures = [json.loads(p.read_text(encoding="utf-8-sig")) for p in sorted(directory.glob("*.failure.json"))]
results = []
for path in sorted(directory.glob("*.json")):
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    if isinstance(value, dict) and value.get("phase") == "result" and not path.name.endswith(".failure.json"):
        value["file"] = path.name
        results.append(value)
if not results and not failures and not expected:
    raise SystemExit("No measurements or case plan")


def median(items, key):
    return statistics.median(key(item) for item in items)


def dimension(record):
    return tuple(record.get(field) for field in ("mode", "transport", "size", "concurrency"))


def matches(record, case):
    return (verified_plan and record.get("runId") == manifest["runId"] and clean(record) and
            all(record.get(k) == v for k, v in case.items()))


missing = [case_name(case) for case in expected if sum(bool(matches(r, case)) for r in results) != 1]
excluded = [r["file"] for r in results if sum(bool(matches(r, case)) for case in expected) != 1]
same_environment = all(r.get("environment") == results[0].get("environment") for r in results)
complete = bool(expected and same_environment and not (missing or excluded or failures))
small = []
groups = {dimension(r) for r in results + failures if r.get("mode") == "small" and None not in dimension(r)}
for key in sorted(groups if not pilot else []):
    _, transport, size, concurrency = key
    samples = [r for r in results if dimension(r) == key]
    planned = [case for case in expected if dimension(case) == key]
    failed = sum(dimension(f) == key for f in failures)
    comparable = bool(planned and len(samples) == len(planned) and not failed and
                      all(case_name(c) not in missing for c in planned) and
                      all(r["environment"] == samples[0]["environment"] for r in samples))
    row = dict(transport=transport, size=size, concurrency=concurrency, failedRuns=failed, comparable=comparable)
    if comparable:
        for version in ("baseline", "current"):
            runs = [r for r in samples if r["version"] == version]
            row[version] = {"runs": len(runs), "count": sum(r["count"] for r in runs),
                "rps": median(runs, lambda r: r["rps"]),
                "rpsRange": [min(r["rps"] for r in runs), max(r["rps"] for r in runs)],
                **{p.replace("Us", "Ms"): median(runs, lambda r: r[p] / 1000) for p in ("p50Us", "p95Us", "p99Us", "maxUs")},
                "clientAllocatedPerOp": median(runs, lambda r: r["resources"]["allocatedBytes"] / r["count"]),
                "serverAllocatedPerOp": median(runs, lambda r: r["serverResources"]["allocatedBytes"] / r["count"]),
                "cpuUsPerOp": median(runs, lambda r: (r["resources"]["cpuSeconds"] + r["serverResources"]["cpuSeconds"]) * 1e6 / r["count"]),
            }
        row["throughputChangePercent"] = 100 * (row["current"]["rps"] / row["baseline"]["rps"] - 1)
    small.append(row)

large = []
for transport in ("kcp", "tcp"):
    for size in (12 * 1024**2, 24 * 1024**2):
        for mode in ("upload", "download"):
            matching = [r for r in results if clean(r) and r.get("runId") == manifest.get("runId") and (r["transport"], r["size"], r["mode"]) == (transport, size, mode)]
            for count, concurrency in sorted({(r["count"], r["concurrency"]) for r in matching}):
                runs = [r for r in matching if (r["count"], r["concurrency"]) == (count, concurrency)]
                row = dict(transport=transport, sizeMiB=size / 1024**2, mode=mode,
                    count=count, concurrency=concurrency, totalMiB=size * count / 1024**2, runs=len(runs),
                    seconds=median(runs, lambda r: r["elapsed"]),
                    secondsRange=[min(r["elapsed"] for r in runs), max(r["elapsed"] for r in runs)],
                    mibPerSecond=median(runs, lambda r: r["size"] * r["count"] / 1024**2 / r["elapsed"]))
                for side, key in (("client", "resources"), ("server", "serverResources")):
                    row[side] = {
                        "peakMiB": [max(r[key]["peak"][i] for r in runs) / 1024**2 for i in range(3)],
                        "peakIncreaseMiB": [max(r[key]["peak"][i] - r[key]["start"][i] for r in runs) / 1024**2 for i in range(3)],
                        "allocatedMiB": median(runs, lambda r: r[key]["allocatedBytes"] / 1024**2),
                        "cpuSeconds": median(runs, lambda r: r[key]["cpuSeconds"]),
                        "gen2": [r[key]["collections"][2] for r in runs],
                    }
                large.append(row)

followups = {}
for name in ("tcp-recheck", "exception-diagnostic", "exception-diagnostic-stacks"):
    folder = directory / name
    if not folder.exists():
        continue
    records = []
    for path in folder.glob("*.json"):
        value = json.loads(path.read_text(encoding="utf-8-sig"))
        if isinstance(value, dict) and (value.get("phase") == "result" or path.name.endswith(".failure.json")):
            records.append(value)
    followups[name] = records
analysis_path = directory / "analysis.json"
analysis = json.loads(analysis_path.read_text(encoding="utf-8")) if analysis_path.exists() else []
summary = {"completedRuns": len(results), "failedRuns": len(failures), "failures": failures,
           "errorsInCompletedRuns": sum(r["errors"] for r in results if type(r.get("errors")) is int),
           "sameEnvironment": same_environment, "plannedRuns": len(expected),
           "analysis": analysis, "followups": followups,
           "complete": complete, "missingOrInvalid": missing, "excluded": excluded, "pilot": pilot,
           "environment": results[0].get("environment") if results else None, "small": small, "large": large}
(directory / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")

def table(headers, rows):
    return '<table><thead><tr>' + ''.join(f'<th>{html.escape(str(h))}</th>' for h in headers) + '</tr></thead><tbody>' + ''.join(
        '<tr>' + ''.join(f'<td>{html.escape(str(c))}</td>' for c in row) + '</tr>' for row in rows) + '</tbody></table>'

def num(value):
    return f"{value:,.3f}"

rows = []
for r in small:
    if not r["comparable"]:
        rows.append([r["transport"].upper(), r["size"], r["concurrency"], "—", "—",
                     "不可判定（缺测、失败、重复或条件不一致）", "—", "—", "—", "—"])
        continue
    b, c = r["baseline"], r["current"]
    rows.append([r["transport"].upper(), r["size"], r["concurrency"], f'{b["runs"]}/{c["runs"]}',
        f'{b["rps"]:,.1f} → {c["rps"]:,.1f}', f'{r["throughputChangePercent"]:+.1f}%',
        f'{num(b["p50Ms"])} → {num(c["p50Ms"])}', f'{num(b["p95Ms"])} → {num(c["p95Ms"])}',
        f'{num(b["p99Ms"])} → {num(c["p99Ms"])}',
        f'{b["rpsRange"][0]:,.1f}–{b["rpsRange"][1]:,.1f} / {c["rpsRange"][0]:,.1f}–{c["rpsRange"][1]:,.1f}'])
small_table = table(["传输", "字节", "并发", "重复 前/后", "吞吐 RPC/s 前 → 后", "变化", "p50 ms", "p95 ms", "p99 ms", "吞吐范围 前 / 后"], rows)
large_table = table(["传输", "单次 MiB", "方向", "并发", "每轮传输次数", "每轮总量 MiB", "独立运行次数", "整批耗时 s", "整批耗时范围 s", "有效 MiB/s"],
    [[r["transport"].upper(), r["sizeMiB"], r["mode"], r["concurrency"], r["count"], num(r["totalMiB"]), r["runs"], num(r["seconds"]),
      f'{num(r["secondsRange"][0])}–{num(r["secondsRange"][1])}', num(r["mibPerSecond"])] for r in large])
memory_rows = []
for r in large:
    for side in ("client", "server"):
        m = r[side]
        memory_rows.append([r["transport"], r["sizeMiB"], r["mode"], r["concurrency"], r["count"], r["runs"], side,
            *[f'{num(m["peakMiB"][i])} (+{num(m["peakIncreaseMiB"][i])})' for i in range(3)],
            num(m["allocatedMiB"]), num(m["cpuSeconds"]), str(m["gen2"])])
memory_table = table(["传输", "单次 MiB", "方向", "并发", "每轮传输次数", "独立运行次数", "进程", "托管占用峰值 (+增量) MiB", "Private 峰值 (+增量) MiB", "Working set 峰值 (+增量) MiB", "累计分配 MiB", "CPU s", "Gen2 次数"], memory_rows)
alloc_table = table(["传输", "字节", "并发", "客户端分配 B/op 前 → 后", "服务端分配 B/op 前 → 后", "两端 CPU μs/op 前 → 后"],
    [[r["transport"], r["size"], r["concurrency"],
      *[f'{num(r["baseline"][k])} → {num(r["current"][k])}' for k in ("clientAllocatedPerOp", "serverAllocatedPerOp", "cpuUsPerOp")]] for r in small if r["comparable"]])
raw_table = table(["文件", "版本", "传输", "字节", "并发", "模式", "次数", "秒", "RPC/s", "p99 ms"],
    [[r["file"], *(r.get(k, "—") for k in ("version", "transport", "size", "concurrency", "mode", "count")),
      *([num(r["elapsed"]), num(r["rps"]), num(r["p99Us"]/1000)] if clean(r) else ["—"] * 3)] for r in results])
status = ("预检 · " if pilot else "") + ("计划完整" if complete else "计划不完整或无法核实")
settings = html.escape(json.dumps(policy, ensure_ascii=False)) if policy else "未记录"
failure_html = '<h2>失败样本：不得计为通过</h2>' + ''.join('<pre>' + html.escape(json.dumps(f, ensure_ascii=False, indent=2)) + '</pre>' for f in failures) if failures else ''
analysis_html = '<h2>结论与待处理问题</h2><ul>' + ''.join('<li>' + html.escape(item) + '</li>' for item in analysis) + '</ul>' if analysis else ''
followup_html = ''
if followups:
    followup_html = '<h2>独立复查与诊断（不混入主基准统计）</h2>'
    for name, records in followups.items():
        followup_html += '<h3>' + name + '</h3>'
        for record in records:
            compact = {k: record[k] for k in ("version", "repeat", "transport", "mode", "size", "concurrency", "count", "elapsed", "rps", "error") if k in record}
            if name.startswith("exception-diagnostic") and record.get("phase") == "result":
                compact["clientExceptionsIncludingWarmup"] = record["resources"].get("diagnosticExceptions")
                compact["serverExceptionsIncludingWarmup"] = record["serverResources"].get("diagnosticExceptions")
                if "diagnosticExceptionStacks" in record["resources"]:
                    compact["clientStacks"] = record["resources"]["diagnosticExceptionStacks"]
                    compact["serverStacks"] = record["serverResources"]["diagnosticExceptionStacks"]
            followup_html += '<pre>' + html.escape(json.dumps(compact, ensure_ascii=False, indent=2)) + '</pre>'
extra = directory / "environment-extra.json"
extra_text = extra.read_text() if extra.exists() else "See manifest and environment."
page = f'''<!doctype html><html lang="zh-CN"><meta charset="utf-8"><title>Lakona RPC 性能验证</title>
<style>body{{font:15px/1.65 system-ui,sans-serif;max-width:1500px;margin:32px auto;padding:0 24px;color:#172433;background:#f6f8fb}}h1,h2{{color:#123a58}}table{{border-collapse:collapse;background:white;width:100%;font-size:13px;margin:18px 0}}td,th{{border:1px solid #dbe2e8;padding:9px;text-align:left}}th{{background:#e9f0f6}}pre{{white-space:pre-wrap;overflow-wrap:anywhere;background:#e9f0f6;padding:14px}}.note{{padding:16px;background:#fff4d9;border-left:4px solid #d0a034}}details{{margin:20px 0}}</style>
<h1>Lakona RPC 性能验证</h1><p>{status} · {len(results)} 个完整测量进程对 · 失败工况 {len(failures)} · 记录内错误 {summary['errorsInCompletedRuns']} · Release / .NET 10 / MemoryPack</p>{failure_html}
<div class="note">结果仅代表本机回环、单连接和默认参数。小消息采用闭环固定并发，不能解释成固定到达率下的线上尾延迟。</div>{analysis_html}
<h2>测量口径</h2><ul><li>前：{html.escape(str(manifest.get('baseline', '未记录')))}；后：本次修复的源码快照。current-sha256.json、changes.patch、两份源码与构建日志均保留在同目录。</li>
<li>客户端和服务端是独立进程，经过真实 RpcClientRuntime、RpcSession、MemoryPack、共享发送队列及 TCP/KCP。没有绕过 RPC 分发；不包含 Game 路由、跨节点批处理或可靠 Outbox。</li>
<li>本次计划 <code>{settings}</code>。缺失或无效 {len(missing)} 项，计划外或不匹配 {len(excluded)} 项，详见 summary.json。预检仅检查连通性。每组小消息仅在相同环境、同次运行且每一轮都成对成功时比较中位数。样本少时请结合原始直方图查看尾延迟。</li>
<li>大消息每个新进程对先做小消息预热，再执行一轮传输；每轮传输次数采用原始记录的实际完成总次数 count，包含所有并发请求。每轮总量为单次大小 × count，有效吞吐为每轮总量 ÷ 整批耗时，再对独立运行取中位数。不同传输次数或并发数分别汇总，独立运行次数不是每轮传输次数。</li>
<li>上传返回校验成功后的长度；下载等待完整 payload 校验完成。整批耗时包含序列化、调度和校验，不是单次延迟或单纯网络计时。单次延迟分位数仍来自原始直方图；不能用整批耗时除以次数代替 p99。</li>
<li>默认 KCP 消息模式、窗口、拥塞控制和调度参数不变；无压缩、无加密；keepalive 关闭。实际独立运行次数以表格为准；少量运行用于观察尺寸增长，不据此计算稳定尾延迟。</li></ul>
<h2>普通小消息：修改前后</h2>{small_table}<h2>分配与 CPU</h2>{alloc_table}
<h2>大消息整批完成时间与吞吐</h2>{large_table}<h2>大消息内存</h2>
<p>每 20 ms 采样，不强制 GC；报告各次最高峰值与相对测量起点的最高增量。两端的基准 payload 均在测量前分配，绝对值包含它，增量不包含它。托管占用含尚未回收的垃圾，不能等同存活对象或泄漏。Private 是进程私有提交量，Working set 是驻留量；短于采样周期的峰值可能漏采，尤其是 TCP。采样使用专用线程和 Windows 原生内存计数器，避免每次采样产生托管数组。</p>{memory_table}
{followup_html}<h2>环境与复现</h2><pre>{html.escape(json.dumps(summary['environment'], indent=2))}\n{html.escape(extra_text)}</pre><pre>{html.escape(json.dumps(manifest, indent=2))}</pre>
<details><summary>全部原始测量索引</summary>{raw_table}</details></html>'''
(directory / "report.html").write_text(page, encoding="utf-8")
print(f"Report: {directory / 'report.html'}")
print(f"Summary: {directory / 'summary.json'}")
print(f"Completed: {len(results)} | Failed: {len(failures)}")
