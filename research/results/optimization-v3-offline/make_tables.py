#!/usr/bin/env python3
"""Builds the tables and figures of this result set from its own files (standard library only).

    python3 -I make_tables.py

Reads   selection-*/selection.csv, selection-stress/failures.csv, mock-all/summary.json,
        resolution/*/resolution.jsonl
Writes  tables/*.md and figures/*.svg next to this script.

Everything here is offline: selection-only figures are token ESTIMATES (characters / 4) and
candidate coverage, never detection; mock figures are mechanics; the resolution study decides
oracle-derived groups. None of it is a measurement of a model.
"""
import collections
import csv
import json
import os
import re

HERE = os.path.dirname(os.path.abspath(__file__))
LEGACY = ["state-full", "operations-full", "state-scoped", "static-only", "changed-only", "operation-guided"]
V2 = ["operations-compact-full", "changed-compact", "operation-guided-compact", "state-compact", "operation-guided-typed",
      "operation-guided-hybrid", "operation-guided-global", "operation-guided-adaptive", "state-scoped-v2"]
COUNTERPART = {"operations-compact-full": "operations-full", "changed-compact": "changed-only",
               "operation-guided-compact": "operation-guided", "state-compact": "state-scoped",
               "operation-guided-typed": "operation-guided", "operation-guided-hybrid": "operation-guided",
               "operation-guided-global": "operation-guided", "operation-guided-adaptive": "operation-guided",
               "state-scoped-v2": "state-scoped"}


def read(path):
    with open(os.path.join(HERE, path), newline="") as handle:
        return list(csv.DictReader(handle))


def write(path, text):
    full = os.path.join(HERE, path)
    os.makedirs(os.path.dirname(full), exist_ok=True)
    with open(full, "w") as handle:
        handle.write(text)


def n(value):
    return f"{int(value):,}"


def by_method(rows):
    grouped = collections.OrderedDict()
    for row in rows:
        grouped.setdefault(row["method"], []).append(row)
    return grouped


def total(rows, column):
    return sum(int(r[column] or 0) for r in rows)


# ---------------------------------------------------------------- selection-only tables

def selection_table(name, title, note):
    grouped = by_method(read(f"selection-{name}/selection.csv"))
    lines = [f"### {title}", "", note, "",
             "| Arm | Cases | Tasks | Over budget | Requests | Covered / expected | Evidence in tasks (unique) | Payload tokens | vs. counterpart | Request tokens | Largest request |",
             "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|"]
    for method in LEGACY + V2:
        rows = grouped.get(method)
        if not rows:
            continue
        payload = total(rows, "estimated_payload_tokens")
        base = grouped.get(COUNTERPART.get(method, ""), None)
        change = ""
        if base:
            reference = total(base, "estimated_payload_tokens")
            change = "n/a" if reference == 0 else f"{(payload - reference) / reference:+.0%} ({COUNTERPART[method]})"
        flag = " ¹" if any(r["discovery_run"] == "NOT_RUN" for r in rows) else ""
        lines.append(
            f"| `{method}`{flag} | {len(rows)} | {n(total(rows, 'candidates'))} | {n(total(rows, 'context_limit'))} | {n(total(rows, 'requests'))} | "
            f"{total(rows, 'covered')} / {total(rows, 'expected')} | {n(total(rows, 'evidence_in_tasks'))} ({n(total(rows, 'unique_evidence_in_tasks'))}) | "
            f"{n(payload)} | {change} | {n(total(rows, 'estimated_request_tokens'))} | {n(max(int(r['max_request_tokens']) for r in rows))} |")
    lines += ["", "¹ The discovery stage needs a provider and is not part of a selection-only run."]
    return "\n".join(lines), grouped


sections = []
header = """# Selection-only study — offline

No provider was called. **Coverage** is the number of expected conflicts whose whole evidence is
inside one task that fits the budget; it is not detection. **Tokens** are estimates (characters / 4):
*payload* is the task payloads only, *request* adds instructions, schema and lexicon per request
(the output reserve is not included). "vs. counterpart" compares the payload with the legacy arm
the optimization arm is derived from. Scoped arms are limited to 8,192 tokens per request
(original cases: 200,000), single-task arms to 200,000.
"""
all_table, all_grouped = selection_table("all", "Development cases (20 hand-written + 30 generated, synthetic)",
                                         "`benchmark select --cases all`, 50 cases, 53 expected conflicts.")
sections.append(all_table)
sections.append(selection_table("history", "First history set (3 cases)", "`benchmark select --cases history`.")[0])
sections.append(selection_table("history-v2", "Corrected history set (5 cases)", "`benchmark select --cases history-v2`.")[0])
sections.append(selection_table("original", "Original cases (10, source-reconstructed)",
                                "`benchmark select --cases original --scoped-token-cap 200000 --summary-only` with a hash-verified local "
                                "checkout. Counts only: no content of the source is in this repository.")[0])
write("tables/selection.md", header + "\n" + "\n\n".join(sections) + "\n")

# ---------------------------------------------------------------- scale tables

stress = read("selection-stress/selection.csv")
failures = read("selection-stress/failures.csv")
points = collections.OrderedDict()
for row in stress:
    points.setdefault(re.sub(r"-s\d+$", "", row["case_id"]), collections.OrderedDict()).setdefault(row["method"], []).append(row)
failed = collections.defaultdict(dict)
for failure in failures:
    spec = dict(part.split("=") for part in failure["spec"].split(","))
    key = (f"stress-{spec['domain']}-n{spec['elements']}-c{spec['changes']}-k{spec['conflicts']}-d{spec['distance']}-f{spec['features']}"
           f"{'-t' if spec['shared-types'] == 'True' else ''}-p{round(float(spec['distractors']) * 100)}{'-x' if spec['ambiguity'] == 'True' else ''}-h{spec['history']}")
    for arm in failure["arms"].split(","):
        failed[key].setdefault(arm, []).append(failure["status"])

ARMS = ["changed-only", "operation-guided", "changed-compact", "operation-guided-compact", "operation-guided-typed",
        "operation-guided-hybrid", "state-scoped", "state-scoped-v2"]


def describe(key):
    m = re.match(r"stress-(\w+)-n(\d+)-c(\d+)-k(\d+)-d(\d+)-f(\d+)(-t)?-p(\d+)(-x)?-h(\d+)", key)
    domain, elements, changes, conflicts, distance, features, typed, share, ambiguous, history = m.groups()
    extra = []
    if domain != "class":
        extra.append(domain)
    if distance != "0":
        extra.append(f"distance {distance}")
    if features != "4":
        extra.append(f"{features} features/node")
    if typed:
        extra.append("shared types")
    if share != "20":
        extra.append(f"{share}% distractors")
    if not ambiguous:
        extra.append("no lexical ambiguity")
    if history != "0":
        extra.append(f"history ×{history}")
    return f"{n(elements)} el. · {n(changes)} ch. · {conflicts} confl." + (" · " + ", ".join(extra) if extra else "")


def cell(key, arm, what):
    rows = points[key].get(arm)
    if not rows:
        status = failed.get(key, {}).get(arm)
        return f"**{status[0]}** ×{len(status)}" if status else "—"
    if what == "coverage":
        over = total(rows, "context_limit")
        return f"{total(rows, 'covered')}/{total(rows, 'expected')}" + (f" ({over} over budget)" if over else "")
    if what == "payload":
        return n(total(rows, "estimated_payload_tokens") / len(rows))
    if what == "requests":
        return f"{total(rows, 'requests') / len(rows):.1f}"
    return n(total(rows, "total_ms") / len(rows))


def scale_table(title, what, note):
    lines = [f"### {title}", "", note, "", "| Design point (5 seeds) | " + " | ".join(f"`{a}`" for a in ARMS) + " |",
             "|---|" + "---:|" * len(ARMS)]
    for key in points:
        lines.append(f"| {describe(key)} | " + " | ".join(cell(key, arm, what) for arm in ARMS) + " |")
    return "\n".join(lines)


environment = open(os.path.join(HERE, "selection-stress/environment.txt")).read().strip().replace("\n", " · ")
rejected = [line[2:].strip() for line in open(os.path.join(HERE, "selection-stress/design.txt")) if line.startswith("#")]
scale = f"""# Scale and stress — selection-only, offline

Generated cases (`StressGenerator`), one factor at a time around the centre point
(class domain, 1,000 elements, 10 changes per branch, 1 planted conflict, 4 features per node, 20 %
distractors next to the conflict), five seeds per point, plus a small interaction grid. Every point and
selector family ran in a process of its own under a heap limit and a time limit
(`run_stress.sh`; {environment}). No provider was called.

A process that ran out of memory is a result and is shown as such. It was not retried with a larger limit.
`operation-guided`, `state-scoped` and their compact variants share the V1 selector and fail together.

Rejected as infeasible (kept in `design.txt` with the reason): {len(rejected)} —
{rejected[0].split(': ', 1)[1] if rejected else 'none'}.

{scale_table('Coverage: expected conflicts with all evidence in one task within budget', 'coverage',
             'Sum over the five seeds. "over budget" counts tasks whose context did not fit and was not sent (CONTEXT_LIMIT). Coverage is not detection.')}

{scale_table('Estimated payload tokens per case (mean of five seeds)', 'payload',
             'Only tasks within budget are counted — a low figure next to "over budget" above means the arm could not send its tasks, not that it was cheap.')}

{scale_table('Analysis requests per case (mean)', 'requests', 'Packs for the hybrid arms, one request per task otherwise.')}

{scale_table('Wall time per case in ms (mean; freeze, selection, context, packing)', 'time',
             'One process per point; single runs, no warm-up — an order of magnitude, not a benchmark.')}
"""
write("tables/scale.md", scale)

# ---------------------------------------------------------------- mock pipeline table

summary = json.load(open(os.path.join(HERE, "mock-all/summary.json")))
methods = {m["method"]: m for m in summary["methods"]}
lines = ["# End-to-end mechanics on the mock provider", "",
         "> **MOCK.** " + summary["notice"], "",
         "`benchmark run --cases all --methods <all fifteen arms>` — 50 development cases, 800 runs. The mock analyst flags every task it is "
         "shown, so *findings* here are an upper bound that equals coverage and *false positives* grow with the number of tasks; "
         "the table shows that every arm runs, merges and converges, how many calls it makes and what it would send.", "",
         "| Arm | Runs | Merged | Converged | Mandatory accepted | Calls | Est. input tokens | of which analysis | discovery | resolution | Tasks served |",
         "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|"]
for method in LEGACY + V2 + ["deterministic"]:
    m = methods.get(method)
    if not m:
        continue
    phases = {p["phase"]: p for p in m.get("phases", [])}
    lines.append(f"| `{method}` | {m['runs']} | {m['merged']} | {m['converged']} | {m['mandatoryAccepted']}/{m['mandatoryExpected']} | {n(m['calls'])} | "
                 f"{n(m['estimatedInputTokens'])} | {n(phases.get('ANALYSIS', {}).get('estimatedInputTokens', 0))} | "
                 f"{n(phases.get('DISCOVERY', {}).get('estimatedInputTokens', 0))} | {n(phases.get('RESOLUTION', {}).get('estimatedInputTokens', 0))} | "
                 f"{n(m.get('tasksServed', 0))} |")
write("tables/mock-pipeline.md", "\n".join(lines) + "\n")

# ---------------------------------------------------------------- resolution study table

lines = ["# Resolution-only study — decision strategies without a model", "",
         "Every strategy decides the same groups and the same host-enumerated plans. The groups are **oracle-derived** — "
         "they are not detections, and nothing here is an end-to-end result. *Fallback* counts decisions taken by a fixed policy "
         "(for the requirement-aware rule: the documented tie-break), *req. held* the executable requirements that hold on the published model.", ""]
for name, title in [("requirements", "Cases with executable requirements (7)"), ("requirements-swapped", "The same cases with the branches exchanged"),
                    ("library", "Hand-written development cases (20; no executable requirements)")]:
    for treatment, label in [("report-only", "report-only, no repair"), ("strict", "strict gate, dependency-aware repair")]:
        records = [json.loads(line) for line in open(os.path.join(HERE, f"resolution/{name}-{treatment}/resolution.jsonl"))]
        lines += [f"### {title} — {label}", "",
                  "| Strategy | Cases | Published | Converged | Decided / expected | Side allowed | Abstained | Mandatory abstentions | Fallback | Req. held | Introduced violations | Preservation |",
                  "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|"]
        grouped = collections.OrderedDict()
        for record in records:
            grouped.setdefault(record["strategy"], []).append(record)
        for strategy, rows in grouped.items():
            published = [r for r in rows if r["published"]]
            lines.append(
                f"| `{strategy}` | {len(rows)} | {len(published)} | {sum(1 for r in published if r['converged'])} | "
                f"{sum(r['decidedConflicts'] for r in rows)} / {sum(r['expectedConflicts'] for r in rows)} | {sum(r['allowedDecisions'] for r in rows)} | "
                f"{sum(r['abstained'] for r in rows)} | {sum(r['mandatoryAbstentions'] for r in rows)} | "
                f"{sum(1 for r in rows for d in r['decisions'] if d['fallback'])} | "
                f"{sum(r['requirementsHeld'] or 0 for r in published)} / {sum(r['requirements'] for r in published)} | "
                f"{sum(r['introducedViolations'] or 0 for r in published)} | "
                f"{sum(r['preservationHeld'] or 0 for r in published)} / {sum((r['preservationHeld'] or 0) + (r['preservationFailed'] or 0) for r in published)} |")
        lines.append("")
write("tables/resolution.md", "\n".join(lines))

# ---------------------------------------------------------------- figures (static SVG, light and dark)

STYLE = """<style>
  .surface{fill:#ffffff} .ink{fill:#191919} .muted{fill:#666666} .grid{stroke:#e6e6e6} .axis{stroke:#bdbdbd} .link{stroke:#bdbdbd}
  .before{fill:#84b9f3} .after{fill:#257de0} .ring{stroke:#ffffff}
  .s1{stroke:#257de0} .s2{stroke:#f47230} .s3{stroke:#00b894} .s4{stroke:#f2a600}
  .f1{fill:#257de0} .f2{fill:#f47230} .f3{fill:#00b894} .f4{fill:#f2a600}
  text{font-family:system-ui,-apple-system,"Segoe UI",sans-serif;font-size:12px}
  .title{font-size:14px;font-weight:600} .small{font-size:11px}
  @media (prefers-color-scheme: dark){
    .surface{fill:#191919} .ink{fill:#efefef} .muted{fill:#9c9c9c} .grid{stroke:#333333} .axis{stroke:#5c5c5c} .link{stroke:#5c5c5c}
    .before{fill:#1757ac} .after{fill:#338ced} .ring{stroke:#191919}
    .s1{stroke:#338ced} .s2{stroke:#e76624} .s3{stroke:#00a888} .s4{stroke:#d28e05}
    .f1{fill:#338ced} .f2{fill:#e76624} .f3{fill:#00a888} .f4{fill:#d28e05}
  }
</style>"""

# Figure 1 — dumbbell: payload of a legacy arm and of its compact counterpart (development cases).
pairs = [("operations-full", "operations-compact-full"), ("changed-only", "changed-compact"),
         ("operation-guided", "operation-guided-compact"), ("state-scoped", "state-compact")]
values = [(a, b, total(all_grouped[a], "estimated_payload_tokens"), total(all_grouped[b], "estimated_payload_tokens")) for a, b in pairs]
W, H, left, right, top, row = 860, 290, 240, 80, 78, 44
scale_max = 300000
x = lambda v: left + (W - left - right) * v / scale_max
parts = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}" width="{W}" height="{H}" role="img" '
         f'aria-label="Estimated payload tokens of four legacy arms and their compact counterparts on the 50 development cases">', STYLE,
         f'<rect class="surface" width="{W}" height="{H}"/>',
         f'<text class="ink title" x="16" y="24">Same selection, compact representation: estimated payload tokens</text>',
         f'<text class="muted small" x="16" y="42">50 development cases, selection only (characters / 4). No model was called; this is not a quality result.</text>',
         f'<circle class="before" cx="{left + 6}" cy="{top - 18}" r="5"/><text class="ink small" x="{left + 16}" y="{top - 14}">legacy arm</text>',
         f'<circle class="after" cx="{left + 96}" cy="{top - 18}" r="5"/><text class="ink small" x="{left + 106}" y="{top - 14}">compact counterpart</text>']
for tick in range(0, scale_max + 1, 50000):
    parts.append(f'<line class="grid" x1="{x(tick):.1f}" y1="{top}" x2="{x(tick):.1f}" y2="{top + row * len(values)}" stroke-width="1"/>')
    parts.append(f'<text class="muted small" x="{x(tick):.1f}" y="{top + row * len(values) + 16}" text-anchor="middle">{tick // 1000}k</text>')
for i, (a, b, before, after) in enumerate(values):
    y = top + row * i + row / 2
    parts.append(f'<text class="ink" x="{left - 12}" y="{y - 3:.1f}" text-anchor="end">{a}</text>')
    parts.append(f'<text class="muted small" x="{left - 12}" y="{y + 11:.1f}" text-anchor="end">→ {b}</text>')
    parts.append(f'<line class="link" x1="{x(after):.1f}" y1="{y}" x2="{x(before):.1f}" y2="{y}" stroke-width="2"/>')
    parts.append(f'<circle class="before ring" cx="{x(before):.1f}" cy="{y}" r="6" stroke-width="2"><title>{a}: {before:,} estimated payload tokens</title></circle>')
    parts.append(f'<circle class="after ring" cx="{x(after):.1f}" cy="{y}" r="6" stroke-width="2"><title>{b}: {after:,} estimated payload tokens</title></circle>')
    parts.append(f'<text class="ink small" x="{x(before) + 11:.1f}" y="{y + 4}">{before:,}</text>')
    parts.append(f'<text class="ink small" x="{x(after) - 6:.1f}" y="{y - 11}">{after:,} ({(after - before) / before:+.0%})</text>')
parts.append("</svg>")
write("figures/compaction-payload.svg", "\n".join(parts) + "\n")

# Figure 2 — payload over model size, 10 changes per branch, the four arms with complete data at every size.
sizes = [100, 1000, 10000]
series = ["changed-only", "changed-compact", "operation-guided-compact", "operation-guided-typed"]
data = {}
for arm in series:
    data[arm] = []
    for size in sizes:
        rows = points[f"stress-class-n{size}-c10-k1-d0-f4-p20-x-h0"][arm]
        assert total(rows, "context_limit") == 0 and total(rows, "covered") == 5, (arm, size)
        data[arm].append(total(rows, "estimated_payload_tokens") / len(rows))
W, H, left, right, top, bottom = 860, 380, 64, 250, 84, 48
ymax = 9000
px = lambda i: left + (W - left - right) * i / (len(sizes) - 1)
py = lambda v: H - bottom - (H - top - bottom) * v / ymax
parts = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}" width="{W}" height="{H}" role="img" '
         f'aria-label="Estimated payload tokens per case over model size for four arms">', STYLE,
         f'<rect class="surface" width="{W}" height="{H}"/>',
         f'<text class="ink title" x="16" y="24">Estimated payload per case as the unchanged model grows</text>',
         f'<text class="muted small" x="16" y="42">Generated cases, 10 changes per branch, 1 planted conflict, mean of 5 seeds; selection only. All four arms cover 5/5 at every size.</text>',
         f'<text class="muted small" x="16" y="58">The V1 selector (operation-guided) is not drawn: at 100 elements none of its tasks fits the 8,192-token budget (see tables/scale.md).</text>']
for tick in range(0, ymax + 1, 3000):
    parts.append(f'<line class="grid" x1="{left}" y1="{py(tick):.1f}" x2="{W - right}" y2="{py(tick):.1f}" stroke-width="1"/>')
    parts.append(f'<text class="muted small" x="{left - 8}" y="{py(tick) + 4:.1f}" text-anchor="end">{tick:,}</text>')
for i, size in enumerate(sizes):
    parts.append(f'<text class="muted small" x="{px(i):.1f}" y="{H - bottom + 18}" text-anchor="middle">{size:,} elements</text>')
parts.append(f'<text class="muted small" x="{left - 8}" y="{top - 10}" text-anchor="end">tokens</text>')
label_y = {}
for k, arm in enumerate(series, start=1):
    pts = " ".join(f"{px(i):.1f},{py(v):.1f}" for i, v in enumerate(data[arm]))
    parts.append(f'<polyline class="s{k}" points="{pts}" fill="none" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>')
    for i, v in enumerate(data[arm]):
        parts.append(f'<circle class="f{k} ring" cx="{px(i):.1f}" cy="{py(v):.1f}" r="5" stroke-width="2"><title>{arm}, {sizes[i]:,} elements: {v:,.0f} estimated payload tokens</title></circle>')
    label_y[arm] = py(data[arm][-1])
# direct labels at the line ends, nudged apart where they would collide
ordered = sorted(series, key=lambda a: label_y[a])
for i in range(1, len(ordered)):
    if label_y[ordered[i]] - label_y[ordered[i - 1]] < 16:
        label_y[ordered[i]] = label_y[ordered[i - 1]] + 16
for k, arm in enumerate(series, start=1):
    parts.append(f'<circle class="f{k}" cx="{W - right + 14}" cy="{label_y[arm] - 4:.1f}" r="4"/>')
    parts.append(f'<text class="ink small" x="{W - right + 24}" y="{label_y[arm]:.1f}">{arm} · {data[arm][-1]:,.0f}</text>')
parts.append("</svg>")
write("figures/scale-payload.svg", "\n".join(parts) + "\n")
print("tables/selection.md tables/scale.md tables/mock-pipeline.md tables/resolution.md figures/compaction-payload.svg figures/scale-payload.svg")
